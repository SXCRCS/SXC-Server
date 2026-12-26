using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 规划 → 提交 → 下发：
/// 规划依据 MakePlanBasis（不可变 PlanningView 快照）→ 规划 PlanRoute → 提交复查 CheckCommit（代次 / 起点 / 拍 / 跨车冲突）→
/// 原子写组 CommitAndDispatch（软预约 + 路线 + 续程 / 排队新值一次落库，失败回滚内存）→ 下发（返回标 Dispatched，抛异常进下发结果未知）；
/// 覆盖式重发 ReplaceRoute（旧路线已许可未走完的部分转残余占用）；冻结服务 ServiceFreezes（落库待对账整车重写 StartRewrite / FinishRewriteAsync、下发结果未知同号重发）。
/// 失败只丢规划结果，不碰任何执行期占用；已许可不可撤回。
/// 只在循环线程上调用（PlanRoute 也可在线程池上对不可变快照执行）；只依赖执行跟踪、车辆 / 路线状态机、段许可、请求记账、资源租约、
/// 货位有货判据、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// 提交入口 SubmitMove 三段式链路（SubmitBegin / PlanDetached / SubmitFinish）仍在 SiteRuntime。
/// </summary>
internal sealed class RouteDispatcher(RuntimeContext ctx, VehicleFlags flags, GoodsState goods, PermitService permits, RequestTracker requests, RouteLifecycle routes, VehicleLifecycle life, ExecutionTracker exec)
{
    private readonly SiteMap _map = ctx.Map;
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly IVehicleCommandPort _cmd = ctx.Cmd;
    private readonly IKernelStore _store = ctx.Store;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly ReservationTable _table = ctx.Table;
    private readonly ResourceLedger _ledger = ctx.Ledger;
    private readonly DistanceCache _dist = ctx.Dist;
    private readonly PathPlanner _planner = ctx.Planner;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelIo _io = ctx.Io;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly VehicleFlags _flags = flags;
    private readonly GoodsState _goods = goods;
    private readonly PermitService _permits = permits;
    private readonly RequestTracker _requests = requests;
    private readonly RouteLifecycle _routes = routes;
    private readonly VehicleLifecycle _life = life;
    private readonly ExecutionTracker _exec = exec;
    private readonly LiftZone _lifts = ctx.Lifts;
    private readonly EvasionConfig _evasion = ctx.EvasionCfg;

    public static IReadOnlyCollection<int>? MergeObstacles(IReadOnlyCollection<int>? obs, IReadOnlyCollection<int>? extra) {
        if (extra == null || extra.Count == 0) return obs;
        if (obs == null || obs.Count == 0) return extra;
        var merged = new HashSet<int>(obs);
        merged.UnionWith(extra);
        return merged;
    }

    /// <summary>规划失败的空路线（规划器自检失败 / 异常时按"搜索截断"处理，可重试）</summary>
    public static Route FailedRoute(string routeId) =>
        new(routeId, Array.Empty<Pose>(), Array.Empty<MoveAction?>(), Array.Empty<CellWindow>(), Array.Empty<ResourceNeed>(),
            0, 0, false, RouteFailReason.SearchLimitExceeded);

    /// <summary>
    /// 能否覆盖当前 Route：没有残余占用，或者有残余但新 Route 还没许可过第 0 步之后的格。
    /// 后一种情况直接替换当前 Route、保留原残余，不会出现"残余套残余"。
    /// </summary>
    public bool CanReplace(VehicleRuntime v) => (v.Residual == null || v.GrantedStep == v.ConfirmedStep) && !InLift(v);

    /// <summary>此刻能不能给这台车换一条路线（没有路线的看能不能提交）：可以提交、残余允许替换、没进提升机口，后面还有没放行的步</summary>
    public bool CanReroute(VehicleRuntime v) => CommitBlockedReason(v) is null && CanReplace(v) && (v.Route is not { } r || v.GrantedStep < r.LastStep);

    /// <summary>进了层间线或轿厢的不换路线。掉线、重启后预约没了的要重新算一次去原终点的路，不算换路</summary>
    private bool InLift(VehicleRuntime v) => v.Route is { } r && _table.HasRoute(r.RouteId) && _lifts.Inside(v);

    /// <summary>已放行进轿厢、还没放行开出来：下一步就要乘梯，或刚乘到、还在轿厢里</summary>
    private static bool InCabin(VehicleRuntime v) => v.Route is { } r
        && (r.Actions[v.GrantedStep]?.Kind == MoveKind.ChangeLayer || v.GrantedStep < r.LastStep && r.Actions[v.GrantedStep + 1]?.Kind == MoveKind.ChangeLayer);

    /// <summary>新路线从轿厢里起步，第一次开动就是乘梯</summary>
    private static bool RidesFirst(Route r) => r.Actions[Enumerable.Range(1, r.LastStep).FirstOrDefault(s => r.Poses[s].CellIdx != r.Poses[0].CellIdx)]?.Kind == MoveKind.ChangeLayer;

    /// <summary>沿用当前路线用途、续程与排队不变的提交意图（重规划 / 晚点重排 / 死锁解除用）</summary>
    public static CommitIntent KeepIntent(VehicleRuntime v, string label) =>
        new(v.Route?.Purpose ?? RoutePurpose.BusinessMove, v.Continuation, RequestTracker.PendingAfterReroute(v), label);

