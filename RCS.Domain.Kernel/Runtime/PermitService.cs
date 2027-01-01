using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 段许可——唯一的硬门控。核心不变量：任意两车的占用（已确认步 ~ 已许可步）互不相交。
/// EvaluatePermit 只做组织（Gate → Range → 逐格 → 结果映射 → Commit），判据拆到 CheckGate / ComputeRange / CheckStep / BottleneckBlocker / IsLegalStop / CommitGrant；
/// 放行写进库以后才告诉车：当场写成的直接返回，没写成的先回"等"，写成后由 PushSaved 推送；没写成时不再放新的。
/// Reevaluate = 事件驱动放行 + 预放行（唯一往推送缓冲 pushes 里加许可推送的地方之一，推送由消息循环收尾统一发布）。
/// 解耦纪律：GrantedStep 只在 CommitGrant 里写；HoldBlocker 只在 VehicleFlags.SetHold 里写；判据方法只读。
/// 只在循环线程上调用；只依赖资源租约、货位有货判据、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// </summary>
internal sealed class PermitService(RuntimeContext ctx, VehicleFlags flags, LeaseService leases, GoodsState goods)
{
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly IClock _clock = ctx.Clock;
    private readonly SiteMap _map = ctx.Map;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly ReservationTable _table = ctx.Table;
    private readonly ResourceLedger _ledger = ctx.Ledger;
    private readonly StoreQueue _saves = ctx.Saves;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly VehicleFlags _flags = flags;
    private readonly LeaseService _leases = leases;
    private readonly LiftZone _lifts = ctx.Lifts;
    private readonly LaneIndex _lanes = ctx.Lanes;
    private readonly GoodsState _goods = goods;
    private readonly SpotMap _spots = ctx.Spots;
    private readonly List<PermitPush> _pushes = ctx.Pushes;
    // 单写者线程复用缓冲，减少 EvaluatePermit 高频调用时的临时集合分配
    private readonly List<OtherOcc> _othersBuf = new();
    private readonly List<ResourceClaim> _pendingBuf = new();

    /// <summary>站台现在能取 / 能放的作业，由派车层更新；null = 不检测站台</summary>
    public IReadOnlySet<string>? OpenPorts { get; set; }

    /// <summary>
    /// 作业从外面开进它的站台口：开到跟前（PreGrantCells）才判，那时站台能取 / 能放才放行，没有检测结果的不放（用户 2026-12-26 定：进层间线之前检测，进去以后不再查）。
    /// 离得还远就先停在口外的合法停点，不然一路直行的车刚出发就把口里的格批走了，等于没查。
    /// 站台口 = 终点那条层间线，没有配成通道的就是终点那一格。只管去取放货的那段路；人工移车、去等待点、临时让路、换层路过的不管
    /// </summary>
    private PermitBlocker? PortBlocker(VehicleRuntime v, Route r, int s) {
        if (OpenPorts is not { } open || r.Job?.JobId is not { } job || v.ServiceClaim?.JobId != job || r.Purpose == RoutePurpose.TemporaryEvasion) return null;
        int goal = r.Poses[r.LastStep].CellIdx;
        if (_map.Cells[goal].Type is CellType.Cell or CellType.Charger) return null;
        bool InPort(int c) => c == goal || _lanes.TryGet(goal, out var port, out _) && port.Cells.Contains(c);
        if (!InPort(r.Poses[s].CellIdx) || LiftZone.Under(v).Any(InPort)) return null;
        if (StepsToBlock(v, r, s, out _) > _cfg.PreGrantCells) return new PermitBlocker(null, s, WaitReason.Positional);
        return open.Contains(job) ? null : new PermitBlocker(null, s, WaitReason.PortClosed);
    }

    /// <summary>从已确认步开到第 s 步所在的禁停块入口还有几步（含残余没走完的）；entry = 入口那一步，它前面一步是能停的</summary>
    private int StepsToBlock(VehicleRuntime v, Route r, int s, out int entry) {
        entry = s;
        while (entry - 1 > v.ConfirmedStep && !IsLegalStop(v, r, entry - 1)) entry--;
        return entry - v.ConfirmedStep + (v.Residual != null ? v.Residual.Granted - v.Residual.Confirmed : 0);
    }

