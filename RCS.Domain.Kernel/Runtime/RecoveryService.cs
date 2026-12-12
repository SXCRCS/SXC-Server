using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 重启重建（方案 §8.5A、§8.9；v0.7A）：原则——"扩大或保持占用"的输入先同步落库再生效，"缩小占用"的输入可异步，
/// 库里的每一项要么准确、要么偏大，重建出来的占用 ⊇ 崩溃前的真实占用（宁可多占，不能少占）。
/// RecoverCore：取写权 → 加载车辆 / 路线 / 水位 / 残余 / 附加冻结格 / 资源账本 → 场地转 Recovering（不签许可）→ 车进定位中（故障 / 维护保持）
/// → 重启核对（临时退让续程、待发命令结果未知）；TryFinishRecovery：全部车有结论或超时后转 Running。
/// RecoveryStartTick = 本次重建开始的拍（ResetAll 清零）。
/// 只在循环线程上调用；只依赖活性（清等待图边）、车辆状态机、资源租约、内核 IO / 日志 / 拍号，不回调上层。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 14 步）自 SiteRuntime.Recovery 抽出，方法体原样搬移（_recoveryStartTick → RecoveryStartTick；
/// 写权实例标识改由调用方传入），逻辑不变；入口 Recover / RecoverAsync、fail-closed 保护 RecoverGuarded、拍号换算对外 API 仍在 SiteRuntime。
/// </summary>
internal sealed class RecoveryService
{
    private readonly KernelConfig _cfg;
    private readonly IClock _clock;
    private readonly IVehicleCommandPort _cmd;
    private readonly Dictionary<string, IVehicleAdapter> _models;
    private readonly IKernelStore _store;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ReservationTable _table;
    private readonly ResourceLedger _ledger;
    private readonly CycleRegistry _cycleRegistry;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;
    private readonly LeaseService _leases;
    private readonly VehicleLifecycle _life;
    private readonly LivenessMonitor _liveness;
    private readonly RequestTracker _requests;   // shk：【P0-A】重建时还原请求账本与认领 fence
    /// <summary>本次重建开始的拍（原 SiteRuntime._recoveryStartTick），ResetAll 清零</summary>
    public int RecoveryStartTick;

    public RecoveryService(RuntimeContext ctx, LeaseService leases, VehicleLifecycle life, LivenessMonitor liveness, RequestTracker requests)
    {
        _cfg = ctx.Cfg;
        _clock = ctx.Clock;
        _cmd = ctx.Cmd;
        _models = ctx.Models;
        _store = ctx.Store;
        _vehicles = ctx.Vehicles;
        _table = ctx.Table;
        _ledger = ctx.Ledger;
        _cycleRegistry = ctx.CycleRegistry;
        _state = ctx.State;
        _ticks = ctx.Ticks;
        _io = ctx.Io;
        _journal = ctx.Journal;
        _leases = leases;
        _life = life;
        _liveness = liveness;
        _requests = requests;
    }