    /// <summary>
    /// 规划 → 提交软预约 → 落库 Route → 下发。失败只丢规划结果，不碰任何执行期占用。
    /// 作业中的车从 GrantedStep 起重规划（已许可不可撤回），旧 Route 已许可未走完的部分转为残余占用。
    /// 落库与下发拆成两个阶段，失败语义不同（见 CommitAndDispatch）。
    /// intent 给出路线用途与提交后续程 / 排队的新值，随原子写组一起落库
    /// </summary>
    public async Task<MoveResult> PlanAndDispatchAsync(VehicleRuntime v, int goalCell, JobContext job, bool dryRun, IEnumerable<int>? obstacles, bool isReplan,
                                       IReadOnlySet<int>? excludeSoft = null, CommitIntent? intent = null) {
        // 冻结 / 收尾中的车不提交新路线（排队、重规划、晚点重排、死锁解除各入口统一在这里兜住）
        if (!dryRun && CommitBlockedReason(v) is string blocked) return MoveResult.Refuse(blocked);
        var basis = MakePlanBasis(v, obstacles, excludeSoft, goalCell);
        if (await NewRouteIdAsync(v).ConfigureAwait(false) is not string routeId)
            return MoveResult.Refuse("路线号序列不可用（存储异常），本次不规划", outcome: CommitOutcome.PersistFailed);
        var route = PlanRoute(v, basis, goalCell, routeId) with { Job = job };
        MoveResult res;
        if (!route.Success) res = new MoveResult(false, null, route.FailReason, $"规划失败：{route.FailReason}");
        else if (dryRun) return new MoveResult(true, null, RouteFailReason.None, $"试算成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s（未提交）");
        else res = await CommitAndDispatchAsync(v, route, basis, intent ?? KeepIntent(v, isReplan ? "重规划" : "派车")).ConfigureAwait(false);
        // 防抖②：作业车规划失败 / 提交被拒后立即重评估许可（规划期间冻结的是新增许可，不能让它等到下一拍）
        if (!res.Accepted && v.Route != null) await _permits.ReevaluateAsync().ConfigureAwait(false);
        return res;
    }

    /// <summary>
    /// 换一条路线，返回有没有换成。closed = 不能走的格（堵车时对方挡住的格）；ignore = 不看谁的预约（它们正停着等，计划已失真）。
    /// 给了 closed 就直接去原终点（正在让路的也不再回去让）；没给就保持现在这条路线的终点和用途（货物、载货变化，晚点重排）
    /// </summary>
    public async Task<bool> ReplanAsync(VehicleRuntime v, IReadOnlyCollection<int>? closed, string why, IReadOnlySet<int>? ignore = null) {
        if (v.Route is not { } r || !CanReroute(v)) return false;
        if (v.ActiveJob is not { } job) {   // 缺作业键不能提交（不退化为车号序）
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {why}：当前路线缺少作业上下文，不能重规划，需人工处理");
            return false;
        }
        bool home = closed is not null && v.Continuation is not null;
        var res = await PlanAndDispatchAsync(v, home ? v.Continuation!.GoalCell : r.Poses[r.LastStep].CellIdx, job, false, closed, isReplan: true, ignore,
                                             home ? new CommitIntent(RoutePurpose.BusinessMove, null, RequestTracker.PendingAfterReroute(v), why) : KeepIntent(v, why)).ConfigureAwait(false);
        if (res.Accepted) v.ReplanCount++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {why}：{res.Message}");
        return res.Accepted;
    }

    /// <summary>新路线号；取号失败返回 null（不规划）</summary>
    public Task<string?> NewRouteIdAsync(VehicleRuntime v) => _io.NewIdAsync('R', v.RmsId, "路线号");

    /// <summary>
    /// 此刻不能给该车提交新路线的原因（null = 可以提交）。
    /// ① 新增许可冻结（下发结果未知 / 落库待对账）；② 收尾中（路线已失败 / 取消，还没有有效停稳证据）
    /// </summary>
    public static string? CommitBlockedReason(VehicleRuntime v) {
        if (v.Freeze is { } f) return f == StoreFreeze.DispatchUnknown ? "上一条路线下发结果未知，正在按同一路线号重发" : "落库状态待对账，新增许可已冻结";
        if (v.IsClosing) return "当前路线收尾中，等待停稳证据";
        if (v.AwaitsIdle) return "重启前的路线不续跑，等车空闲后按实际位置恢复";
        if (v.PositionUnsure) return $"车报的位置 Cell{v.LastReportedCell} 不在放行范围内，等它下次上报";
        return null;
    }

    /// <summary>软单向：逆向的一步 → 多算几秒；没有启用为 null</summary>
    public IReadOnlyDictionary<(int From, int To), double>? Against { get; set; }

