using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 路线状态机：八态（已规划 / 已下发 / 执行中 / 收尾中 / 完成 / 失败 / 拒绝 / 已取消）
/// + 收尾意图 + 取消属性。本类是路线状态的**唯一写入口**（规则本身在纯函数类 RouteStateRules，这里只做"调规则 + 统一副作用"）：
/// NewRouteState / OnRouteCommitted —— 新路线初始化为已规划；ChangeRouteState —— 非终态迁移，过合法边表；
/// RequestRouteCancel —— 取消属性：写进库再对外发取消；FinishRoute —— 进终态（收回 + 审计 + 业务完成判定）；
/// AuditRouteSuperseded —— 覆盖式重发的旧路线 → 失败（只发审计）。表外迁移 = 拒绝 + Critical + RouteStateRejected 审计。
/// 只在循环线程上调用；只依赖请求记账、资源租约、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// </summary>
internal sealed class RouteLifecycle(RuntimeContext ctx, VehicleFlags flags, LeaseService leases)
{
    private readonly IClock _clock = ctx.Clock;
    private readonly IVehicleCommandPort _cmd = ctx.Cmd;
    private readonly ReservationTable _table = ctx.Table;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelIo _io = ctx.Io;
    private readonly StoreQueue _saves = ctx.Saves;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly VehicleFlags _flags = flags;
    private readonly LeaseService _leases = leases;

    /// <summary>新路线的初始状态记录（已规划）</summary>
    public RouteStateRecord NewRouteState(Route route) =>
        new(route.RouteId, RouteStatus.Planned, RouteStateCause.Committed, null, null, _clock.UtcNow, "路线提交");

    /// <summary>换上新路线：发它的"已规划"审计</summary>
    public void OnRouteCommitted(VehicleRuntime v, Route route, string label) =>
        AuditRoute(v, route, null, RouteStatus.Planned, RouteStateCause.Committed, null, false, null, $"{label}：提交版本 {route.CommitVersion}");

    /// <summary>覆盖式重发：旧路线 → 失败（原因 = 被覆盖）。旧路线已许可未走完的部分另成残余占用，库记录已随提交写组删除，只发审计</summary>
    public void AuditRouteSuperseded(VehicleRuntime v, Route oldRoute, RouteStateRecord? oldState, Route newRoute) =>
        AuditRoute(v, oldRoute, oldState?.Status, RouteStatus.Failed, RouteStateCause.Superseded, null, false, null,
                   $"被新路线 {newRoute.RouteId} 覆盖（提交版本 {newRoute.CommitVersion}）");

    /// <summary>
    /// 非终态迁移的唯一入口（→ 已下发 / 执行中 / 收尾中）：
    /// ① 过合法边表，不合法 → 拒绝并留痕，返回 false；② 自环（收尾中再进收尾中）只审计，意图与计时不变；
    /// ③ 改内存（进收尾中记收尾意图，取消属性保留）；④ 副作用：进收尾中 = 停止签发、删已许可步之后的软预约、"等停稳证据"计时起点、
    /// 停止同号重发（还没发的也不发了）、规划代次 / 场地版本 +1；
    /// ⑤ 审计 RouteStateChanged
    /// </summary>
    public bool ChangeRouteState(VehicleRuntime v, RouteStatus to, RouteStateCause cause, string detail, RouteStatus? intent = null, int? stopStep = null) {
        var r = v.Route!;
        var cur = v.RouteState!;
        if (!RouteStateRules.IsLegal(cur.Status, to, cause)) { RejectRoute(v, r, cur.Status, to, cause, detail); return false; }
        if (cur.Status == to) {   // 自环：只审计
            AuditRoute(v, r, cur.Status, to, cause, cur.Intent, cur.CancelMode != null, stopStep, detail);
            return true;
        }
        var next = new RouteStateRecord(r.RouteId, to, cause, to == RouteStatus.Closing ? intent ?? RouteStatus.Failed : null, cur.CancelMode, _clock.UtcNow, detail);
        v.ApplyRouteState(next, _ticks.Now);
        if (to == RouteStatus.Closing) {
            StopGranting(v, r);
            _flags.ClearDispatchUnknown(v, "路线已进收尾中，停止同号重发（重发 = 把已作废的命令再发给设备）");
            v.UnsentRouteId = null;
            v.Generation++; _state.ChangeVersion++;
        }
        _saves.Mark(v);
        AuditRoute(v, r, cur.Status, to, cause, next.Intent, next.CancelMode != null, stopStep, detail);
        return true;
    }