    /// <summary>
    /// 签发许可：A 前置校验 → B 算区间（从 g+1 起、补到合法停点）→ D 逐格判据链（0/①/②/③/④/⑤，任一不过即停）
    /// → E 一步都发不出 → F 签发（写进库才算数）→ G 三态映射。ToStep 一律是绝对步序；fromStep 不信任（永远从 g+1 起）。
    /// </summary>
    public SegmentPermitResult EvaluatePermit(int rmsId, string routeId, int fromStep, int toStep) {
        _vehicles.TryGetValue(rmsId, out var vv);

        // ---------- A. 前置校验（fail-closed）----------
        if (CheckGate(vv, routeId, out var cause) is { } gate) {
            if (gate.Reason == WaitReason.RouteExpired) return new SegmentPermitResult.Hold(gate);
            // 请求的区间已在许可内 → 幂等返回，不进待重评估。只报已经写进库的
            int saved = vv!.SavedGrant;
            if (saved >= toStep) return new SegmentPermitResult.Grant(saved);
            // Defer：判不了 → 进待重评估（不记挂起、不进等待图），对外仍是 Hold(NotReady)，细分原因记在车上
            if (cause != DeferCause.None) _flags.EnterPendingReeval(vv, cause);
            return vv.GrantUnsaved ? NotSaved(saved) : new SegmentPermitResult.Hold(gate);
        }
        var v = vv!;
        var r = v.Route!;
        int g = v.GrantedStep;

        // ---------- B. 算评估区间（不跳步 + 补到合法停点）；false = 请求的区间已批过（幂等）----------
        if (!ComputeRange(v, r, toStep, out int from, out int to)) return new SegmentPermitResult.Grant(g);

        // ---------- D. 逐格判（短路链，挡住就停，不能跳过它批后面）----------
        _othersBuf.Clear();
        foreach (var u in _vehicles.Values)
            if (u.RmsId != v.RmsId) _othersBuf.Add(new OtherOcc(u, u.OccupiedCells()));
        _pendingBuf.Clear();
        var pending = _pendingBuf;   // 本次签发需要的账本资源（巷道 + 设施），只试算，签发时一次 TryAcquire
        var myOcc = v.OccupiedCells();
        PermitBlocker? blocker = null;
        int lastStop = -1;                                   // 最近一个合法停点
        for (int s = from; s <= to; s++) {
            blocker = CheckStep(v, r, s, _othersBuf, pending, myOcc);
            if (blocker != null) break;
            if (IsLegalStop(v, r, s)) lastStop = s;
        }

        // ---------- E. 一步都发不出去：挡点之前没有任何合法停点 ----------
        if (lastStop < 0) {
            if (blocker == null) return new SegmentPermitResult.Grant(g);   // 防御：区间末步必为合法停点，正常走不到这里
            Mark(blocker);
            // 适配层问的起点已在许可内（fromStep ≤ g）：它手里的许可比内核旧（如推送在路线切换前到达被丢弃），
            // 返回 Truncated(g) 把已许可的部分告诉它；回 Hold 会让它以为一步没批，车原地不动、被停滞检测转故障
            return fromStep <= g ? new SegmentPermitResult.Truncated(g, blocker) : new SegmentPermitResult.Hold(blocker);
        }

        // ---------- F. 签发（lastStop ≥ from = g+1，必然前进）----------
        if (!CommitGrant(v, r, lastStop, pending)) return NotSaved(g);

        // ---------- G. 三态 ----------
        // 一路通到区间末端，或只是段尾禁停格退回停点：普通许可，清挂起与待重评估
        if (blocker == null) { _flags.SetHold(v, null); VehicleFlags.ClearPendingReeval(v); }
        else Mark(blocker);
        if (!_saves.Save(v)) return NotSaved(g);   // 还没写进库：先等，写成后推送
        v.TellGrant(_ticks.Now);
        return blocker == null ? new SegmentPermitResult.Grant(lastStop) : new SegmentPermitResult.Truncated(lastStop, blocker);

        // 没有新增许可可以告诉车；车手里的旧许可仍有效
        SegmentPermitResult NotSaved(int told) {
            var nr = new PermitBlocker(null, told + 1, WaitReason.NotReady);
            return fromStep <= told ? new SegmentPermitResult.Truncated(told, nr) : new SegmentPermitResult.Hold(nr);
        }

        // ①~④ 挡：记挂起。只被⑤挡：不是被谁挡，是"停不下来"，不算挂起、不进等待图，进待重评估
        void Mark(PermitBlocker b) {
            if (b.Reason == WaitReason.Positional) _flags.EnterPendingReeval(v, DeferCause.Positional);
            else _flags.SetHold(v, b);
        }
    }