    /// <summary>规划依据。gone = 当作已经开走的车（向外扩散时试算用，这样的依据不能拿去提交）</summary>
    public PlanBasis MakePlanBasis(VehicleRuntime v, IEnumerable<int>? obstacles, IReadOnlySet<int>? excludeSoft = null, int? goalCell = null, IReadOnlySet<int>? gone = null) {
        int now = _ticks.Now;
        if (_lifts.OutBehind(v) is { Count: > 0 } behind) { if (excludeSoft is not null) behind.UnionWith(excludeSoft); excludeSoft = behind; }
        _exec.UpdateDelays(now);   // 规划前先刷新各车顺延量（不等到下一拍），投影按当前实际进度
        Pose start; int startTick;
        if (v.Route == null) { start = v.LastConfirmed; startTick = now; }
        else {
            var r = v.Route;
            start = r.Poses[v.GrantedStep];
            // 预计走到 GrantedStep 的拍 = 当前拍 + 更早那条旧路线剩下的时长 + 计划里从已确认步到已许可步的时长
            startTick = now + v.ResidualTicks + Math.Max(0, VehicleRuntime.PlannedArrival(r, v.GrantedStep) - VehicleRuntime.PlannedArrival(r, v.ConfirmedStep));
        }
        var obs = obstacles as IReadOnlyCollection<int> ?? obstacles?.ToList();
        var goodsBlocked = _goods.ComputeLoadedGoodsBlocked(start.CellIdx, goalCell, v.Load);
        var others = gone is { Count: > 0 } ? _vehicles.Where(x => !gone.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value) : _vehicles;
        var view = new PlanningView(others, _table, _ledger, _cfg, now, v.RmsId, MergeObstacles(obs, goodsBlocked), excludeSoft, start.CellIdx) { Against = Against, SpreadSeconds = _evasion.SpreadRatio * EvasionService.CellSeconds(v) };
        return new PlanBasis(start, startTick, view, v.Generation, v.Route?.RouteId, v.Route != null ? v.GrantedStep : -1,
                             v.Height, v.Load, obs, excludeSoft, now, goalCell, _goods.Version, goodsBlocked);
    }

    public Route PlanRoute(VehicleRuntime v, PlanBasis basis, int goalCell, string routeId, TravelAxis? goalAxis = null) {
        // Defer 条件 1：规划在途期间该车的许可请求一律 Defer。
        // 这里是循环线程内的同步规划（换路 / 排队重试 / 避让等决策链需要当场拿结果），外部观察不到在途；
        // 业务提交的线程池规划在 SubmitBegin / SubmitFinish 之间真实置位（见 SubmitMoveAsync）
        v.PlanningInFlightCount++;   // 循环内同步规划同样计数
        // 本次搜索固定使用规划依据里的高度 / 载货
        try { return _planner.Plan(_map, v.Model, v.TimingMultiplier, basis.Start, basis.StartTick, basis.Height, basis.Load,
                                   goalCell, basis.View, _cfg, _dist, routeId, goalAxis); }   // 临时退让传目标轴
        catch (PlannerInvariantException ex) {
            // 规划器自检失败是程序缺陷——告警并按"搜索截断"处理（可重试，不当作可证不可达），不让异常冲出写入口
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 规划器自检失败，丢弃本次规划结果：{ex.Message}");
            return FailedRoute(routeId);
        }
        finally { v.PlanningInFlightCount = Math.Max(0, v.PlanningInFlightCount - 1); }   // 与上面的加一成对
    }

    /// <summary>
    /// 提交校验。① 规划依据：本车代次、旧路线号、起点步、高度 / 载货与规划时一致（任一不符 = 基于过期状态的结果，丢弃重算）；
    /// ② 用同样的障碍 / 牺牲车豁免重建"当前完整投影"，新路线每一步窗口（含第 0 步脚下格）都必须空闲——软预约（含顺延、跟车间隔）、
    /// 执行占用含车尾、收尾 / 冻结永久占用、残余、隔离都在里面。返回拒绝原因，null = 通过。只判不写，通过后才 Commit
    /// </summary>
    public string? CheckCommit(VehicleRuntime v, Route route, PlanBasis basis, int now) {
        if (InLift(v)) return "车进了层间线或轿厢，开出来以前不换路线";
        // 执行器只有乘梯前才等提升机允许，换成直接开出来的路线会从轿厢里闯出来
        if (InCabin(v) && !RidesFirst(route)) return "车在轿厢里还没乘梯，重新算的路线不能从原来那层开出来";
        if (_lifts.Ring(v, route) is int by) return $"车{by} 停在要去的那一层提升机口里，正等本车占着的提升机，换成这条会互相等死";
        if (v.Generation != basis.Generation || v.Route?.RouteId != basis.OldRouteId
            || (v.Route != null && v.GrantedStep != basis.StartStep) || v.Height != basis.Height || v.Load != basis.Load)
            return "规划依据已过期（车辆状态 / 路线 / 已许可步 / 高度载货有变化），丢弃重算";
        if (now != basis.BuiltAtTick)   // 起点拍与窗口按构造时的拍算，拍变了必须重规划，不能平移
            return $"规划依据构造于第 {basis.BuiltAtTick} 拍，当前已是第 {now} 拍，丢弃重算";
        var goodsBlocked = _goods.Version == basis.GoodsVersion
            ? basis.GoodsBlocked
            : _goods.ComputeLoadedGoodsBlocked(route.Poses[0].CellIdx, basis.GoalCell, v.Load);
        var current = new PlanningView(_vehicles, _table, _ledger, _cfg, now, v.RmsId, MergeObstacles(basis.Obstacles, goodsBlocked), basis.ExcludeSoft, route.Poses[0].CellIdx);
        bool atStart = true;   // 首次离开起点格之前的各步按起点豁免口径复查（只对牺牲车生效）
        for (int s = 0; s < route.Reservations.Count; s++) {
            var w = route.Reservations[s];
            atStart &= w.CellIdx == route.Poses[0].CellIdx;
            bool free = atStart ? current.IsFreeFromStart(w.CellIdx, w.FromTick, w.ToTick, out _) : current.IsFree(w.CellIdx, w.FromTick, w.ToTick, out _);
            if (!free)
                return $"提交复查：第 {s} 步 Cell{w.CellIdx} [{w.FromTick},{(w.ToTick == Tick.Forever ? "∞" : w.ToTick.ToString())}) 与当前占用投影冲突，丢弃草稿";
        }
        return null;
    }

