// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Permit.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 段许可更新 段许可门控——唯一的硬门控（方案 §8.7A，T6）。核心不变量：任意两车的占用（已确认步 ~ 已许可步）互不相交。
// yzc: 段许可更新 §8.9 开发规格（20261201）重构：EvaluatePermit 只做组织（Gate → Range → 逐格 → 结果映射 → Commit），
// yzc: 判据拆到 CheckGate / ComputeRange / CheckStep / BottleneckBlocker / IsLegalStop / CommitGrant；新增待重评估（Defer）。
// yzc: 解耦纪律：GrantedStep 只在 CommitGrant 里写；HoldBlocker 只在 SetHold 里写；PermitAvailable 只在 Reevaluate 里发；判据方法只读。
public sealed partial class SiteRuntime {

    /// <summary>
    /// yzc: 段许可问询入口。【章节13-编排层】作为"段许可请求"消息进单写者收件箱，由循环线程判许可（"检查不相交 + 登记许可"在一条消息内完成）；
    /// yzc: 调用线程等本条消息处理完后发布许可推送，返回已完成的 Task——保持端口原有"调用返回即有结果"的契约（仿真车队据此单线程推进；
    /// yzc: 需要并发问询的适配层自己放线程池，见 SimulatedFleet.ConcurrentPermitAsks）。
    /// yzc: 实例已关闭或在内核回调中（循环线程上）同步重入时不判许可，回 Hold(NotReady)（不抛给适配层，它稍后重问）。
    /// yzc: 编排层 #5：ct 只表示调用方不再等结果；已批许可不因调用方超时 / 取消而撤销，重试按同一路线号与已许可水位幂等返回
    /// </summary>
    public Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default) {
        SegmentPermitResult NotReady() => new SegmentPermitResult.Hold(new PermitBlocker(null, Math.Max(0, fromStep), WaitReason.NotReady));
        if (_disposed || OnLoop || _recoveryFailed || _fence.IsFenced) return Task.FromResult(NotReady());   // shk：重建失败 fail-closed 时不判许可【迁移方案§5-C-9】
        var pending = Enqueue(KernelMessageKind.Permit, nameof(RequestPermitAsync), (rmsId, routeId, fromStep, toStep),
                              () => EvaluatePermit(rmsId, routeId, fromStep, toStep), onDisposed: NotReady);
        if (_cfg.HostedAsyncMode) return AwaitPermitAsync(pending, ct);   // shk：宿主异步模式走真异步，不占住调用线程【迁移方案§5-C-6】
        var (result, pushes) = pending.GetAwaiter().GetResult();
        Publish(pushes);
        return Task.FromResult(result);
    }

    /// <summary>
    /// shk：宿主异步模式下的许可问询：await 收件箱结果，不阻塞调用线程（适配层的线程池线程不会被占住等循环，避免线程池饥饿拖垮规划）；
    /// shk：ct 取消只表示调用方不再等——已批许可不撤销，调用方重问按同一路线号幂等拿回。推送已由有序外发通道发布，这里不再发布【迁移方案§5-C-6 / C-7】
    /// </summary>
    private static async Task<SegmentPermitResult> AwaitPermitAsync(Task<(SegmentPermitResult Result, List<PermitPush>? Pushes)> pending, CancellationToken ct) {
        var (result, _) = await pending.WaitAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// yzc: 段许可更新 签发许可（§8.9 开发规格 §3）：A 前置校验 → B 算区间（从 g+1 起、补到合法停点）→ D 逐格判据链（0/①/②/③/④/⑤，任一不过即停）
    /// yzc: → E 一步都发不出 → F 签发 + 落库（先库后生效）→ G 三态映射。ToStep 一律是绝对步序；fromStep 不信任（永远从 g+1 起）。
    /// </summary>
    private SegmentPermitResult EvaluatePermit(int rmsId, string routeId, int fromStep, int toStep) {
        _vehicles.TryGetValue(rmsId, out var vv);

        // ---------- A. 前置校验（fail-closed）----------
        if (CheckGate(vv, routeId, out var cause) is { } gate) {
            if (gate.Reason == WaitReason.RouteExpired) return new SegmentPermitResult.Hold(gate);
            // yzc: 段许可更新（评审第 3 条）：请求的区间已在许可内 → 幂等返回 Grant(g)，Defer 与非运行两种情况都一样，不进待重评估
            if (vv!.GrantedStep >= toStep) return new SegmentPermitResult.Grant(vv.GrantedStep);
            // yzc: 段许可更新 Defer：判不了 → 进待重评估（不记挂起、不进等待图），对外仍是 Hold(NotReady)，细分原因记在车上
            if (cause != DeferCause.None) { EnterPendingReeval(vv, cause); return new SegmentPermitResult.Hold(gate); }
            // yzc: 段许可更新 场地非运行 / 车非作业 / 收尾中：不签，Hold(NotReady)
            return new SegmentPermitResult.Hold(gate);
        }
        var v = vv!;
        var r = v.Route!;
        int g = v.GrantedStep;

        // ---------- B. 算评估区间（不跳步 + 补到合法停点）；false = 请求的区间已批过（幂等）----------
        if (!ComputeRange(v, r, toStep, out int from, out int to)) return new SegmentPermitResult.Grant(g);

        // ---------- D. 逐格判（短路链，挡住就停，不能跳过它批后面）----------
        var others = _vehicles.Values.Where(u => u.RmsId != v.RmsId).Select(u => new OtherOcc(u, u.OccupiedCells())).ToList();
        var pending = new List<ResourceClaim>();   // yzc: 【章节8.1-Shk-资源类型】本次签发需要的账本资源（巷道 + 设施），只试算，签发时一次 TryAcquire
        var myOcc = v.OccupiedCells();
        PermitBlocker? blocker = null;
        int lastStop = -1;                                   // yzc: 段许可更新 最近一个合法停点
        for (int s = from; s <= to; s++) {
            blocker = CheckStep(v, r, s, others, pending, myOcc);
            if (blocker != null) break;
            if (IsLegalStop(v, r, s)) lastStop = s;
        }

        // ---------- E. 一步都发不出去：挡点之前没有任何合法停点 ----------
        if (lastStop < 0) {
            if (blocker == null) return new SegmentPermitResult.Grant(g);   // yzc: 段许可更新 防御：区间末步必为合法停点，正常走不到这里
            if (blocker.Reason == WaitReason.Positional) {
                // yzc: 段许可更新 只被⑤挡 → Defer(Positional)：不是被谁挡，是"停不下来"，进待重评估，不走 SetHold
                EnterPendingReeval(v, DeferCause.Positional);
            } else {
                SetHold(v, blocker);                                        // yzc: 段许可更新 ①~④ 挡：记挂起（表 3.1）
            }
            // yzc: 20261202 适配层问的起点已在许可内（fromStep ≤ g）：它手里的许可比内核旧（如推送在路线切换前到达被丢弃），
            // yzc: 返回 Truncated(g) 把已许可的部分告诉它；回 Hold 会让它以为一步没批，车原地不动、被停滞检测转故障（s_hf 种子 2 V5）
            if (fromStep <= g) return new SegmentPermitResult.Truncated(g, blocker);
            return new SegmentPermitResult.Hold(blocker);
        }

        // ---------- F. 签发 + 落库（lastStop ≥ from = g+1，必然前进）----------
        int grantTo = lastStop;
        if (!CommitGrant(v, r, grantTo, pending)) {
            // yzc: 编排层 #6：落库失败——不返回任何新增许可（已在冻结对账中）；适配层手里的旧许可仍有效
            var nr = new PermitBlocker(null, g + 1, WaitReason.NotReady);
            return fromStep <= g ? new SegmentPermitResult.Truncated(g, nr) : new SegmentPermitResult.Hold(nr);
        }

        // ---------- G. 三态 ----------
        if (blocker == null) {
            // yzc: 段许可更新 一路通到区间末端，或只是段尾禁停格退回停点：普通许可，清挂起与待重评估
            SetHold(v, null);
            ClearPendingReeval(v);
            return new SegmentPermitResult.Grant(grantTo);
        }
        if (blocker.Reason == WaitReason.Positional) {
            // yzc: 段许可更新 仅⑤截短但前面有停点（设计叫 GrantTruncated）：不算挂起、不进等待图，进待重评估。
            // yzc: Blocker 按契约带齐 3 个属性：(null, 被截的那一步, Positional)，适配层照常按 ToStep 下发
            EnterPendingReeval(v, DeferCause.Positional);
            return new SegmentPermitResult.Truncated(grantTo, blocker);
        }
        SetHold(v, blocker);
        return new SegmentPermitResult.Truncated(grantTo, blocker);
    }

    /// <summary>
    /// yzc: 段许可更新 A. 前置校验（§8.9 开发规格 3.5 #3）。返回 null = 通过；否则返回阻塞信息：
    /// yzc:   RouteExpired = 车不存在 / 无路线 / 路线号对不上；
    /// yzc:   NotReady（cause = None）= 场地非运行 / 车非作业 / 路线已失败 / 取消中——不签，也不进待重评估；
    /// yzc:   NotReady（cause ≠ None）= 规划在途 / 下发未确认 / 预约表里没有该路线的窗口——判不了，进待重评估，cause 记细分原因。
    /// </summary>
    private PermitBlocker? CheckGate(VehicleRuntime? v, string routeId, out DeferCause cause) {
        cause = DeferCause.None;
        if (v == null || v.Route == null || v.Route.RouteId != routeId)
            return new PermitBlocker(null, Math.Max(0, (v?.GrantedStep ?? -1) + 1), WaitReason.RouteExpired);
        int next = v.GrantedStep + 1;
        if (_runState != SiteRunState.Running || v.State != VehicleState.Working || !RouteStateRules.AcceptsGrants(v.RouteStatus, v.RouteState?.CancelMode) || v.CancelRequested)   // yzc: 【章节10-Shk-指令与任务状态机】E-11：可签发 = 活跃且未请求取消（纯规则）
            return new PermitBlocker(null, next, WaitReason.NotReady);
        // yzc: 编排层 #3/#15：冻结新增许可（下发结果未知 / 落库待对账）；已在许可内的请求仍由 EvaluatePermit 幂等返回 Grant(g)，不撤销
        if (v.Freeze != null) return new PermitBlocker(null, next, WaitReason.NotReady);
        // yzc: 段许可更新 Defer 三条：① 新路线还没定；② 车还没确认收到这条路线；③ 没有软预约窗口，判据② 没法比原窗口（如重启后待重规划）
        if (v.PlanningInFlight) cause = DeferCause.PlanningInFlight;
        else if (v.DispatchUnconfirmed) cause = DeferCause.DispatchUnconfirmed;
        else if (!_table.HasRoute(routeId)) cause = DeferCause.NoReservation;
        if (cause != DeferCause.None) return new PermitBlocker(null, next, WaitReason.NotReady);
        return null;
    }

    /// <summary>
    /// yzc: 段许可更新 B. 算评估区间（§8.9 开发规格 §3-B）：from 永远 = g+1（不信任 fromStep，修复跳步许可 P0）；
    /// yzc: to = min(max(toStep, 从 from 起第一个合法停点), 末步)——至少给到一个能停车的地方，所以结果可能大于 toStep。
    /// yzc: 返回 false = 请求的区间已在许可内（幂等，调用方返回 Grant(g)）。区间只算一次，之后判据不再碰 toStep。
    /// </summary>
    private bool ComputeRange(VehicleRuntime v, Route r, int toStep, out int from, out int to) {
        from = v.GrantedStep + 1;
        to = Math.Min(toStep, r.LastStep);
        if (from > to) return false;
        int firstStop = from;
        while (firstStop < r.LastStep && !IsLegalStop(v, r, firstStop)) firstStop++;
        to = Math.Max(to, firstStop);
        return true;
    }

    /// <summary>
    /// yzc: 段许可更新 D. 第 s 步能否许可（§8.9 开发规格 §4）：0 计划等待点保护 → ① 物理 → ② 顺序让行 → ③ 巷道方向（只试算）
    /// yzc: → ④ 资源 / 区域限额 → ⑤ 禁停块晚许可。返回阻塞信息，能许可返回 null。只读：只允许往 pending 里记待申请的巷道锁。
    /// </summary>
    private PermitBlocker? CheckStep(VehicleRuntime v, Route r, int s, IReadOnlyList<OtherOcc> others, List<ResourceClaim> pending, IReadOnlySet<int> myOcc) {
        int cell = r.Poses[s].CellIdx;

        // yzc: 段许可更新 0. 计划等待点保护（§7.4、§8.7A v0.7 补充）先于五条判据：规划在第 s-1 步安排了等待，就让车在那里等
        if (PlannedWaitBlocker(v, r, s) is { } pw) return pw;

        // yzc: 段许可更新 ① 物理：人工隔离格；他车占用（含离线 / 故障 / 维护车的冻结占用、残余占用、越界格）
        if (_ledger.IsQuarantined(cell)) return new PermitBlocker(null, s, WaitReason.Quarantined);
        // yzc: 载货补全（评审修正）：路线按旧载货规划、执行中载货变了且没能重规划时，不把车放进载货禁入格；
        // yzc: 按无阻塞方的隔离格口径挂起（Liveness 挂起超时会把该格当障碍绕行，新规划按当前载货不会再经过它）
        if (LoadBlocksCell(v, cell)) return new PermitBlocker(null, s, WaitReason.Quarantined);
        foreach (var o in others)
            if (o.Occ.Contains(cell)) return new PermitBlocker(o.U.RmsId, s, WaitReason.Occupied);

        // yzc: ② 顺序让行：他车在该格的原计划窗口更早、还没走到该格 → 让行（数据源 = 预约表原窗口）。
        // yzc:    20261202 严格顺序：原窗口过期也照样让行。所有等待边都从计划时间晚的指向计划时间早的，等待图无环，晚点只造成等待；
        // yzc:    旧规则"窗口一过期就只看物理"会让后车插到晚点车前面，单行段（口区死胡同、子轨）里对向时即对顶死锁。
        // yzc:    后车不会被晚点车一直挡着：等超过 ResequenceWaitTicks 由 Liveness 让晚点车重新规划（ResequenceLateBlockers）。
        if (YieldBlocker(v, r, s) is { } yb) return yb;

        // yzc: 段许可更新 ③ 巷道：进入巷道的那一步申请方向；同向不互斥，对向拒绝，尽头巷道独占（§8.12）。只试算，签发时才 Acquire
        // yzc: 【章节8.1-Shk-资源类型】④ 设施：Footprint(s) 与提升机 / 充电位成员格相交（或 Route.Needs 声明）即需要；被他车持有 → ResourceBusy，
        // yzc: 已停用 → Quarantined。③④ 的产出统一是 ResourceClaim，兼容性判定在账本（ClaimResourcesForStep，见 SiteRuntime.Resources.cs）
        if (ClaimResourcesForStep(v, r, s, pending, myOcc) is { } rb) return rb;

        // yzc: 段许可更新 ④b 区域限额（方案 §8.15）：【章节8.1-Shk-资源类型】派生约束，按执行期占用现算；停驻车计不计入按区域 CountParked
        // yzc: （原"一律不计空闲车"的补丁改为区域配置：自动生成的路口 / 充电区 / 出入口区为流控口径不计）
        if (ZoneBlocker(v, s, cell, others, myOcc) is { } zb) return zb;

        // yzc: 段许可更新 ⑤ 禁停块签发权衡（简化版，链尾）：只截短、不挂起
        return BottleneckBlocker(v, r, s);
    }

    /// <summary>
    /// yzc: 段许可更新 判据⑤ 禁停块签发权衡（§8.9 开发规格 §4.5）。禁停块 = 两个合法停点之间连续的非合法停点步（如路口那一串格）。
    /// yzc: ① 近处必放：从已确认步到块入口的剩余步数（含残余未走完的步）≤ PreGrantCells → 通过；
    /// yzc: ② 远处：C_stop（本车在块前停一下多花的时间）≥ C_hold（提前锁住这个块让别的车多等的时间）→ 提前签发，本车不停；
    /// yzc: ③ 否则 Positional（截在块前的合法停点，进待重评估）。
    /// yzc: 停在块前时剩余 1 步，必然落入近处必放，所以⑤永远不会单独把车挡死。
    /// yzc: 段许可更新（评审第 5 条）：本硬件设备任务发出后不能延长，车在半路拿到路口许可也省不掉这次停车（只省停稳后再问的来回）；
    /// yzc: 段许可更新：真正决定"过路口停不停"的是下发任务那一刻（车停在任务边界来问许可时）的代价比较 C_stop ≥ C_hold；
    /// yzc: 段许可更新：近处必放（PreGrantCells）在这里只起两个作用：保证不挂死、让车停稳时下一段许可已在手。
    /// </summary>
    private PermitBlocker? BottleneckBlocker(VehicleRuntime v, Route r, int s) {
        if (IsLegalStop(v, r, s)) return null;
        int entry = s;
        while (entry - 1 > v.ConfirmedStep && !IsLegalStop(v, r, entry - 1)) entry--;   // yzc: 段许可更新 往回找块入口
        int residual = v.Residual != null ? v.Residual.Granted - v.Residual.Confirmed : 0;
        int dist = entry - v.ConfirmedStep + residual;
        if (dist <= _cfg.PreGrantCells) return null;                                       // yzc: 段许可更新 近处必放
        if (_cfg.BottleneckCostModel) {
            int exit = s;
            while (exit + 1 < r.LastStep && !IsLegalStop(v, r, exit + 1)) exit++;           // yzc: 段许可更新 往后找块出口
            if (StopCostTicks(v, r, entry) >= HoldCostTicks(v, r, entry, exit)) return null; // yzc: 段许可更新 提前签发不亏
        }
        return new PermitBlocker(null, s, WaitReason.Positional);
    }

    /// <summary>
    /// yzc: 段许可更新 C_stop（拍）：本车不提前签发、要在块前第 entry-1 步停一下，比直接开过去多花的时间。
    /// yzc: 段许可更新（评审第 4 条）：按规格 §4.5 原公式 = 减速 + 起步加速（GetDuration 的"停 / 不停"差值，不写常数）
    /// yzc: + StopPrecisionMs（停准对位）+ NonPipelineHandshakeMs（停稳后下发下一条设备任务到车起步的握手）。
    /// yzc: 不再计入许可问询来回：车开近路口时预放行 / 适配层提前问早已拿到许可，停下时不用再等一次来回，原来会把 C_stop 算大。
    /// yzc: 适配层能预收下一段（SegmentQueue）时 = 0（§4.5）。若块入口动作是 Turn90，本来就要在停点停稳，差值只剩精度与握手。
    /// </summary>
    private double StopCostTicks(VehicleRuntime v, Route r, int entry) {
        if (_cfg.AdapterSegmentQueue) return 0;
        int p = entry - 1;   // yzc: 段许可更新 块前停点（近处必放之外，p 一定在已确认步之后）
        var actIn = r.Actions[p] ?? new MoveAction(MoveKind.MoveStraight);
        var actOut = r.Actions[entry] ?? new MoveAction(MoveKind.MoveStraight);
        var inAxis = r.Poses[Math.Max(0, p - 1)].Axis;
        var atAxis = r.Poses[p].Axis;
        TimeSpan Dur(MoveAction a, TravelAxis axis, bool fromRest) =>
            v.Model.GetDuration(a, new MotionContext(axis, v.Height, v.Load, fromRest, v.TimingMultiplier));   // yzc: 编排层 #28：按本车实际高度 / 载货
        var withStop = Dur(actIn with { StopAtEnd = true }, inAxis, false) + Dur(actOut with { StopAtEnd = false }, atAxis, true);
        var passing  = Dur(actIn with { StopAtEnd = false }, inAxis, false) + Dur(actOut with { StopAtEnd = false }, atAxis, false);
        double extraMs = Math.Max(0, (withStop - passing).TotalMilliseconds) + _cfg.StopPrecisionMs + _cfg.NonPipelineHandshakeMs;   // yzc: 段许可更新 评审第 4 条
        return extraMs / _map.TickMs;
    }

    /// <summary>
    /// yzc: 段许可更新 C_hold（拍）：现在就把禁停块 [entry, exit] 批给本车，会让别的车多等多久。
    /// yzc: 预约表只用来查"哪些车的路线会经过这个块、是第几步"；到达时间不用原窗口（原窗口不随晚点更新，会偏离），
    /// yzc: 而是按它当前已确认步重新推算：现在 + 计划里从已确认步走到该步的耗时——每拍按实际位置对齐，不会越偏越远。
    /// yzc: 本车走出块的时刻同样按当前位置推算。每台竞争车取最早到达的那一步，多等 = max(0, 本车出块拍 − 它到达拍)，求和；
    /// yzc: 再加未派任务车的需求估计 heat × T² / 2（DemandHeatPerSec，demo 默认 0）。
    /// </summary>
    private double HoldCostTicks(VehicleRuntime v, Route r, int entry, int exit) {
        int now = Now;
        int resTicks = v.Residual != null
            ? VehicleRuntime.PlannedArrival(v.Residual.Route, v.Residual.Granted) - VehicleRuntime.PlannedArrival(v.Residual.Route, v.Residual.Confirmed)
            : 0;
        int clear = now + resTicks + VehicleRuntime.PlannedArrival(r, exit + 1) - VehicleRuntime.PlannedArrival(r, v.ConfirmedStep);

        var arrive = new Dictionary<int, int>();   // yzc: 段许可更新 竞争车 → 最早到达块的预计拍
        for (int k = entry; k <= exit; k++) {
            foreach (var res in _table.At(_map.LayerOf(r.Poses[k].CellIdx), r.Poses[k].CellIdx)) {   // shk：多层：层号按全局格号求（单层图恒为本层）【迁移方案§2.3.10】
                if (res.RmsId == v.RmsId) continue;
                if (!_vehicles.TryGetValue(res.RmsId, out var u) || u.State != VehicleState.Working || u.Route == null || u.Route.RouteId != res.RouteId) continue;
                if (res.Step <= u.ConfirmedStep) continue;                                   // yzc: 段许可更新 它已经走过这一步
                int eta = now + VehicleRuntime.PlannedArrival(u.Route, res.Step) - VehicleRuntime.PlannedArrival(u.Route, u.ConfirmedStep);
                if (!arrive.TryGetValue(res.RmsId, out int old) || eta < old) arrive[res.RmsId] = eta;
            }
        }
        double hold = arrive.Values.Sum(a => (double)Math.Max(0, clear - a));
        if (_cfg.DemandHeatPerSec > 0) {
            double tSec = Math.Max(0, clear - now) * _map.TickMs / 1000.0;
            hold += _cfg.DemandHeatPerSec * tSec * tSec / 2 * 1000.0 / _map.TickMs;   // yzc: 段许可更新 车·秒 → 拍
        }
        return hold;
    }

    /// <summary>
    /// yzc: 段许可更新 合法停点（§8.9 开发规格 §4.6）：末步总是合法；否则本格不是禁停格，且 #28=否（TailCells = AlwaysOn）时
    /// yzc: Entry(s) 的每一格也都不是禁停格——车停在第 s 步时车尾可能还压在上一格，那格若是路口，路口等于没让出来。
    /// yzc: AlwaysOff（#28=是）/ CrossAxisMovingOnly（停在段尾车尾即清空）停稳时没有车尾，不看 Entry。
    /// </summary>
    private bool IsLegalStop(VehicleRuntime v, Route r, int s) {
        // yzc: 段许可更新 优先查路线自带的停点表（规划时算好、随路线下发给适配层），保证内核与适配层判断一致
        if (r.LegalStops is { } ls && s >= 0 && s < ls.Count) return ls[s];
        return IsLegalStopCore(v, r, s, null);
    }

    /// <summary>yzc: 段许可更新 合法停点的现场计算。startEntry = 路线开头"还没换过格"那几步的 Entry（null 时取车当前车尾格 ∪ 本格）</summary>
    private bool IsLegalStopCore(VehicleRuntime v, Route r, int s, IReadOnlyCollection<int>? startEntry) {
        if (s >= r.LastStep) return true;
        if (NoStopFor(v, r.Poses[s].CellIdx)) return false;
        if (_cfg.TailCells != TailCellMode.AlwaysOn) return true;
        foreach (int c in EntryCells(v, r, s, startEntry))
            if (NoStopFor(v, c)) return false;
        return true;
    }

    /// <summary>yzc: 载货补全：对本车而言该格是否禁停 = 禁停格，或本车载货且是载货禁停格（CellMeta.LoadedNoStop）</summary>
    private bool NoStopFor(VehicleRuntime v, int cell) =>
        _map.Cells[cell].NoStop || v.Load == LoadState.Loaded && _map.Cells[cell].LoadedNoStop;

    /// <summary>
    /// yzc: 段许可更新 Entry(s)：s 及其之前最近一个换格步的占格（同格步——原地换向 / 取放——沿用进入该格那一步的占格）；
    /// yzc: 前面没有换格步时 = startEntry（重规划时 = 旧路线进入起点那一步的占格），没有就用当前车尾格 ∪ 本格。
    /// </summary>
    private static IEnumerable<int> EntryCells(VehicleRuntime v, Route r, int s, IReadOnlyCollection<int>? startEntry = null) {
        for (int e = s; e >= 1; e--)
            if (r.Poses[e].CellIdx != r.Poses[e - 1].CellIdx) return v.FootprintOf(r, e);
        if (startEntry != null) return startEntry.Append(r.Poses[s].CellIdx).ToList();
        return v.TailCells.Append(r.Poses[s].CellIdx).ToList();
    }

    /// <summary>
    /// yzc: 段许可更新 规划成功后算整条路线的合法停点表（随路线下发）。新派车：起点 Entry = 车当前车尾格；
    /// yzc: 重规划（新路线第 0 步 = 旧路线已许可步）：起点 Entry = 旧路线进入该步的占格。在 ReplaceRoute 之前调用（v.Route 仍是旧路线）。
    /// </summary>
    private IReadOnlyList<bool> ComputeLegalStops(VehicleRuntime v, Route route) {
        IReadOnlyCollection<int>? startEntry = v.Route != null && v.GrantedStep >= 0
            ? EntryCells(v, v.Route, v.GrantedStep).ToList()
            : null;
        var flags = new bool[route.Poses.Count];
        for (int s = 0; s < flags.Length; s++) flags[s] = IsLegalStopCore(v, route, s, startEntry);
        return flags;
    }

    /// <summary>
    /// yzc: 段许可更新 F. 签发（§8.9 开发规格 §6）：先申请 step ≤ grantTo 的巷道锁并同步落库，再同步落库 GrantedStep，最后内存生效。
    /// yzc: 唯一写 GrantedStep 的地方（许可模块内）。无事务时保持"先资源后水位"的降级顺序：资源写了、水位没写只会偏多占。
    /// yzc: 编排层 #6：任一步抛异常 → ① 内存精确回退本次试占（释放本次 TryAcquire 登记的租约），已许可步不变；
    /// yzc: ② 库里结果未知（租约 / 水位可能已写成）→ 不盲删资源，进 PersistFault 冻结：对账时先把内存水位写回，再把本次租约写成"已释放"，
    /// yzc: 全部成功才解冻；③ 返回 false，调用方不返回任何新增许可
    /// </summary>
    private bool CommitGrant(VehicleRuntime v, Route r, int grantTo, List<ResourceClaim> pending) {
        // yzc: 【章节8.1-Shk-资源类型】资源只登记到实际签发的步为止；一次 TryAcquire：归一化 → 按 (类型, 编码) 排序 → 全成或全败
        var acq = _ledger.TryAcquire(v.RmsId, pending.Where(p => p.Step <= grantTo), r.RouteId, _clock.UtcNow, v.OccupiedCells());
        if (!acq.Ok) {
            // yzc: 【章节8.1-Shk-资源类型】试算已逐步通过、单写者内不会变：走到这里是实现缺陷。什么都没登记、什么都没写，不签发
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"车{v.RmsId} 签发到第 {grantTo} 步时资源申请失败（{acq.Block}），试算与申请不一致；本次不签发");
            return false;
        }
        try {
            // yzc: 【章节8.2-Shk-两层占用】签发写组：已许可步 + 本次新登记租约，一次原子写，先落库后生效（§8.2、§8.6）
            var grantOp = NewOp("Grant", v.RmsId, r.Job?.RequestId);
            // shk：线 B：签发写组携带整行快照（Granted = 本次签发后的已许可步，其余为内存现值，含尚未落库的最新确认 / 车尾：v0.4 §10.2-3）【迁移方案§2.3.8】
            var grantSnap = BuildSnapshot(v) with { Granted = new StepMark(r.RouteId, grantTo), LastOperationId = grantOp.OperationId };
            WaitStore(_store.CommitGrantAsync(new GrantCommitGroup(grantSnap, acq.Acquired, grantOp)), "CommitGrantAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            OnOpPersisted(v, grantOp);   // shk：签发写组写成：记下最近操作号【迁移方案§2.3.8】
        } catch (Exception ex) {
            // yzc: 【章节8.2-Shk-两层占用】结果未知：内存精确回退本次申请；库里可能已写了租约（无事务后端先租约后水位），记下待写"已释放"，对账时先写回水位再写它们
            foreach (var lease in acq.Acquired)
                if (_ledger.Release(lease.LeaseId) is { } rel) v.PendingLeaseReleases.Add(rel);
            EnterPersistFault(v, null, ex);
            return false;
        }
        v.GrantedStep = grantTo;
        v.LastGrantTick = Now;
        v.Generation++;   // yzc: 编排层 #4：已许可步变了，从旧 G 起的规划结果不得提交
        return true;
    }

    /// <summary>
    /// yzc: 判据②：第 s 步所在格上，是否有计划更早、还没走到该格的作业车需要让行（严格顺序关闭时另要求原窗口未过期）。
    /// yzc: 编排层 #9（W2）分两步：① 取键——同窗比先后直接读窗口自带的定序键副本，不回查车辆；
    /// yzc: ② 判越过——回查他车状态、当前路线号与有效确认水位（旧残余窗口按活跃 RouteId 排除，不跳过该车的新活跃窗口）。
    /// yzc: 窗口副本与他车路线上的作业上下文不同版 → 冻结本步新增许可并告警，不退化为车号序。
    /// yzc: 编排层 #31：他车收尾中 / 已请求取消（不会再按计划走）退出②，但它的水位 / 车尾 / 残余占用仍由①挡。
    /// yzc: 编排层 #25：本车是死锁环的牺牲车、仍在豁免期时，不对环内那几台车让行。
    /// yzc: 编排层 #24 脚下格：本车从已确认步起一直在这一格上（原地换向 / 取放，没离开过）时，②不按先后让行（让了也腾不出这格），
    /// yzc: 只拦"原窗口与本车在该格的窗口真有时段重叠"的他车——规划 / 提交都按投影守住了脚下格，正常不会出现；没有重叠的未来预约不构成阻塞。
    /// </summary>
    private PermitBlocker? YieldBlocker(VehicleRuntime v, Route r, int s) {
        int cell = r.Poses[s].CellIdx;
        // yzc: UpdateKUn D-9 / 20261202：只有"中途没离开过"才算脚下格；离开过再回来按原窗口先后正常判（防单行段对顶）
        bool onFoot = StaysOnCellUntil(v, r, s, cell);
        var mine = r.Reservations[s];
        var myKey = r.Job?.Key;
        foreach (var res in _table.At(_map.LayerOf(cell), cell)) {   // shk：多层：层号按全局格号求（单层图恒为本层）【迁移方案§2.3.10】
            if (res.RmsId == v.RmsId || !_vehicles.TryGetValue(res.RmsId, out var u)) continue;
            if (u.State != VehicleState.Working || u.Route == null || u.Route.RouteId != res.RouteId) continue;  // 冻结车不会来，只看物理占用；旧残余窗口不排序
            if (u.IsClosing || u.CancelRequested) continue;                                                       // yzc: 编排层 #31
            if (v.YieldExempt is { } ye && ye.RouteId == r.RouteId && ye.RmsIds.Contains(u.RmsId)) continue;      // yzc: 编排层 #25
            if (res.Step <= u.ConfirmedStep) continue;                                                            // yzc: 已越过（水位回查）
            if (onFoot) {
                if (Tick.Overlaps(res.FromTick, res.ToTick, mine.FromTick, mine.ToTick)) return new PermitBlocker(u.RmsId, s, WaitReason.YieldOrder);
                continue;
            }
            // yzc: W2 一致性：窗口副本必须与他车当前路线的作业上下文同版；不一致说明键被改了却没同步，保守冻结本步并告警
            if (u.Route.Job is not { } uj || uj.Version != res.KeyVersion || myKey == null) {
                Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                      $"判据②：车{u.RmsId} 路线 {res.RouteId} 的窗口定序键版本与作业上下文不一致（或本车路线缺键），冻结车{v.RmsId} 第 {s} 步新增许可");
                return new PermitBlocker(u.RmsId, s, WaitReason.YieldOrder);
            }
            bool earlier = res.FromTick < mine.FromTick || (res.FromTick == mine.FromTick && res.Key.CompareTo(myKey.Value) < 0);
            if (!earlier) continue;
            if (!_cfg.StrictPassageOrder && res.ToTick <= Now) continue;                // yzc: 旧规则（仅对照）：原窗口已过期只留物理判据
            return new PermitBlocker(u.RmsId, s, WaitReason.YieldOrder);
        }
        return null;
    }

    /// <summary>yzc: 车从已确认步到第 s-1 步一直在该格上（中途没离开过）。有旧路线残余段时位置以残余为准，沿用原来的占用判断</summary>
    private static bool StaysOnCellUntil(VehicleRuntime v, Route r, int s, int cell) {
        if (v.Residual != null) return v.OccupiedCells().Contains(cell);
        int c = Math.Max(0, v.ConfirmedStep);
        if (s - 1 < c) return false;
        for (int k = c; k < s; k++)
            if (r.Poses[k].CellIdx != cell) return false;
        return true;
    }

    /// <summary>yzc: 规划是否在第 p 步安排了等待：计划从第 p 步出发的拍晚于计划到达第 p 步的拍</summary>
    private static bool IsPlannedWait(Route r, int p) =>
        p >= 0 && p < r.LastStep && r.Reservations[p + 1].FromTick > VehicleRuntime.PlannedArrival(r, p);

    /// <summary>
    /// yzc: 计划等待点保护（方案 §7.4"在哪等由规划器决定"，v0.7 补充）。
    /// yzc: 规划在第 s-1 步安排了等待（通常是稀缺度低的格），而执行是"拿到许可就走"：不加保护的话，车会一路开到
    /// yzc: 冲突格正前方（多是路口、巷道口这类瓶颈）才被让行挡住，稀缺度权重就只影响了选路、没影响在哪等。
    /// yzc: 规则：还没到计划出发拍时，向前看到下一个计划等待点为止，任一格需要按判据②让行，就停在第 s-1 步；
    /// yzc: 冲突提前消失（对方已过；严格顺序关闭时还包括原窗口过期）就提前走；到了计划出发拍不再保护，回到逐格判据。
    /// </summary>
    private PermitBlocker? PlannedWaitBlocker(VehicleRuntime v, Route r, int s) {
        if (!IsPlannedWait(r, s - 1) || Now >= r.Reservations[s].FromTick) return null;
        // yzc: 编排层 #30：一直看到下一个计划等待点（或终点）为止，不再按 2×MaxSegmentCells 截断——截断会漏掉视野外的冲突，
        // yzc: 车提前离开低稀缺度等待点、开到瓶颈前才被挡
        for (int k = s; k <= r.LastStep; k++) {
            if (YieldBlocker(v, r, k) is { } yb) return new PermitBlocker(yb.BlockedByRmsId, s, WaitReason.YieldOrder);
            if (IsPlannedWait(r, k)) break;    // yzc: 后面的冲突由下一个计划等待点负责
        }
        return null;
    }

    /// <summary>
    /// yzc: 段许可更新 记录 / 清除挂起（唯一写 HoldBlocker 的地方）。b = null 表示清除；
    /// yzc: 记挂起时同时退出待重评估（两套记账互斥）；阻塞位置与阻塞车不变时保留起始拍，挂起超时据此计算。
    /// </summary>
    private void SetHold(VehicleRuntime v, PermitBlocker? b) {
        if (b == null) { v.HoldBlocker = null; return; }
        ClearPendingReeval(v);
        if (v.HoldBlocker == null || v.HoldBlocker.Step != b.Step || v.HoldBlocker.BlockedByRmsId != b.BlockedByRmsId)
            v.HoldSinceTick = Now;
        v.HoldBlocker = b;
    }

    /// <summary>
    /// yzc: 段许可更新 进待重评估（§8.9 开发规格 3.6）：清挂起（没有"谁挡我"，不能进等待图、不能设挂起计时），置标记；
    /// yzc: 已在清单里时保留进入时刻（超时从第一次进入算），只更新细分原因。
    /// </summary>
    private void EnterPendingReeval(VehicleRuntime v, DeferCause cause) {
        SetHold(v, null);
        if (!v.PendingReeval) {
            v.PendingReeval = true;
            v.PendingSinceTick = Now;
            v.PendingAlarmTick = Now;
        }
        v.PendingCause = cause;
    }

    /// <summary>yzc: 段许可更新 出待重评估：签发成功 / 路线结束 / 取消 / 离线 / 故障 / 维护 / 新路线下发时调用</summary>
    private static void ClearPendingReeval(VehicleRuntime v) { v.PendingReeval = false; v.PendingCause = DeferCause.None; }

    /// <summary>
    /// yzc: 统一优先序（方案 §9.2；编排层 #8~#12）：当前活跃作业的完整定序键（优先级降序, 作业创建 / 首次提交 UTC 升序, 车号升序），越小越优先。
    /// yzc: 用于牺牲车选择、预放行与晚点重排的评估顺序。没有活跃作业的车排在最后（只按车号）
    /// </summary>
    private static OrderKey KeyOf(VehicleRuntime v) => v.ActiveJob?.Key ?? new OrderKey(int.MinValue, DateTime.MaxValue, v.RmsId);

    /// <summary>yzc: 挂起超时阈值 = max(阻塞方剩余已许可步预计耗时 × HoldTimeoutFactor, #35 下限)；blocker == null（无阻塞车）= #30 固定超时（方案 §9.2，只看阻塞方）</summary>
    private int HoldTimeoutTicks(VehicleRuntime? blocker) {
        // yzc: 【章节9.2-Shk-死锁与活性】L7：阈值计算改调纯函数 LivenessRules.HoldTimeoutTicks；下限 = HoldTimeoutFloorTicks（#35），
        // yzc: 无阻塞车（隔离格等）= HoldFixedTimeoutTicks（#30，默认 30 拍）。剩余耗时 est 的估法不变
        // yzc: 【章节9.2】有阻塞车时阈值一律由阻塞方剩余耗时推导：阻塞方不在作业中（冻结 / 空闲停驻 / Route == null）没有剩余已许可步要走，
        // yzc: 【章节9.2】剩余耗时记为 0 → 阈值落到 #35 下限（不再落到 #30，否则阻塞方异常时的绕行被统一推迟到 30 拍）；只有 blocker == null（无阻塞车）才用 #30
        int? est = null;
        if (blocker != null) {
            est = 0;   // yzc: 【章节9.2】阻塞方存在但不在作业中：剩余耗时 0
            if (blocker.Route != null && blocker.State == VehicleState.Working) {
                var r = blocker.Route;
                int to = Math.Max(blocker.GrantedStep, Math.Min(blocker.ConfirmedStep + 1, r.LastStep));
                est = VehicleRuntime.PlannedArrival(r, to) - VehicleRuntime.PlannedArrival(r, blocker.ConfirmedStep);
            }
        }
        return LivenessRules.HoldTimeoutTicks(est, _cfg.HoldTimeoutFactor, _cfg.HoldTimeoutFloorTicks, _cfg.HoldFixedTimeoutTicks);
    }

    /// <summary>
    /// yzc: 段许可更新 预放行终点（§8.9 开发规格 §5.1，按用户 20261202 定稿）：
    /// yzc: 视野 = min(g + MaxSegmentCells, 末步)；视野内没有拐点 → 直行保留 g+8（与原来一致）；
    /// yzc: 视野内第一个拐点（Actions[t] = Turn90，拐点格 = Poses[t-1]）→ 只锁到拐出后第 PreGrantStops 个合法停点（默认 1），
    /// yzc: 拐点之后不再锁满 g+8，减少锁格面积；拐出后的格若是禁停格，顺延到下一个合法停点（段尾必须是合法停点）。
    /// yzc: 只决定 to，逐格判据仍在 EvaluatePermit 里。
    /// </summary>
    private int PreGrantTo(VehicleRuntime v, Route r) {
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
    /// yzc: 段许可更新 重评估：事件驱动放行 + 预放行（方案 §8.7A；§8.9 开发规格 §5）。候选 = 有挂起 / 在待重评估清单 / 剩余已许可格 ≤ PreGrantCells；
    /// yzc: 按统一优先序评估到 PreGrantTo，已许可步前进才通过 PermitAvailable 推给适配层（唯一发推送的地方；绝对步序，重复推送无副作用）。
    /// </summary>
    private void Reevaluate() {
        if (_runState != SiteRunState.Running) return;
        foreach (var v in _vehicles.Values.Where(v => v.State == VehicleState.Working && v.Route != null).OrderBy(KeyOf).ToList()) {
            var r = v.Route!;
            if (v.GrantedStep >= r.LastStep || !RouteStateRules.AcceptsGrants(v.RouteStatus, v.RouteState?.CancelMode) || v.CancelRequested) continue;   // yzc: 【章节10-Shk-指令与任务状态机】E-11
            // yzc: 剩余已许可格数要算上旧路线残余段（§8.7A）：车还在走残余段时，新路线不提前许可，避免多占格挡别人
            // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：剩余许可步数按 c* / rc*（原地步推不动 c，按 c 算会让预放行触发偏晚）
            int remaining = v.GrantedStep - v.EffectiveConfirmedStep() + (v.Residual != null ? v.Residual.Granted - v.EffectiveResidualStep() : 0);
            bool want = v.HoldBlocker != null || v.PendingReeval || remaining <= _cfg.PreGrantCells;
            if (!want) continue;
            int before = v.GrantedStep;
            EvaluatePermit(v.RmsId, r.RouteId, before + 1, PreGrantTo(v, r));
            // yzc: 段许可更新 §5.2 关闭推送时照常预放行（按统一优先序先批好、落库），只是不推；适配层下次问询走幂等分支直接拿到 Grant(g)。
            // yzc: 这样问询多半不用逐格判和落库，锁内很短，并发问询才有意义；也避免并发时谁先进锁谁先批打乱优先序
            // yzc: 编排层 #18：推送先记下，等本次操作（含收件箱）全部处理完、释放门锁后再发布，订阅者不会在写者半途被回调
            if (v.GrantedStep > before && _cfg.PushPermitAvailable) _pushes.Add(new PermitPush(v.RmsId, r.RouteId, v.GrantedStep));
        }
    }
}

// yzc: 段许可更新 §8.9 开发规格辅助结构：他车及其执行期占用快照。【章节8.1-Shk-资源类型】原 PendingLane 由通用的 ResourceClaim 取代（ResourceLedger.cs）
internal readonly record struct OtherOcc(VehicleRuntime U, HashSet<int> Occ);