    /// <summary>
    /// A. 前置校验。返回 null = 通过；否则返回阻塞信息：
    /// RouteExpired = 车不存在 / 无路线 / 路线号对不上；
    /// NotReady（cause = None）= 场地非运行 / 车非作业 / 收尾中 / 取消中 / 新增许可冻结 / 上一次放行还没写进库——不签，也不进待重评估；
    /// NotReady（cause ≠ None）= 规划在途 / 下发未确认 / 预约表里没有该路线的窗口——判不了，进待重评估，cause 记细分原因。
    /// </summary>
    public PermitBlocker? CheckGate(VehicleRuntime? v, string routeId, out DeferCause cause) {
        cause = DeferCause.None;
        if (v == null || v.Route == null || v.Route.RouteId != routeId)
            return new PermitBlocker(null, Math.Max(0, (v?.GrantedStep ?? -1) + 1), WaitReason.RouteExpired);
        int next = v.GrantedStep + 1;
        if (!CanGrant(v)) return new PermitBlocker(null, next, WaitReason.NotReady);
        // Defer 三条：① 新路线还没定；② 车还没确认收到这条路线；③ 没有软预约窗口，判据② 没法比原窗口（如重启后待重规划）
        if (v.PlanningInFlight) cause = DeferCause.PlanningInFlight;
        else if (v.DispatchUnconfirmed) cause = DeferCause.DispatchUnconfirmed;
        else if (!_table.HasRoute(routeId)) cause = DeferCause.NoReservation;
        if (cause != DeferCause.None) return new PermitBlocker(null, next, WaitReason.NotReady);
        return null;
    }

    /// <summary>此刻能不能给这台车新增许可：场地在运行、车在作业、路线正常执行、没有冻结、没和别的车占着同一格。已获许可不撤销</summary>
    private bool CanGrant(VehicleRuntime v) => _state.RunState == SiteRunState.Running && v.State == VehicleState.Working
        && v.RouteRunning && !v.CancelRequested && v.Freeze == null && !v.GrantUnsaved && !v.AwaitsIdle && !v.PositionUnsure && v.Overlap is null;

    /// <summary>
    /// B. 算评估区间：from 永远 = g+1（不信任 fromStep）；
    /// to = min(max(toStep, 从 from 起第一个合法停点), 末步)——至少给到一个能停车的地方，所以结果可能大于 toStep。
    /// 返回 false = 请求的区间已在许可内（幂等，调用方返回 Grant(g)）。区间只算一次，之后判据不再碰 toStep。
    /// </summary>
    public bool ComputeRange(VehicleRuntime v, Route r, int toStep, out int from, out int to) {
        from = v.GrantedStep + 1;
        to = Math.Min(toStep, r.LastStep);
        if (from > to) return false;
        int firstStop = from;
        while (firstStop < r.LastStep && !IsLegalStop(v, r, firstStop)) firstStop++;
        to = Math.Max(to, firstStop);
        return true;
    }