    /// <summary>
    /// 提交软预约 → 原子写组落库 → 下发（临时退让也走这里）。
    /// 新 Route（用途 / 请求 / 续程身份 / 提交版本）、G=0、旧路线删除、续程 / 排队 / 请求进展新值、位置组、状态、待发命令
    /// 是一个原子写组；写组成功后内存才算提交，之后才允许外部发送。写组抛异常 = 提交结果不明：按提交版本向存储核对——
    /// 已写成则照常继续；确认没写成则内存回滚（库里本来就是旧状态，不需要补偿写）；核对不了则回滚内存并进 PersistFault 对账。
    /// 返回 Outcome 分型，调用方只有在"确定无副作用"时才能换候选
    /// </summary>
    public async Task<MoveResult> CommitAndDispatchAsync(VehicleRuntime v, Route route, PlanBasis basis, CommitIntent intent) {
        int now = _ticks.Now;
        // 提交前复查规划依据与当前完整投影，失败丢草稿，不碰任何车辆状态与执行期占用
        if (CheckCommit(v, route, basis, now) is string reject)
            return MoveResult.Refuse(reject, outcome: CommitOutcome.ConflictNoSideEffect);
        // 最终临时停靠按最新状态再查一次（无末步豁免）
        if (intent.FinalStop?.Invoke(route) is string stopReject)
            return MoveResult.Refuse($"最终停靠检查不通过：{stopReject}", outcome: CommitOutcome.ConflictNoSideEffect);

        long version = v.CommitVersion + 1;
        // 临时退让路线绑定续程链身份；续程记录的当前临时路线号随新路线原子更新（嵌套退让 / 普通重规划临时路线都一样）
        var cont = intent.Continuation;
        if (intent.Purpose == RoutePurpose.TemporaryEvasion && cont != null)
            cont = cont with { TempRouteId = route.RouteId, ContinuationId = cont.ContinuationId ?? $"C-{route.RouteId}" };
        // 合法停点表：按内核同一套规则（禁停格 + 车尾 Entry）算好，随路线下发，适配层选段尾直接查表，与内核签发一致
        route = route with {
            LegalStops = _permits.ComputeLegalStops(v, route),
            Purpose = intent.Purpose, CommitVersion = version,
            ContinuationId = intent.Purpose == RoutePurpose.TemporaryEvasion ? cont?.ContinuationId : null,
            // 每步动作占格快照与合法停点表同处算好随路线携带，运行期不读
            Footprints = Enumerable.Range(0, route.Poses.Count).Select(s => (IReadOnlyList<int>)v.FootprintOf(route, s)).ToList(),
        };
        // 请求进展沿用同一请求号的记账（临时退让 / 续程 / 重规划不新建基准），新请求才新建
        string? reqId = route.Job?.RequestId;
        var progress = reqId == null ? v.ReqProgress
                     : v.ReqProgress?.RequestId == reqId ? v.ReqProgress
                     : _requests.NewProgress(v, reqId, intent.Purpose == RoutePurpose.TemporaryEvasion && cont != null ? cont.GoalCell : route.Poses[route.LastStep].CellIdx);
        var command = new DispatchCommandRecord($"CMD-{route.RouteId}", route.RouteId, version, DispatchStatus.Prepared);

        // 提交前的快照，只用于写组失败时恢复内存（此时还没下发）
        var snap = (Mark: v.Mark(), RState: v.RouteState, RTick: v.RouteStateSinceTick,   // 整条路线状态记录一并快照
                    Hold: v.HoldBlocker, Delay: v.DelayTicks,
                    // 待重评估与下发确认状态一并快照，回滚时恢复
                    Pend: v.PendingReeval, PendSince: v.PendingSinceTick, PendCause: v.PendingCause, PendAlarm: v.PendingAlarmTick,
                    Unconfirmed: v.DispatchUnconfirmed,
                    Cont: v.Continuation,
                    Pending: v.Pending, Progress: v.ReqProgress, Command: v.Command,
                    Exempt: v.YieldExempt);        // 牺牲车豁免一并快照
        string? oldRouteId = v.Route?.RouteId;
        string label = intent.Label;

        // 可调度的车有了路线即作业中（派生）。前提由 SubmitMove 等入口保证，
        // 这里在任何改动之前做不变量校验（冻结车不能被提交路线；开发阶段直接抛异常暴露调用方缺陷）
        if (v.Life != VehicleLife.Schedulable || !v.Online)
            throw new InvalidOperationException($"车{v.RmsId} 处于 {v.State}（生命周期 {v.Life}，在线 {v.Online}），不能提交路线");

        // 复查已通过：整条路线的软预约一次写入（全成或全败）；窗口带作业定序键副本
        // 本次提交之后不再留在执行槽里的其他请求 = 被同车新请求覆盖（仍在槽里的声明随操作收尾丢弃；写组回滚时同样丢弃）
        foreach (var heldRid in RequestTracker.SlotRequestIds(v).Where(x => x != reqId).ToList())
            RequestTracker.DeclareEnd(v, heldRid, RequestOutcome.Superseded, v.Route?.Job?.RequestId == heldRid ? v.Route.RouteId : null, $"被同车新请求 {reqId ?? "（无请求号）"} 覆盖（{label}）");
        _table.Commit(v.RmsId, route);

        // ---------- 内存草稿：换路线（旧路线已许可未走完的部分转残余）、状态、续程 / 排队 / 进展 / 待发命令 ----------
        ReplaceRoute(v, route, now);
        v.ApplyRouteState(_routes.NewRouteState(route), now);   // 新路线初始化为已规划：内存草稿，随下面写组的位置组原子落库
        v.Generation++;                // 换了路线
        // 死锁环的牺牲车——豁免绑定这条新路线（失败则随快照恢复，不留豁免）
        v.YieldExempt = basis.ExcludeSoft is { Count: > 0 } exSoft ? (route.RouteId, exSoft) : null;
        _flags.SetHold(v, null);
        v.DelayTicks = 0;
        VehicleFlags.ClearPendingReeval(v);   // 换了新路线，旧的待重评估记账作废
        v.Continuation = cont; v.Pending = intent.Pending; v.ReqProgress = progress; v.Command = command;
        // 写组携带整行快照（内存草稿已是提交后的完整新值；提交版本写完才记入内存，快照里显式带上本次版本）
        var commitOp = _io.NewOp("RouteCommit", v.RmsId, route.Job?.RequestId);   // 写组带操作身份，存储同事务写回执
        var group = new RouteCommitGroup(_io.BuildSnapshot(v) with { CommitVersion = version, LastOperationId = commitOp.OperationId }, oldRouteId, commitOp);

        // ---------- 阶段一：原子写组（尚未下发） ----------
        Exception? writeError = null;
        try { await _io.WaitStoreAsync(_store.CommitRouteGroupAsync(group), "CommitRouteGroupAsync").ConfigureAwait(false); }
        catch (Exception ex) { writeError = ex; }
        bool committed = writeError == null;
        v.CommitVersion = version;   // 不管写没写成，这个号都用掉：没写成的可能迟到才写进库，复用同号会被库拒绝，或把那次迟到的写入当成下一次已写成
        if (!committed) {
            // 提交结果不明：按提交版本核对（失败界限）——写成了就照常继续，确定没写成就回滚内存，核对不了也回滚内存并冻结对账
            try {
                // 先按操作号查回执，查不到再按提交版本核对；任一证明已写成即按已提交继续
                committed = await _io.WaitStoreAsync(_store.GetOperationAsync(group.Op!.OperationId), "GetOperationAsync").ConfigureAwait(false) is not null
                            || await _io.WaitStoreAsync(_store.GetCommitVersionAsync(v.RmsId), "GetCommitVersionAsync").ConfigureAwait(false) >= version;
            }
            catch (Exception ex2) {
                Rollback();
                _flags.EnterPersistFault(v, route.RouteId, ex2);
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                      $"车{v.RmsId} 新路线 {route.RouteId} 写组失败且核对不了提交版本（尚未下发），内存已恢复原状态，转对账：{writeError!.Message}");
                return MoveResult.Refuse($"落库失败，提交结果待对账：{writeError.Message}", outcome: CommitOutcome.PersistFailed);
            }
            if (!committed) {
                Rollback();
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                      $"车{v.RmsId} 新路线 {route.RouteId} 写组失败（已核对未写入，尚未下发），已恢复原状态：{writeError!.Message}");
                return MoveResult.Refuse($"落库失败，已恢复原状态：{writeError.Message}", outcome: CommitOutcome.PersistFailed);
            }
            _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"车{v.RmsId} 新路线 {route.RouteId} 写组抛异常，但核对提交版本 {version} 已写成，按已提交继续：{writeError!.Message}");
        }
        KernelIo.OnOpPersisted(v, commitOp);   // 写组已写成（或核对已写成）：记下最近操作号
        v.Generation++;
        _state.ChangeVersion++;   // 换了路线，排队的请求可能可以重试了
        // 写组已成功：记下被替换的旧路线、发结构化 RouteReplaced（下发前发，下发里重入的停稳步能对上旧路线号）
        if (snap.Mark.Route is { } old) {
            _exec.OnRouteReplacedCommitted(v, old, snap.Mark.Confirmed, snap.Mark.Granted, route, label);
            _routes.AuditRouteSuperseded(v, old, snap.RState, route);   // 旧路线 → 失败（被覆盖），与 RouteReplaced 配对
        }
        _routes.OnRouteCommitted(v, route, label);   // 写组成功后才发"已规划"审计

        // ---------- 阶段二：下发。抛异常 = 结果未知（可能已送达，甚至已经重入拿到了新路线的许可）：
        // 不回滚、保留新路线与残余，冻结新增许可，Pump 按同一路线号幂等重发；超时转收尾 ----------
        // Defer 条件 2：下发后到适配层确认收到（Accepted / Executing / 新路线的位置确认）之前，许可一律 Defer。
        // 模拟适配层在 DispatchRouteAsync 里同步回 Accepted（同线程重入门锁），所以下发返回时通常已确认
        v.DispatchUnconfirmed = true;
        try {
            await _io.WaitDeviceAsync(ct => _cmd.DispatchRouteAsync(v.RmsId, route, ct), "下发路线").ConfigureAwait(false);
        } catch (Exception ex) {
            // 下发调用里同线程重入可能已经结束了这条路线（如单步路线回了 Completed），那就没有要重发的了
            if (v.Route?.RouteId == route.RouteId) {
                await MarkDispatchedAsync(v, route.RouteId).ConfigureAwait(false);
                // 已有本路线的接收证据（命令已接受）→ 按已送达处理，不进"结果未知"（与证据和异常谁先处理无关）；
                // 路线已不在可重发状态（重入里已转收尾 / 已请求取消）也不进；否则进结果未知、同号重发
                if (v.Command is { Status: DispatchStatus.Accepted } acc && acc.RouteId == route.RouteId)
                    _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                          $"车{v.RmsId} 路线 {route.RouteId} 下发调用抛异常（{ex.Message}），但已收到本路线的接收证据，按已送达处理，不重发");
                else if (v.RouteRunning) {
                    _flags.EnterDispatchUnknown(v, ex);
                    // Unknown 持久化，重启后先对账。写不进也不抛：路线已经提交了，先记在内存里，由落库对账整行重写
                    if (!await _flags.TryPersistSyncAsync(v, () => _exec.SetCommandStatusAsync(v, route.RouteId, DispatchStatus.Unknown, sync: true), "待发命令").ConfigureAwait(false)
                        && v.Command is { } cmd && cmd.RouteId == route.RouteId && RouteStateRules.CommandCanAdvance(cmd.Status, DispatchStatus.Unknown)) v.Command = cmd with { Status = DispatchStatus.Unknown };
                }
            }
            return new MoveResult(true, route.RouteId, RouteFailReason.None,
                $"{label}已提交（{route.Poses.Count} 步），下发结果未知：{ex.Message}；新增许可已冻结，内核按同一路线号重发",
                Outcome: CommitOutcome.DispatchUnknown);
        }
        await MarkDispatchedAsync(v, route.RouteId).ConfigureAwait(false);
        await _exec.SetCommandStatusAsync(v, route.RouteId, DispatchStatus.Sent, sync: false).ConfigureAwait(false);
        return new MoveResult(true, route.RouteId, RouteFailReason.None,
            $"{label}成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s", Outcome: CommitOutcome.Committed);

        // 写组确定没写成（或核对不了）时恢复内存：删新路线软预约，按提交前的快照恢复旧路线（含全部窗口）、水位、残余、状态和其余字段
        void Rollback() {
            _table.RemoveRoute(route.RouteId);
            v.Restore(snap.Mark);
            v.ApplyRouteState(snap.RState, snap.RTick);   // 不是迁移：新路线从未存在，不发审计
            _flags.SetHold(v, snap.Hold);   // 挂起记录只经 SetHold 写；待重评估状态紧接着按快照恢复
            v.DelayTicks = snap.Delay;
            v.PendingReeval = snap.Pend; v.PendingSinceTick = snap.PendSince; v.PendingCause = snap.PendCause; v.PendingAlarmTick = snap.PendAlarm;
            v.DispatchUnconfirmed = snap.Unconfirmed;
            v.Continuation = snap.Cont; v.Pending = snap.Pending; v.ReqProgress = snap.Progress; v.Command = snap.Command;
            v.YieldExempt = snap.Exempt;
            v.Generation++;
            if (snap.Mark.Route is { } old) {
                _table.RemoveRoute(old.RouteId);
                _table.Commit(v.RmsId, old);
            }
            _state.ChangeVersion++;
        }
    }

    /// <summary>
    /// 下发返回后把路线标为 Dispatched——只在路线没变、状态还是 Planned 时回写。
    /// 下发调用里适配层同线程重入回的 Executing / Completed / Rejected 已经推进或结束了路线，不能被 Dispatched 覆盖成"未执行"。
    /// </summary>
    public Task MarkDispatchedAsync(VehicleRuntime v, string routeId) {
        // 经唯一入口：已规划 → 已下发（原因 = 下发调用返回）
        if (v.Route?.RouteId == routeId && v.RouteStatus == RouteStatus.Planned)
            return _routes.ChangeRouteStateAsync(v, RouteStatus.Dispatched, RouteStateCause.DispatchReturned, "下发调用返回");
        return Task.CompletedTask;
    }

    /// <summary>
    /// 定时拍里处理冻结（恢复期也处理）。两种冻结各自计时、各自解除，可同时成立——
    /// ① PersistFault：每 PersistRetryIntervalTicks 拍把当前内存状态整组重写，成功才解除（不动下发结果未知）；
    /// ② DispatchUnknown：只有路线仍可重发（活跃且未请求取消，RouteRunning）才每 DispatchRetryIntervalTicks 拍按同一路线号重发，
    /// 成功解除（是否收到仍按 Accepted / Executing / 位置确认判定）；收尾中的路线停止重发（重发 = 把已作废的命令再发给设备）；
    /// 已请求取消的路线不重发，等停稳证据；超过 DispatchRetryTimeoutTicks 仍无结论 → 转收尾（意图：取消中 = 已取消，否则失败），占用保持，等停稳证据 / 人工
    /// </summary>
    public async Task ServiceFreezesAsync(int now) {
        var started = new List<Task>();
        foreach (var v in _vehicles.Values.Where(x => x.PersistFaulted && x.Rewrite is null && now >= x.PersistRetryTick).ToList())
            if (_guard.Run("开始落库对账", v.RmsId, () => StartRewrite(v))) started.Add(v.Rewrite!.Work);
        // 写得快的当拍就有结果；慢的不等，以后每拍看一眼，免得一台车的行写不动，全场跟着停
        if (started.Any(t => !t.IsCompleted)) await Task.WhenAny(Task.WhenAll(started), Task.Delay(RewriteGraceMs)).ConfigureAwait(false);
        foreach (var v in _vehicles.Values.Where(x => x.Rewrite is { } w && (w.Work.IsCompleted || RewriteTimedOut(w, now))).ToList())
            await _guard.RunAsync("落库对账", v.RmsId, () => FinishRewriteAsync(v, now)).ConfigureAwait(false);
        foreach (var v in _vehicles.Values.Where(x => x.DispatchUnknown).ToList())
            await _guard.RunAsync("重发路线", v.RmsId, () => ServiceDispatchUnknownAsync(v, now)).ConfigureAwait(false);
    }

    private async Task ServiceDispatchUnknownAsync(VehicleRuntime v, int now) {
        if (!v.DispatchUnknown || now < v.DispatchRetryTick) return;
        if (v.Route is not { } r) { _flags.ClearDispatchUnknown(v, "路线已结束，无需重发，解除下发结果未知冻结"); return; }
        if (v.AwaitsIdle) return;   // 重启前的路线不再重发，等空闲证据收尾
        if (v.IsClosing) { _flags.ClearDispatchUnknown(v, $"路线 {r.RouteId} 已进收尾中，停止同号重发"); return; }
        bool cancel = v.CancelPending;
        if (now - v.DispatchUnknownSinceTick >= _cfg.DispatchRetryTimeoutTicks) {
            await _exec.EnterClosingAsync(v, RouteStateCause.DispatchTimeout, null,
                         cancel ? $"路线 {r.RouteId} 已请求取消、下发结果 {_cfg.DispatchRetryTimeoutTicks} 拍仍无结论"
                                : $"路线 {r.RouteId} 重发 {_cfg.DispatchRetryTimeoutTicks} 拍仍未成功").ConfigureAwait(false);
            return;
        }
        if (!v.RouteRunning) {   // 已请求取消：不重发，只等停稳证据或超时
            v.RetryDispatchAt(now + _cfg.DispatchRetryIntervalTicks);
            return;
        }
        try {
            await _io.WaitDeviceAsync(ct => _cmd.DispatchRouteAsync(v.RmsId, r, ct), "下发路线").ConfigureAwait(false);
            // 重发期间重入的进度事件可能已结束或替换了路线；仍是同一路线且仍冻结才解冻
            if (v.DispatchUnknown && v.Route?.RouteId == r.RouteId) {
                await _exec.SetCommandStatusAsync(v, r.RouteId, DispatchStatus.Sent, sync: true).ConfigureAwait(false);   // 同号重发返回，命令记为已发送
                _flags.ClearDispatchUnknown(v, $"路线 {r.RouteId} 同号重发成功，解除下发结果未知冻结");
            }
        } catch {
            v.RetryDispatchAt(now + _cfg.DispatchRetryIntervalTicks);
        }
    }

    /// <summary>
    /// 换上新路线。覆盖式重发时旧 Route 已许可未走完的格转为残余占用，之后的窗口作废（覆盖时序）。
    /// 已有残余时只允许在当前 Route 还停在第 0 步时替换（CanReplace），此时直接删当前 Route、保留原残余。
    /// </summary>
    public void ReplaceRoute(VehicleRuntime v, Route newRoute, int now) {
        // 生成残余时立即按 c* 判一次——c* == g（许可末端只差原地步）即视为已走完，不生成残余
        // （新路线第 0 步 = 旧 g 的格 = 当前格，占用不变）
        bool keepOld = v.HasUnwalkedGrant;
        if (keepOld) _table.RemoveStepsAfter(v.Route!.RouteId, v.GrantedStep);
        else if (v.Route != null) _table.RemoveRoute(v.Route.RouteId);
        v.StartRoute(newRoute, keepOld, now);
        // 这里只改内存：残余、新路线、旧路线删除随路线提交的原子写组一起落库
    }

    private const int RewriteGraceMs = 200;   // 一拍里最多等对账重写多久

    /// <summary>
    /// 开始把一台车当前的内存状态整组重写到库（落库失败后的对账）。这里只取快照，写库不占着循环线程，结果由 FinishRewriteAsync 看。
    /// 内存仍有旧路线时先写回旧路线（覆盖），再删掉库里可能残留、内存里已不存在的新路线（PersistStaleRouteId）；
    /// 一次整行快照写（一个事务），状态列用内存当前状态写组；随后把待写的释放墓碑写成 Released
    /// </summary>
    private void StartRewrite(VehicleRuntime v) {
        // 写组核对不了时内存已回滚到旧命令（旧提交版本），而库里可能已是新版本命令；库按版本条件更新会把旧命令当晚到写丢弃，
        // 留下那条不存在的新路线的命令（重启误报）。对账写回时把旧命令的版本抬到当前提交版本，保证覆盖成功
        if (v.Command is { } pc && pc.CommitVersion < v.CommitVersion) v.Command = pc with { CommitVersion = v.CommitVersion };
        // 对账重写当前状态写组（不删软预约）；带上写失败暂存的被删路线号，写成即清
        var stateRecord = _life.CurrentStateRecord(v);
        var stale = v.PersistStaleRouteId is { } id && id != v.Route?.RouteId ? new[] { id } : null;
        var releases = v.PendingLeaseReleases.ToList();
        var save = _io.SaveVehicleTask(v, s => s with { StateRecord = stateRecord, State = stateRecord.State }, deleteRouteIds: stale);
        v.Rewrite = new PersistRewrite(WriteAsync(), stateRecord, v.PersistedStateRecord, releases, v.PersistFaults, _ticks.Now);

        // 只碰上面取好的值，不读不改内核状态
        async Task WriteAsync() {
            await save.ConfigureAwait(false);
            // 许可落库失败时内存已回退的租约——水位已写回之后才把它们写成"已释放"（不盲删：水位未知时多占的资源要留着）
            foreach (var rel in releases) await _store.SaveLeaseAsync(rel).ConfigureAwait(false);
        }
    }

    private bool RewriteTimedOut(PersistRewrite w, int now) => _cfg.StoreTimeoutMs > 0 && (now - w.StartTick) * _map.TickMs >= _cfg.StoreTimeoutMs;

    /// <summary>
    /// 对账重写有结果了，或等太久了。写成就解冻；失败、超时的隔几拍重来（迟到写成的旧快照，库按版本丢弃）；
    /// 写的期间这台车又落库失败过的，写进去的内容已经不全，马上再重写一次
    /// </summary>
    private async Task FinishRewriteAsync(VehicleRuntime v, int now) {
        var w = v.Rewrite!;
        v.Rewrite = null;
        try {
            if (!w.Work.IsCompleted) {
                _ = w.Work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                throw new TimeoutException($"整车对账重写超过 {_cfg.StoreTimeoutMs}ms 未完成");
            }
            await _io.WaitStoreAsync(w.Work, "整车对账重写").ConfigureAwait(false);   // 已经有结果，不会等；写权被接管在这里识别
        }
        catch { v.RetryPersistAt(now + _cfg.PersistRetryIntervalTicks); throw; }
        foreach (var rel in w.Releases) v.PendingLeaseReleases.Remove(rel);
        if (v.PersistFaults != w.Faults) { v.RetryPersistAt(now); return; }
        // 写的期间状态又变过、而且那次写成了的，以那次为准
        if (ReferenceEquals(v.PersistedStateRecord, w.Replaces)) { v.PersistedStateRecord = w.State; VehicleLifecycle.OnStateRecordReconciled(v); }
        _flags.ClearPersistFault(v, "落库对账成功");
    }
}