    /// <summary>
    /// 取消属性的唯一入口（人工取消 / 两段式人工登记待确认）：只对未结束的路线；已在取消中则幂等（仍可再发一次取消要证据）。
    /// 顺序：改内存 → 停止签发 / 删已许可步之后的软预约 / "等停稳证据"计时起点 → 审计 → 写库（取消请求跨重启保持，重启后不续跑）→ 写成了才对外发取消。
    /// 下发结果未知中的路线不再同号重发（ServiceDispatchUnknown 按 IsRunning 判），超时转收尾（意图 = 已取消）
    /// </summary>
    public async Task<bool> RequestRouteCancelAsync(VehicleRuntime v, CancelMode mode, RouteStateCause cause, string detail, bool notifyAdapter) {
        if (v.Route is not { } r || v.RouteState is not { } cur || RouteStateRules.IsTerminal(cur.Status)) return false;
        if (cur.CancelMode == null) {
            v.ApplyRouteState(cur with { CancelMode = mode, Detail = detail }, v.RouteStateSinceTick);
            StopGranting(v, r);
            v.Generation++; _state.ChangeVersion++;
            AuditRoute(v, r, cur.Status, cur.Status, cause, cur.Intent, true, null, detail);
        }
        _saves.Mark(v);
        if (!notifyAdapter) return true;
        v.UnsentCancelId = r.RouteId;
        if (_saves.Save(v)) await SendCancelAsync(v).ConfigureAwait(false);
        return true;
    }