    /// <summary>
    /// D. 第 s 步能否许可：0 计划等待点保护 → ① 物理 → ② 顺序让行 → ③ 巷道方向（只试算）
    /// → ④ 资源 → ⑤ 禁停块晚许可。返回阻塞信息，能许可返回 null。只读：只允许往 pending 里记待申请的巷道锁。
    /// </summary>
    public PermitBlocker? CheckStep(VehicleRuntime v, Route r, int s, IReadOnlyList<OtherOcc> others, List<ResourceClaim> pending, IReadOnlySet<int> myOcc) {
        int cell = r.Poses[s].CellIdx;

        // 0. 计划等待点保护先于五条判据：规划在第 s-1 步安排了等待，就让车在那里等
        if (PlannedWaitBlocker(v, r, s) is { } pw) return pw;

        // ① 物理：人工隔离格；他车占用（含离线 / 故障 / 维护车的冻结占用、残余占用、越界格）
        // 隔离只禁止开进去：已经在这一格里的车可以原地换向、开出来
        if (r.Poses[s - 1].CellIdx != cell && _ledger.IsQuarantined(cell)) return new PermitBlocker(null, s, WaitReason.Quarantined);
        // 路线按旧载货规划、执行中载货变了且没能重规划时，不把车放进载货禁入格；
        // 按无阻塞方的隔离格口径挂起（停下后 JamResolver 把该格当障碍换路，新规划按当前载货不会再经过它）
        if (_goods.LoadBlocksCell(v, cell)) return new PermitBlocker(null, s, WaitReason.Quarantined);
        foreach (var o in others)
            if (o.Occ.Contains(cell)) return new PermitBlocker(o.U.RmsId, s, WaitReason.Occupied);
        // 子通道 / 子轨道里两台车不能挨着：要新进的格，前后相邻格（保护格）上有别的车身就等。两台车的保护格可以重叠，所以中间空一格就放行；
        // 已经占着的格不查：已经挨着的车（升级前停下的、人工登记的）能转向、能开走
        if (!myOcc.Contains(cell))
            foreach (int c in _lanes.GuardOf(cell))
                foreach (var o in others)
                    if (o.Occ.Contains(c)) return new PermitBlocker(o.U.RmsId, s, WaitReason.Occupied);

        if (_lifts.ComingOut(v, cell) is int coming) return new PermitBlocker(coming, s, WaitReason.ResourceBusy);
        if (_lifts.OnLine(v, cell) is int there) return new PermitBlocker(there, s, WaitReason.Occupied);   // 停着没事的按“被占着”处理，能叫它让开

        if (PortBlocker(v, r, s) is { } port) return port;

        // ② 顺序让行：他车在该格的原计划窗口更早、还没走到该格 → 让行（数据源 = 预约表原窗口）。
        // 严格顺序：原窗口过期也照样让行。所有等待边都从计划时间晚的指向计划时间早的，等待图无环，晚点只造成等待；
        // 窗口一过期就只看物理的话，后车会插到晚点车前面，单行段（口区死胡同、子轨）里对向时即对顶死锁。
        // 后车不会被晚点车一直挡着：停到它前面还没等到，就让晚点车重新排时间（JamResolver）。
        if (YieldBlocker(v, r, s) is { } yb) return yb;

        // ③ 巷道：进入巷道的那一步申请，一次只进一台（规则见 ResourceLedger.Check）。只试算，签发时才 Acquire
        // ④ 设施：Footprint(s) 与提升机 / 充电位成员格相交（或 Route.Needs 声明）即需要；被他车持有 → ResourceBusy，
        // 已停用 → Quarantined。③④ 的产出统一是 ResourceClaim，兼容性判定在账本（ClaimResourcesForStep，见 LeaseService.cs）
        if (_leases.ClaimResourcesForStep(v, r, s, pending, myOcc) is { } rb) return rb;

        // ⑤ 禁停块签发权衡（简化版，链尾）：只截短、不挂起
        return BottleneckBlocker(v, r, s);
    }

    /// <summary>
    /// 判据⑤ 禁停块签发权衡。禁停块 = 两个合法停点之间连续的非合法停点步（如路口那一串格）。
    /// ① 近处必放：从已确认步到块入口的剩余步数（含残余未走完的步）≤ PreGrantCells → 通过；
    /// ② 远处：C_stop（本车在块前停一下多花的时间）≥ C_hold（提前锁住这个块让别的车多等的时间）→ 提前签发，本车不停；
    /// ③ 否则 Positional（截在块前的合法停点，进待重评估）。
    /// 停在块前时剩余 1 步，必然落入近处必放，所以⑤永远不会单独把车挡死。
    /// 本硬件设备任务发出后不能延长，车在半路拿到路口许可也省不掉这次停车（只省停稳后再问的来回）；
    /// 真正决定"过路口停不停"的是下发任务那一刻（车停在任务边界来问许可时）的代价比较 C_stop ≥ C_hold；
    /// 近处必放（PreGrantCells）在这里只起两个作用：保证不挂死、让车停稳时下一段许可已在手。
    /// </summary>
    public PermitBlocker? BottleneckBlocker(VehicleRuntime v, Route r, int s) {
        if (IsLegalStop(v, r, s)) return null;
        if (StepsToBlock(v, r, s, out int entry) <= _cfg.PreGrantCells) return null;                                       // 近处必放
        int exit = s;
        while (exit + 1 < r.LastStep && !IsLegalStop(v, r, exit + 1)) exit++;               // 往后找块出口
        if (StopCostTicks(v, r, entry) >= HoldCostTicks(v, r, entry, exit)) return null;   // 提前签发不亏
        return new PermitBlocker(null, s, WaitReason.Positional);
    }