/// <summary>
/// 正在写的一次整车对账。State = 写进去的状态写组，Replaces = 开始写时最近写成的状态写组，Releases = 一起写的释放墓碑，
/// Faults = 开始写时这台车落库失败过几次（写完对不上 = 期间又失败过）
/// </summary>
internal sealed record PersistRewrite(Task Work, VehicleStateRecord State, VehicleStateRecord? Replaces, IReadOnlyList<Lease> Releases, long Faults, int StartTick);

/// <summary>
/// 一次提交的意图——路线用途，以及提交后该车续程 / 排队请求的完整新值（不是增量：保持原样就把当前值传进来）。
/// FinalStop = 最终临时停靠检查，提交前按最新状态再查一次；Label 只用于日志
/// </summary>
internal sealed record CommitIntent(RoutePurpose Purpose, ContinuationRecord? Continuation, PendingRecord? Pending, string Label,
                                   Func<Route, string?>? FinalStop = null);

/// <summary>
/// 一次规划的依据（同一次避让的多个候选共用一份，搜索起点始终是本车的已许可步）。
/// 除起点、起点拍与规划视图外，还记下本车代次、旧路线号、起点步、高度 / 载货，以及构造视图用的障碍与牺牲车豁免——
/// 提交时任一不符即丢弃重算，并用同样的障碍 / 豁免重建"当前完整投影"复查跨车冲突（同步持锁不能代替这一复查）
/// </summary>
// BuiltAtTick = 构造规划依据的拍；提交时拍已变即视为过期（起点拍与窗口按当时计算，不能跨拍复用）
internal sealed record PlanBasis(Pose Start, int StartTick, PlanningView View, long Generation, string? OldRouteId, int StartStep,
                                HeightState Height, LoadState Load,
                                IReadOnlyCollection<int>? Obstacles, IReadOnlySet<int>? ExcludeSoft, int BuiltAtTick,
                                int? GoalCell, long GoodsVersion, IReadOnlyCollection<int>? GoodsBlocked);