    /// <summary>取消已经写进库：发给车。返回有没有发。调用抛错只告警：取消属性保留，等停稳证据滞留会再要</summary>
    public async Task<bool> SendCancelAsync(VehicleRuntime v) {
        if (!v.CancelUnsent || v.RouteUnsent || v.Saved?.RouteState is not { CancelMode: CancelMode mode } saved || saved.RouteId != v.UnsentCancelId) return false;
        v.UnsentCancelId = null;
        v.RestartStopTimer(_ticks.Now);   // 等停稳证据从真正发出去算起
        await _io.TryDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, mode, ct), "取消路线", AlarmKind.ReplanFailed, v.RmsId,
            ex => $"车{v.RmsId} 取消路线 {saved.RouteId} 的调用失败：{ex.Message}；取消请求已写进库，等停稳证据滞留时会再次要求").ConfigureAwait(false);
        return true;
    }

    /// <summary>停止签发（收尾中 / 取消中共用）：出待重评估清单、删已许可步之后的软预约（不会再去的格不挡别人规划）、"等停稳证据"计时从此刻起</summary>
    public void StopGranting(VehicleRuntime v, Route r) {
        VehicleFlags.ClearPendingReeval(v);
        _table.RemoveStepsAfter(r.RouteId, v.GrantedStep);
        v.RestartStopTimer(_ticks.Now);
    }

    /// <summary>旧路线的残余作废：删它的软预约</summary>
    public void DropResidual(VehicleRuntime v) {
        if (v.Residual == null) return;
        _table.RemoveRoute(v.Residual.Route.RouteId);
        v.DropResidual();
    }

    /// <summary>
    /// 进终态的唯一入口：车停在 stopPose，删软预约，路线结束。
    /// 调用方必须已经核实过结束证据（完成判据合取 / 停稳步三条校验 / 人工登记），这里不再钳位、不再推断。
    /// stopEvidence = false 只用于"路线从未执行就被拒绝"：车没动过，不能据此清车尾格。
    /// afterEnd：内存收尾做完、审计之前执行（如从停稳位姿重新排队），返回是否已自动重排（进审计 Requeued）。表外迁移 → 拒绝，路线不结束，返回 false
    /// </summary>
    public bool FinishRoute(VehicleRuntime v, Pose stopPose, RouteStatus to, RouteStateCause cause, string detail,
                             bool stopEvidence = true, int? stopStep = null, Func<bool>? afterEnd = null) {
        var r = v.Route!;
        var cur = v.RouteState!;
        if (!RouteStateRules.IsTerminal(to) || !RouteStateRules.IsLegal(cur.Status, to, cause)) { RejectRoute(v, r, cur.Status, to, cause, detail); return false; }
        bool cancelPending = cur.CancelMode != null;
        _table.RemoveRoute(r.RouteId);
        // 有停稳证据 → 清空车尾格（与最后确认位姿同一组写）
        if (stopEvidence) v.TailCells.Clear();
        if (to == RouteStatus.Completed) { v.IdleRecoverCount = 0; v.FailedJob = null; }   // 走完一段：自动恢复次数清零
        else if (to is RouteStatus.Failed or RouteStatus.Rejected) v.FailedJob = r.Job?.JobId;
        v.EndRoute(stopPose);
        // 终态记录留在车上（最近一条路线结果）；取消属性随路线结束（CancelPending 因无路线自然为假）
        v.ApplyRouteState(new RouteStateRecord(r.RouteId, to, cause, null, cur.CancelMode, _clock.UtcNow, detail), _ticks.Now);
        v.YieldExempt = null;          // 豁免只绑定那条路线
        v.SupersededRoutes.Clear();    // 路线链已结束：之后才到的旧路线停稳步一律按迟到处理，不能作废之后新下发的路线
        v.Generation++;
        _flags.SetHold(v, null);
        v.DelayTicks = 0;
        VehicleFlags.ClearPendingReeval(v); v.DispatchUnconfirmed = false;   // 路线结束，出待重评估清单
        _flags.ClearDispatchUnknown(v, null);   // 路线已结束，不用再重发
        if (RouteStateRules.CommandOpen(v.Command, r.RouteId)) v.Command = null;   // 随路线作废
        _saves.Mark(v);
        _state.ChangeVersion++;   // 路线结束，占用变化
        _leases.ReconcileLeases(v);   // 路线结束：巷道锁随"无活跃路线"释放；设施只要还压着成员格就继续持有（充电中占桩）
        // 业务移动（或授权移位）路线在原目标正常完成、且没有该请求未结束的排队 / 续程 → 业务段完成，记下请求号、结束进展记账；
        // 临时退让路线完成只是执行证据，不是业务完成（之后续程）
        if (to == RouteStatus.Completed && r.Purpose != RoutePurpose.TemporaryEvasion && r.Job?.RequestId is string rid
            && v.Continuation == null && v.Pending?.Job.RequestId != rid
            && (v.ReqProgress == null || v.ReqProgress.RequestId != rid || v.ReqProgress.GoalCell == stopPose.CellIdx))
            RequestTracker.FinishRequest(v, rid, r.RouteId);   // 声明完成（带路线号）
        // 按路线终态声明请求结局——只有请求因此离开全部执行槽（未重排、无续程）时才在操作收尾生效；
        // 完成已由 FinishRequest 先声明（优先）；路线完成却不在原目标 → 失败（不再留下只剩记账的死请求）
        RequestTracker.DeclareEnd(v, r.Job?.RequestId, to switch {
            RouteStatus.Completed or RouteStatus.Failed => RequestOutcome.Failed,
            RouteStatus.Rejected => RequestOutcome.Rejected,
            _ => RequestOutcome.Cancelled,
        }, r.RouteId, to == RouteStatus.Completed ? $"路线 {r.RouteId} 完成但不在请求原目标" : $"路线 {r.RouteId} {to}（{cause}）：{detail}");
        bool requeued = afterEnd != null && afterEnd();
        AuditRoute(v, r, cur.Status, to, cause, cur.Intent, cancelPending, stopStep,
                   cancelPending && to == RouteStatus.Completed ? $"{detail}（取消未生效：设备已走完，按设备事实记完成）" : detail, requeued);
        return true;
    }

    /// <summary>表外迁移被拒：Critical + 审计，状态与占用不变</summary>
    public void RejectRoute(VehicleRuntime v, Route r, RouteStatus from, RouteStatus to, RouteStateCause cause, string detail) {
        string reason = $"路线 {r.RouteId} {from} → {to}（原因 {cause}）不在合法边表内：{detail}";
        _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId, $"非法路线状态迁移已拒绝：车{v.RmsId} {reason}；状态与占用不变（实现缺陷，请排查触发点）");
        _journal.Audit((seq, tick, utc) => new RouteStateRejected(seq, tick, utc, v.RmsId, r.RouteId, from, to, cause, reason));
    }

    /// <summary>发一条路线状态审计（对外的指令进度事件）</summary>
    public void AuditRoute(VehicleRuntime v, Route r, RouteStatus? from, RouteStatus to, RouteStateCause cause, RouteStatus? intent,
                            bool cancelPending, int? stopStep, string detail, bool requeued = false) =>
        _journal.Audit((seq, tick, utc) => new RouteStateChanged(seq, tick, utc, v.RmsId, r.RouteId, r.Job?.RequestId, r.Purpose, r.CommitVersion,
                                                        from, to, cause, intent, cancelPending, requeued, stopStep, detail));
}