    /// <summary>
    /// C_stop（拍）：本车不提前签发、要在块前第 entry-1 步停一下，比直接开过去多花的时间。
    /// = 减速 + 起步加速（GetDuration 的"停 / 不停"差值，不写常数）
    /// + StopPrecisionMs（停准对位）+ NonPipelineHandshakeMs（停稳后下发下一条设备任务到车起步的握手）。
    /// 不计许可问询来回：车开近路口时预放行 / 适配层提前问早已拿到许可，停下时不用再等一次来回。
    /// 适配层能预收下一段（SegmentQueue）时 = 0。若块入口动作是 Turn90，本来就要在停点停稳，差值只剩精度与握手。
    /// </summary>
    public double StopCostTicks(VehicleRuntime v, Route r, int entry) {
        if (_cfg.AdapterSegmentQueue) return 0;
        int p = entry - 1;   // 块前停点（近处必放之外，p 一定在已确认步之后）
        var actIn = r.Actions[p] ?? new MoveAction(MoveKind.MoveStraight);
        var actOut = r.Actions[entry] ?? new MoveAction(MoveKind.MoveStraight);
        var inAxis = r.Poses[Math.Max(0, p - 1)].Axis;
        var atAxis = r.Poses[p].Axis;
        TimeSpan Dur(MoveAction a, TravelAxis axis, bool fromRest) =>
            v.Model.GetDuration(a, new MotionContext(axis, v.Height, v.Load, fromRest, v.TimingMultiplier));   // 按本车实际高度 / 载货
        var withStop = Dur(actIn with { StopAtEnd = true }, inAxis, false) + Dur(actOut with { StopAtEnd = false }, atAxis, true);
        var passing  = Dur(actIn with { StopAtEnd = false }, inAxis, false) + Dur(actOut with { StopAtEnd = false }, atAxis, false);
        double extraMs = Math.Max(0, (withStop - passing).TotalMilliseconds) + _cfg.StopPrecisionMs + _cfg.NonPipelineHandshakeMs;
        return extraMs / _map.TickMs;
    }

    /// <summary>
    /// C_hold（拍）：现在就把禁停块 [entry, exit] 批给本车，会让别的车多等多久。
    /// 预约表只用来查"哪些车的路线会经过这个块、是第几步"；到达时间不用原窗口（原窗口不随晚点更新，会偏离），
    /// 而是按它当前已确认步重新推算：现在 + 计划里从已确认步走到该步的耗时——每拍按实际位置对齐，不会越偏越远。
    /// 本车走出块的时刻同样按当前位置推算。每台竞争车取最早到达的那一步，多等 = max(0, 本车出块拍 − 它到达拍)，求和；
    /// </summary>
    public double HoldCostTicks(VehicleRuntime v, Route r, int entry, int exit) {
        int now = _ticks.Now;
        int clear = now + v.ResidualTicks + VehicleRuntime.PlannedArrival(r, exit + 1) - VehicleRuntime.PlannedArrival(r, v.ConfirmedStep);

        var arrive = new Dictionary<int, int>();   // 竞争车 → 最早到达块的预计拍
        for (int k = entry; k <= exit; k++) {
            foreach (var (res, u) in Upcoming(v, r.Poses[k].CellIdx)) {
                int eta = now + VehicleRuntime.PlannedArrival(u.Route!, res.Step) - VehicleRuntime.PlannedArrival(u.Route!, u.ConfirmedStep);
                if (!arrive.TryGetValue(res.RmsId, out int old) || eta < old) arrive[res.RmsId] = eta;
            }
        }
        return arrive.Values.Sum(a => (double)Math.Max(0, clear - a));
    }

    /// <summary>
    /// 合法停点：末步总是合法；否则本格不是禁停格（层间线口对着的格也算），且车尾格一直算占用（TailCells = AlwaysOn）时
    /// Entry(s) 的每一格也都不是禁停格——车停在第 s 步时车尾可能还压在上一格，那格若是路口，路口等于没让出来。
    /// AlwaysOff / CrossAxisMovingOnly（停在段尾车尾即清空）停稳时没有车尾，不看 Entry。
    /// </summary>
    public bool IsLegalStop(VehicleRuntime v, Route r, int s) {
        // 优先查路线自带的停点表（规划时算好、随路线下发给适配层），保证内核与适配层判断一致
        if (r.LegalStops is { } ls && s >= 0 && s < ls.Count) return ls[s];
        return IsLegalStopCore(v, r, s, null);
    }

    /// <summary>合法停点的现场计算。startEntry = 路线开头"还没换过格"那几步的 Entry（null 时取车当前车尾格 ∪ 本格）</summary>
    public bool IsLegalStopCore(VehicleRuntime v, Route r, int s, IReadOnlyCollection<int>? startEntry) {
        if (s >= r.LastStep) return true;
        if (NoStop(r.Poses[s].CellIdx)) return false;
        return _cfg.TailCells != TailCellMode.AlwaysOn || !EntryCells(v, r, s, startEntry).Any(NoStop);

        bool NoStop(int c) => _map.Cells[c].NoStopFor(v.Load) || _spots.IsMouth(c);   // 层间线口对着的格同禁停格
    }