    public async Task RecoverCoreAsync(string writerInstanceId) {
        await _io.AcquireWriterAsync(writerInstanceId).ConfigureAwait(false);   // shk：重建第一步取场地写权（令牌加一）：之后旧实例的迟到写一律被存储拒绝【v0.4 §10.4-1】
        var data = await _io.WaitStoreAsync(_store.LoadAsync(), "LoadAsync").ConfigureAwait(false);   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _liveness.LastEdges.Clear(); _cycleRegistry.Clear();   // yzc: 【章节9.2-Shk-死锁与活性】环登记簿随重建清空
        foreach (var lease in data.Leases) _ledger.Restore(lease);
        _requests.RestoreLedger(data);   // shk：【P0-A】先还原认领 fence 与请求账本：恢复是一条写消息，之后的提交天然排在它后面，fence 不会有空窗

        int now = _ticks.Now;
        foreach (var sv in data.Vehicles) {
            // yzc: 车型缺失时宁可不启动：跳过这台车等于丢掉它的占用（少占），所以直接抛异常交给宿主处理
            if (!_models.TryGetValue(sv.ModelId, out var model))
                throw new InvalidOperationException($"重启重建失败：车{sv.RmsId} 的车型 {sv.ModelId} 未注册，不能在缺少其占用的情况下启动");
            var v = new VehicleRuntime {
                RmsId = sv.RmsId, ModelId = sv.ModelId, Model = model, TimingMultiplier = sv.TimingMultiplier,
                LastConfirmed = sv.LastConfirmed, ConfirmedAtTick = now, HoldSinceTick = now, LastGrantTick = now,
                SnapshotVersion = sv.Version,   // yzc: 编排层 #16：位置组版本接着库里的往上编，重启后的写入不会被当成旧写丢弃   // shk：线 B 改为整行快照版本【迁移方案§2.3.8】
                // shk：线 B 补齐的整行快照字段随车还原：最近操作号、冻结前对外状态、最近写成的状态写组、规划代次、"Completed 已先到"（D-3）【迁移方案§2.3.8】
                LastOperationId = sv.LastOperationId, StateBeforeFreeze = sv.StateBeforeFreeze, PersistedStateRecord = sv.StateRecord,
                Generation = sv.Generation, CompletedReported = sv.CompletionSeen,
            };
            await RestoreWatermarksAsync(v, sv, now).ConfigureAwait(false);
            ExecutionTracker.RestoreOrderBasis(v, sv);   // yzc: 【章节6.3-Shk-位置事件】E-9：排序基准随位置组恢复（重投的旧事件在 F1 丢弃）
            // shk：请求墓碑随车还原：同号再提交在重启后仍按"已完成幂等 / 已结束拒绝"处理（缺口 G-4）【v0.4 §4.3】
            v.LastEndedRequestId = sv.LastEndedRequestId;
            v.LastEndedOutcome = sv.LastEndedOutcome;
            v.LastCompletedRequestId = sv.LastCompletedRequestId;
            if (v.AwaitsStopEvidence) { v.ClosingSinceTick = now; v.ClosingEvidenceRequested = false; }   // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中重建，收尾计时从重建时刻起算（E-11：取消中同口径）
            foreach (var c in sv.ExtraCells) v.ExtraCells.Add(c);
            foreach (var c in sv.TailCells) v.TailCells.Add(c);   // yzc: UpdateKUn D-1：车尾格随车重建
            v.Continuation = sv.Continuation;   // yzc: 避让模块（B-32）：临时退让续程随车重建，退让走完后照常续原终点
            v.Height = sv.Height; v.Load = sv.Load;   // yzc: 载货补全：高度 / 载货随车重建，重启后载货车仍按载货规则规划
            v.Pending = sv.Pending;             // yzc: 编排层 #7：普通排队请求随车重建，原定序键（含首次提交 UTC）不变
            // yzc: 避让规格 §16.2 / §16.4 / §16.5：请求进展、待发命令、提交版本随车重建（期限按 UTC 存，重启不延长）
            v.ReqProgress = sv.RequestProgress;
            // yzc: 【章节12-Shk-策略模块】E-13：旧数据里只剩进展记账、已不在任何执行槽的请求（E-13 之前路线失败后留下的死请求）
            // yzc: → 重建时按失败结束（不当成实现缺陷 Dropped），本次 Recover 收尾的清扫统一出口
            if (v.ReqProgress?.RequestId is string orphanReq && !RequestTracker.SlotRequestIds(v).Contains(orphanReq))
                RequestTracker.DeclareEnd(v, orphanReq, RequestOutcome.Failed, null, "重建：请求只剩进展记账、已无执行槽（重启前承载它的路线已结束未完成）");
            v.Command = sv.Command;
            // yzc: 【章节10-Shk-指令与任务状态机】E-11：属于已结束路线（位置组记了终态）的未决命令已无意义——结束写组没写完时它还留在库里，不能当"不属于当前路线的未决命令"置待人工
            if (v.Route == null && v.RouteState is { } ls && RouteStateRules.IsTerminal(ls.Status) && v.Command is { } oc && oc.RouteId == ls.RouteId && oc.Status is DispatchStatus.Prepared or DispatchStatus.Unknown) v.Command = null;
            v.CommitVersion = sv.CommitVersion;
            // yzc: 【章节8.2-Shk-两层占用】资源持有不再挂到车上：账本按持有车索引就是唯一来源（见 ReconcileAllLeases）

            // yzc: 【章节8.3-Shk-车辆状态机】§8.3.2 重建初始化：故障 / 维护是人工处置态，重启不改变；其余（空闲、作业中、离线、定位中）一律定位中、在线（§8.11 ②），
            // yzc: 恢复超时仍无确认再置不在线。空闲 / 作业中不从库里的状态值还原，由路线记录派生
            // yzc: 【章节8.3-Shk-车辆状态机】优先按状态写组还原（旧数据没有写组时按对外状态兜底）：人工处置态连同原因与进入时刻原样保留，
            // yzc: 故障时长跨重启连续计（§8.13 处置界面）；其余一律定位中、在线
            // yzc: 【章节8.3-Shk-车辆状态机】E-10 R7：判定规则抽成纯函数 VehicleStateRules.Rebuild——写组自身不一致（生命周期与对外投影一个说人工态一个不说、
            // yzc: 违反不变量、进入时刻在未来）一律按更保守的一方重建并报 Critical，不让故障车被重建成定位中后自洽洗白
            var dec = VehicleStateRules.Rebuild(sv.StateRecord, sv.State, _clock.UtcNow);
            v.AwaitIdleAfterRestart = _cfg.AutoRecoverOnReconnect && (v.Route != null || v.Residual != null);
            _vehicles[v.RmsId] = v;
            await _life.InitLifeAsync(v, dec.Life, online: true, VehicleStateCause.Rebuilt, "重启重建", keepCause: dec.KeepCause, sinceUtc: dec.SinceUtc, keepDetail: dec.Detail).ConfigureAwait(false);
            v.RestoredOfflineSinceUtc = dec.OfflineSinceUtc;   // yzc: E-10 R3：库里为不在线的车，恢复超时置离线时沿用原离线起点（离线超时跨重启连续）
            foreach (var issue in dec.Issues)
                _journal.Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 重启核对：{issue}");
            await CheckRecoveredLinksAsync(v, now).ConfigureAwait(false);
        }

        // yzc: 编排层 #17：路线号由存储的持久序列分配（NewRouteId），不再从库里存活记录取最大序号接着编——
        // yzc: 那只能避开仍留存的路线，记录删净后会从 R1 重编、复用历史号，迟到的旧事件会被当成新路线的输入（少占）

        // yzc: 【章节8.1-Shk-资源类型】§8.11 ①：占用重建完成后立即按释放规则扫一遍——清掉"写了资源、没写许可步"的多余持有、
        // yzc: 异步释放丢失留下的持有；持有车不在库里的无主租约释放并告警
        await _leases.ReconcileAllLeasesAsync().ConfigureAwait(false);

        _state.RunState = SiteRunState.Recovering;
        RecoveryStartTick = now;
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, null,
            $"重启重建：载入 {_vehicles.Count} 台车（带 Route {_vehicles.Values.Count(x => x.Route != null)} 台，" +
            $"带残余 {_vehicles.Values.Count(x => x.Residual != null)} 台，收尾中 {_vehicles.Values.Count(x => x.IsClosing)} 台，带附加冻结格 {_vehicles.Values.Count(x => x.ExtraCells.Count > 0)} 台）、" +
            $"{_ledger.All.Count} 条资源账本；场地恢复中，暂停签发许可，等待各车首条位置确认");
    }

    /// <summary>
    /// yzc: 还原步序水位：只采用 RouteId 与当前 Route 匹配的记录；不匹配或缺失按第 0 步（新 Route 下发时 G=0 已同步落库，
    /// yzc: 缺失只可能发生在"落库 Route 之后、落库 G=0 之前"崩溃，此时第 0 步正是车所在格）。C 夹在 [0, G] 内。
    /// yzc: 最后确认格取占用内最早的一格（残余段优先），保证"最后确认格 ∈ 自身占用"。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：路线状态按纯函数 RouteStateRules.Rebuild 还原（含收尾意图、取消属性；ClosingRouteId 冗余字段取更保守一方）。
    /// yzc: 位置组已记本路线终态、库里路线记录却还在 = 结束写组崩在"写位置组"与"删路线"之间：位置组是权威（先写的、含停稳位姿），
    /// yzc: **补完删除**（删路线记录、清它的待发命令），路线不复活——原实现按"已确认步不匹配 → 第 0 步"把它还原成已下发，占用扩大且恢复后续跑（已完成 / 已取消的作业被重做）
    /// </summary>
    public async Task RestoreWatermarksAsync(VehicleRuntime v, VehicleSnapshot sv, int now) {
        // shk：D-2：拍窗不落库（v0.4 §3.3），从数据库加载的路线没有窗口——补 [当前拍, 永久) 窗口（规划视图按永久占用投影，宁可多占）；
        // shk：内存库原样保留旧窗口（窗口数与步数相符），不走这里，回归行为不变【迁移方案§2.3.8 D-2】
        sv = sv with { Route = WithStandInWindows(sv.Route, now), Residual = sv.Residual is { } rs0 ? rs0 with { Route = WithStandInWindows(rs0.Route, now)! } : null };
        var dec = RouteStateRules.Rebuild(sv.RouteState, sv.ClosingRouteId, sv.Route?.RouteId, _clock.UtcNow);
        foreach (var issue in dec.Issues)
            _journal.Raise(AlarmLevel.Warning, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 重启核对：{issue}");
        if (dec.EndedButRouteKept && sv.Route is { } ended) {
            _journal.Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId,
                  $"车{v.RmsId} 重启核对：路线 {ended.RouteId} 已在位置组记终态 {dec.State!.Status}，路线记录却还在（结束写组未写完），按位置组补完删除，路线不复活");
            try {
                // shk：线 B：补完删除改为一次整行快照写（Kind=RecoveryFix）：用库里读出的快照改写（此时内存车还没建完，不能用内存组装）——
                // shk：去掉当前路线引用与它的水位、清掉属于它的未决命令、删除路线行；版本接着库里的往上编【迁移方案§2.3.8】
                bool clearCmd = sv.Command is { } cmd && cmd.RouteId == ended.RouteId && cmd.Status is DispatchStatus.Prepared or DispatchStatus.Unknown;
                var fix = sv with { Version = ++v.SnapshotVersion, Route = null, Granted = null, Confirmed = null, ClosingRouteId = null,
                                    Command = clearCmd ? null : sv.Command };
                await _io.WaitStoreAsync(_store.SaveVehicleAsync(new VehicleWrite(fix, VehicleWriteKind.RecoveryFix, DeleteRouteIds: new[] { ended.RouteId })), "补完删除").ConfigureAwait(false);   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            } catch (Exception ex) {
                // yzc: 删不掉也不复活：内存按位置组（无路线）重建；残留记录交落库待对账删除
                v.PersistFaulted = true; v.PersistFaultSinceTick = now; v.PersistRetryTick = now; v.PersistStaleRouteId = ended.RouteId;
                _journal.Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 补完删除路线 {ended.RouteId} 失败（{ex.Message}），转落库待对账");
            }
            v.ApplyRouteState(dec.State, now);
        } else if (sv.Route is { } route) {
            int g = sv.Granted is { } gm && gm.RouteId == route.RouteId ? gm.Step : 0;
            int c = sv.Confirmed is { } cm && cm.RouteId == route.RouteId ? cm.Step : 0;
            g = Math.Clamp(g, 0, route.LastStep);
            c = Math.Clamp(c, 0, g);
            v.Route = route; v.ConfirmedStep = c; v.GrantedStep = g;
            // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中还原为收尾中，已作废的路线不复活；【章节10-Shk-指令与任务状态机】E-11：取消属性同样还原（不续跑）
            v.ApplyRouteState(dec.State, now);
            v.LastConfirmed = route.Poses[c];
        } else {
            v.ApplyRouteState(dec.State, now);   // yzc: 【章节10-Shk-指令与任务状态机】无路线：保留最近一条终态记录（快照 / 重报终态对照）
        }
        if (sv.Residual is { } rr) {
            int rg = Math.Clamp(rr.GrantedStep, 0, rr.Route.LastStep);
            int rc = Math.Clamp(rr.ConfirmedStep, 0, rg);
            v.Residual = new ResidualRoute { Route = rr.Route, Confirmed = rc, Granted = rg };
            v.LastConfirmed = rr.Route.Poses[rc];
        }
    }

    /// <summary>
    /// shk：D-2：路线没有拍窗（从数据库加载：窗口数与步数不符）时补每步 [当前拍, 永久) 窗口——规划视图 / 许可按永久占用投影（宁可多占），
    /// shk：恢复结束后照常从已许可步重规划。窗口数与步数相符（内存库保留的旧窗口）原样返回【迁移方案§2.3.8 D-2 / v0.5 §3.3】
    /// </summary>
    public static Route? WithStandInWindows(Route? r, int now) {
        if (r == null || r.Reservations.Count == r.Poses.Count) return r;
        return r with { Reservations = r.Poses.Select(p => new CellWindow(p.Layer, p.CellIdx, now, Tick.Forever)).ToList() };
    }

    /// <summary>
    /// yzc: 恢复期结束判定（每拍）：所有车都有结论（不在"定位中"）或超过 RecoveryTimeoutTicks。
    /// yzc: 超时仍未上报的车按离线冻结（占用不缩小，之后上线照常走定位）。转 Running 后，作业中且还有未许可步的车
    /// yzc: 排队从 GrantedStep 重规划（按统一优先序依次提交新软预约），同一拍内由 RetryPendingMoves 执行。
    /// </summary>
    public async Task TryFinishRecoveryAsync(int now) {
        bool allConcluded = _vehicles.Values.All(v => v.State != VehicleState.Locating);
        if (!allConcluded && now - RecoveryStartTick < _cfg.RecoveryTimeoutTicks) return;

        foreach (var v in _vehicles.Values.Where(v => v.State == VehicleState.Locating).ToList()) {
            // yzc: 【章节8.3-Shk-车辆状态机】只改在线性（对外 = 离线），生命周期仍为定位中；E-10 R3：重启前就失联的车沿用库里的离线起点（离线超时连续计）
            await _life.SetOnlineAsync(v, false, VehicleStateCause.RecoveryTimeout, "恢复期内无位置上报，按离线冻结", v.RestoredOfflineSinceUtc).ConfigureAwait(false);
            _journal.Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId,
                $"车{v.RmsId} 在恢复期 {_cfg.RecoveryTimeoutTicks} 拍内没有上报位置，按离线处理，占用冻结不释放");
        }
        foreach (var v in _vehicles.Values) v.RestoredOfflineSinceUtc = null;   // yzc: E-10 R3：只在恢复期结束这一刻用一次
        _state.RunState = SiteRunState.Running;
        foreach (var v in _vehicles.Values) await _life.QueueReplanIfNoReservationsAsync(v).ConfigureAwait(false);
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：重启前已请求取消的路线（取消属性随位置组落库）——不续跑，恢复结束时按原方式再发一次取消（幂等），
        // yzc: 要停稳证据；调用失败只告警，之后由"等停稳证据滞留"再要
        foreach (var v in _vehicles.Values.Where(x => x.CancelPending && x.PendingRegistration == null).ToList()) {
            await _io.TryDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, v.RouteState!.CancelMode!.Value, ct), "取消路线", AlarmKind.KernelRecovery, v.RmsId, ex => $"车{v.RmsId} 重启后补发取消失败：{ex.Message}").ConfigureAwait(false);   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
        }
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.KernelRecovery, null, $"重启恢复完成（用时 {now - RecoveryStartTick} 拍），场地恢复运行");
    }

    /// <summary>
    /// yzc: 避让规格 §16.4 / §16.5 重启核对：
    /// yzc: ① 临时退让路线必须有续程记录且续程的当前临时路线号就是它；对不上 → Critical，请求置待人工，占用保持（不推断原终点、不随意续跑）；
    /// yzc: ② 当前路线的待发命令还是 Prepared / Unknown（写组成了但发送没确认）→ 先进"下发结果未知"冻结，从本拍起按同一路线号重发对账，确认前不签新增许可；
    /// yzc: ③ 待发命令属于别的路线且结果未知 → Critical（那条路线可能已在执行），待人工
    /// </summary>
    public async Task CheckRecoveredLinksAsync(VehicleRuntime v, int now) {
        if (v.Route is { Purpose: RoutePurpose.TemporaryEvasion } tr && (v.Continuation == null || v.Continuation.TempRouteId != tr.RouteId)) {
            _journal.Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId,
                  $"车{v.RmsId} 重启核对：临时退让路线 {tr.RouteId} 与续程记录（{v.Continuation?.TempRouteId ?? "无"}）对不上，占用保持，请求置待人工");
            if (v.Continuation is { } c0) v.Continuation = c0 with { ManualRequired = true };
            if (v.ReqProgress is { } p0) v.ReqProgress = p0 with { Exhausted = true };
            await PersistLinkFlagsAsync(v).ConfigureAwait(false);
        }
        if (v.Command is { } cmd && cmd.Status is DispatchStatus.Prepared or DispatchStatus.Unknown) {
            if (v.Route?.RouteId == cmd.RouteId) {
                v.DispatchUnknown = true;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：独立冻结原因
                v.DispatchUnknownSinceTick = now;
                v.DispatchRetryTick = now;
                _journal.Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId,
                      $"车{v.RmsId} 重启核对：路线 {cmd.RouteId} 的下发{(cmd.Status == DispatchStatus.Prepared ? "尚未确认发出" : "结果未知")}，先按同一路线号重发对账，确认前不签新增许可");
            } else {
                _journal.Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId,
                      $"车{v.RmsId} 重启核对：待发命令 {cmd.CommandId}（路线 {cmd.RouteId}，{cmd.Status}）不属于当前路线 {v.Route?.RouteId ?? "无"}，那条路线可能已在执行，待人工");
                // yzc: 与“临时路线对不上”同口径：请求置待人工，停止自动续跑 / 重试，占用保持（原来只告警，恢复后仍会自动续跑）
                if (v.Continuation is { } c1) v.Continuation = c1 with { ManualRequired = true };
                if (v.Pending is { } p1) v.Pending = p1 with { ManualRequired = true };
                if (v.ReqProgress is { } p2) v.ReqProgress = p2 with { Exhausted = true };
                await PersistLinkFlagsAsync(v).ConfigureAwait(false);
            }
        }
    }

    /// <summary>yzc: 把续程 / 进展上的待人工标记写库（写失败只告警：内存已经是更保守的状态）</summary>
    public async Task PersistLinkFlagsAsync(VehicleRuntime v) {
        try {
            // shk：线 B：续程 / 进展 / 排队三次写合并为一次整行快照写（内存已是带待人工标记的新值）【迁移方案§2.3.8】
            await _io.WaitStoreAsync(_io.SaveVehicleTask(v, VehicleWriteKind.Continuation), "SaveContinuationAsync").ConfigureAwait(false);   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        } catch (Exception ex) {
            _journal.Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 待人工标记落库失败：{ex.Message}");
        }
    }
}