    /// <summary>
    /// Entry(s)：s 及其之前最近一个换格步的占格（同格步——原地换向 / 取放——沿用进入该格那一步的占格）；
    /// 前面没有换格步时 = startEntry（重规划时 = 旧路线进入起点那一步的占格），没有就用当前车尾格 ∪ 本格。
    /// </summary>
    public static IEnumerable<int> EntryCells(VehicleRuntime v, Route r, int s, IReadOnlyCollection<int>? startEntry = null) {
        for (int e = s; e >= 1; e--)
            if (r.Poses[e].CellIdx != r.Poses[e - 1].CellIdx) return v.FootprintOf(r, e);
        return (startEntry ?? v.TailCells).Append(r.Poses[s].CellIdx).ToList();
    }

    /// <summary>
    /// 规划成功后算整条路线的合法停点表（随路线下发）。新派车：起点 Entry = 车当前车尾格；
    /// 重规划（新路线第 0 步 = 旧路线已许可步）：起点 Entry = 旧路线进入该步的占格。在 ReplaceRoute 之前调用（v.Route 仍是旧路线）。
    /// </summary>
    public IReadOnlyList<bool> ComputeLegalStops(VehicleRuntime v, Route route) {
        IReadOnlyCollection<int>? startEntry = v.Route != null && v.GrantedStep >= 0
            ? EntryCells(v, v.Route, v.GrantedStep).ToList()
            : null;
        var flags = new bool[route.Poses.Count];
        for (int s = 0; s < flags.Length; s++) flags[s] = IsLegalStopCore(v, route, s, startEntry);
        return flags;
    }

    /// <summary>
    /// F. 签发：申请 step ≤ grantTo 的资源、改已许可步，内存马上生效（别的车从此绕开）；写库由调用方接着做，资源和已许可步在一个事务里。
    /// 唯一写 GrantedStep 的地方（许可模块内）。返回 false = 一步都没签
    /// </summary>
    private bool CommitGrant(VehicleRuntime v, Route r, int grantTo, List<ResourceClaim> pending) {
        // 资源只登记到实际签发的步为止；一次 TryAcquire：归一化 → 按 (类型, 编码) 排序 → 全成或全败
        var acq = _ledger.TryAcquire(v.RmsId, pending.Where(p => p.Step <= grantTo), r.RouteId, _clock.UtcNow, v.OccupiedCells());
        if (!acq.Ok) {
            // 试算已逐步通过、单写者内不会变：走到这里是实现缺陷。什么都没登记、什么都没写，不签发
            _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"车{v.RmsId} 签发到第 {grantTo} 步时资源申请失败（{acq.Block}），试算与申请不一致；本次不签发");
            return false;
        }
        foreach (var lease in acq.Acquired) _saves.SaveLease(lease);
        v.Grant(grantTo);
        v.Generation++;   // 已许可步变了，从旧 G 起的规划结果不得提交
        return true;
    }

    /// <summary>写进库、还没告诉车的放行，推送给车。返回有没有推</summary>
    public bool PushSaved(VehicleRuntime v) {
        if (v.Route is not { } r || v.SavedGrant <= v.ToldGrant) return false;
        v.TellGrant(_ticks.Now);
        _pushes.Add(new PermitPush(v.RmsId, r.RouteId, v.ToldGrant));
        return true;
    }

    /// <summary>
    /// 判据②：第 s 步所在格上，是否有计划更早、还没走到该格的作业车需要让行（原窗口过期了也照样让）。
    /// 分两步：① 取键——同窗比先后直接读窗口自带的定序键副本，不回查车辆；
    /// ② 判越过——回查他车状态、当前路线号与有效确认水位（旧残余窗口按活跃 RouteId 排除，不跳过该车的新活跃窗口）。
    /// 窗口副本与他车路线上的作业上下文不同版 → 冻结本步新增许可并告警，不退化为车号序。
    /// 他车收尾中 / 已请求取消（不会再按计划走）退出②，但它的水位 / 车尾 / 残余占用仍由①挡。
    /// 本车是死锁环的牺牲车、仍在豁免期时，不对环内那几台车让行。
    /// 脚下格：本车从已确认步起一直在这一格上（原地换向 / 取放，没离开过）时，②不按先后让行（让了也腾不出这格），
    /// 只拦"原窗口与本车在该格的窗口真有时段重叠"的他车——规划 / 提交都按投影守住了脚下格，正常不会出现；没有重叠的未来预约不构成阻塞。
    /// </summary>
    public PermitBlocker? YieldBlocker(VehicleRuntime v, Route r, int s) {
        int cell = r.Poses[s].CellIdx;
        // 只有"中途没离开过"才算脚下格；离开过再回来按原窗口先后正常判（防单行段对顶）
        bool onFoot = StaysOnCellUntil(v, r, s, cell);
        var mine = r.Reservations[s];
        var myKey = r.Job?.Key;
        foreach (var (res, u) in Upcoming(v, cell)) {
            if (u.IsClosing || u.CancelRequested) continue;
            if (v.YieldExempt is { } ye && ye.RouteId == r.RouteId && ye.RmsIds.Contains(u.RmsId)) continue;
            if (_lifts.Behind(u, res.Step, v)) continue;                                                          // 它要等本车用完提升机才走得到，让它就是互相等
            if (onFoot) {
                if (Tick.Overlaps(res.FromTick, res.ToTick, mine.FromTick, mine.ToTick)) return new PermitBlocker(u.RmsId, s, WaitReason.YieldOrder);
                continue;
            }
            // 窗口副本必须与他车当前路线的作业上下文同版；不一致说明键被改了却没同步，保守冻结本步并告警
            if (u.Route!.Job is not { } uj || uj.Version != res.KeyVersion || myKey == null) {
                _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                      $"判据②：车{u.RmsId} 路线 {res.RouteId} 的窗口定序键版本与作业上下文不一致（或本车路线缺键），冻结车{v.RmsId} 第 {s} 步新增许可");
                return new PermitBlocker(u.RmsId, s, WaitReason.YieldOrder);
            }
            bool earlier = res.FromTick < mine.FromTick || (res.FromTick == mine.FromTick && res.Key.CompareTo(myKey.Value) < 0);
            if (earlier && !NeedsMeFirst(u, res.Step, v, s)) return new PermitBlocker(u.RmsId, s, WaitReason.YieldOrder);
        }
        return null;
    }

    /// <summary>
    /// 计划上 u 先过，其实它要等本车先走：中间不能停的一段要一次放行。u 走到第 step 步要放行的那一段里，有一格计划上是本车先过，
    /// 而那一格就在本车第 s 步所在的这一段里，本车也得先等 u。让它就是互相等（两条层间线挨着，中间都不能停时会碰到）
    /// </summary>
    private bool NeedsMeFirst(VehicleRuntime u, int step, VehicleRuntime v, int s) {
        var r = u.Route!;
        while (step < r.LastStep && !IsLegalStop(u, r, step)) step++;
        while (s - 1 > v.GrantedStep && !IsLegalStop(v, v.Route!, s - 1)) s--;
        for (int k = u.GrantedStep + 1; k <= step; k++)
            if (_table.At(r.Poses[k].CellIdx).Any(w => w.RouteId == v.Route!.RouteId && w.Step >= s && w.FromTick < r.Reservations[k].FromTick)) return true;
        return false;
    }

    /// <summary>别的车计划要经过这一格、还没走到的窗口。冻结车不会来，只看物理占用；旧残余窗口不算；已越过的步不算</summary>
    private IEnumerable<(CellReservation Window, VehicleRuntime Car)> Upcoming(VehicleRuntime v, int cell) {
        foreach (var w in _table.At(cell))
            if (w.RmsId != v.RmsId && _vehicles.TryGetValue(w.RmsId, out var u) && u.State == VehicleState.Working && u.Route?.RouteId == w.RouteId && w.Step > u.ConfirmedStep)
                yield return (w, u);
    }

    /// <summary>车从已确认步到第 s-1 步一直在该格上（中途没离开过）。有旧路线残余段时位置以残余为准，按占用判断</summary>
    public static bool StaysOnCellUntil(VehicleRuntime v, Route r, int s, int cell) {
        if (v.Residual != null) return v.OccupiedCells().Contains(cell);
        int c = Math.Max(0, v.ConfirmedStep);
        if (s - 1 < c) return false;
        for (int k = c; k < s; k++)
            if (r.Poses[k].CellIdx != cell) return false;
        return true;
    }

    /// <summary>规划是否在第 p 步安排了等待：计划从第 p 步出发的拍晚于计划到达第 p 步的拍</summary>
    public static bool IsPlannedWait(Route r, int p) =>
        p >= 0 && p < r.LastStep && r.Reservations[p + 1].FromTick > VehicleRuntime.PlannedArrival(r, p);

    /// <summary>
    /// 计划等待点保护：在哪等由规划器决定。
    /// 规划在第 s-1 步安排了等待（通常是稀缺度低的格），而执行是"拿到许可就走"：不加保护的话，车会一路开到
    /// 冲突格正前方（多是路口、巷道口这类瓶颈）才被让行挡住，稀缺度权重就只影响了选路、没影响在哪等。
    /// 规则：还没到计划出发拍时，向前看到下一个计划等待点为止，任一格需要按判据②让行，就停在第 s-1 步；
    /// 冲突提前消失（对方已过）就提前走；到了计划出发拍不再保护，回到逐格判据。
    /// </summary>
    public PermitBlocker? PlannedWaitBlocker(VehicleRuntime v, Route r, int s) {
        if (!IsPlannedWait(r, s - 1) || _ticks.Now >= r.Reservations[s].FromTick) return null;
        // 一直看到下一个计划等待点（或终点）为止，中途截断会漏掉视野外的冲突，
        // 让车提前离开低稀缺度等待点、开到瓶颈前才被挡
        for (int k = s; k <= r.LastStep; k++) {
            if (YieldBlocker(v, r, k) is { } yb) return new PermitBlocker(yb.BlockedByRmsId, s, WaitReason.YieldOrder);
            if (IsPlannedWait(r, k)) break;    // 后面的冲突由下一个计划等待点负责
        }
        return null;
    }

    /// <summary>
    /// 统一优先序：当前活跃作业的完整定序键（优先级降序, 作业创建 / 首次提交 UTC 升序, 车号升序），越小越优先。
    /// 用于牺牲车选择、预放行与晚点重排的评估顺序。没有活跃作业的车排在最后（只按车号）
    /// </summary>
    public static OrderKey KeyOf(VehicleRuntime v) => v.ActiveJob?.Key ?? new OrderKey(int.MinValue, DateTime.MaxValue, v.RmsId);

    /// <summary>
    /// 预放行终点（用户 2026-12-02 定）：
    /// 视野 = min(g + MaxSegmentCells, 末步)；视野内没有拐点 → 直行放到视野末端；
    /// 视野内第一个拐点（Actions[t] = Turn90，拐点格 = Poses[t-1]）→ 只锁到拐出后第 PreGrantStops 个合法停点（默认 1），
    /// 少锁几格；拐出后的格若是禁停格，顺延到下一个合法停点（段尾必须是合法停点）。
    /// 只决定 to，逐格判据仍在 EvaluatePermit 里。
    /// </summary>
    public int PreGrantTo(VehicleRuntime v, Route r) {
        int g = v.GrantedStep;
        int horizon = Math.Min(g + _cfg.MaxSegmentCells, r.LastStep);
        for (int t = g + 1; t <= horizon; t++) {
            if (r.Actions[t]?.Kind != MoveKind.Turn90) continue;
            int need = Math.Max(1, _cfg.PreGrantStops);
            for (int s = t; s < r.LastStep; s++)
                if (IsLegalStop(v, r, s) && --need == 0) return s;
            return r.LastStep;
        }
        return horizon;
    }

    /// <summary>
    /// 重评估：事件驱动放行 + 预放行。候选 = 有挂起 / 在待重评估清单 / 剩余已许可格 ≤ PreGrantCells；
    /// 按统一优先序评估到 PreGrantTo，已许可步前进才通过 PermitAvailable 推给适配层（绝对步序，重复推送无副作用）。
    /// </summary>
    public void Reevaluate() {
        foreach (var v in _vehicles.Values.Where(v => v.State == VehicleState.Working && v.Route != null).OrderBy(KeyOf).ToList())
            _guard.Run("放行", v.RmsId, () => Reevaluate(v));
    }

    /// <summary>只重评估这一台车。返回有没有拿到新许可（还没写进库的也算，写成后再推送）</summary>
    public bool Reevaluate(VehicleRuntime v) {
        if (!CanGrant(v) || v.Route is not { } r || v.GrantedStep >= r.LastStep) return false;
        // 剩余已许可格数要算上旧路线残余段：车还在走残余段时，新路线不提前许可，避免多占格挡别人
        // 剩余许可步数按 c* / rc*（原地步推不动 c，按 c 算会让预放行触发偏晚）
        int remaining = v.GrantedStep - v.EffectiveConfirmedStep() + (v.Residual != null ? v.Residual.Granted - v.EffectiveResidualStep() : 0);
        if (v.HoldBlocker == null && !v.PendingReeval && remaining > _cfg.PreGrantCells) return false;
        int before = v.GrantedStep;
        EvaluatePermit(v.RmsId, r.RouteId, before + 1, PreGrantTo(v, r));
        if (v.GrantedStep <= before) return false;
        // 推送先记下，等本次操作（含收件箱）全部处理完再发布，订阅者不会在写者半途被回调
        if (!v.GrantUnsaved) _pushes.Add(new PermitPush(v.RmsId, r.RouteId, v.GrantedStep));
        return true;
    }
}
