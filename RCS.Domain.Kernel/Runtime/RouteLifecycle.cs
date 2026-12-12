using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 路线状态机（方案 v0.7E §10，E-11；【章节10-Shk-指令与任务状态机】）：八态（已规划 / 已下发 / 执行中 / 收尾中 / 完成 / 失败 / 拒绝 / 已取消）
/// + 收尾意图 + 取消属性。本类是路线状态的**唯一写入口**（规则本身在纯函数类 RouteStateRules，这里只做"调规则 + 统一副作用"）：
/// NewRouteState / OnRouteCommitted —— 新路线初始化为已规划；ChangeRouteState —— 非终态迁移，过合法边表；
/// RequestRouteCancel —— 取消属性：先同步落库，再对外发取消；FinishRoute —— 进终态（§8.4 收回 + 结束写组 + 审计 + 业务完成判定）；
/// AuditRouteSuperseded —— 覆盖式重发的旧路线 → 失败（只发审计）。表外迁移 = 拒绝 + Critical + RouteStateRejected 审计。
/// 只在循环线程上调用；只依赖请求记账、资源租约、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 8 步）自 SiteRuntime.RouteState 抽出，方法体原样搬移，逻辑不变；验收入口 ChangeRouteStateForAcceptance 仍在 SiteRuntime。
/// </summary>
internal sealed class RouteLifecycle
{
    private readonly KernelConfig _cfg;
    private readonly IClock _clock;
    private readonly IVehicleCommandPort _cmd;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ReservationTable _table;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;
    private readonly VehicleFlags _flags;
    private readonly LeaseService _leases;
    private readonly RequestTracker _requests;

    public RouteLifecycle(RuntimeContext ctx, VehicleFlags flags, LeaseService leases, RequestTracker requests)
    {
        _cfg = ctx.Cfg;
        _clock = ctx.Clock;
        _cmd = ctx.Cmd;
        _vehicles = ctx.Vehicles;
        _table = ctx.Table;
        _state = ctx.State;
        _ticks = ctx.Ticks;
        _io = ctx.Io;
        _journal = ctx.Journal;
        _flags = flags;
        _leases = leases;
        _requests = requests;
    }

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】新路线的初始状态记录（已规划）：写进内存草稿，随路线提交写组的位置组原子落库</summary>
    public RouteStateRecord NewRouteState(Route route) =>
        new(route.RouteId, RouteStatus.Planned, RouteStateCause.Committed, null, null, _clock.UtcNow, "路线提交写组");

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】路线提交写组成功：发新路线"已规划"审计（写组失败回滚时不发——那条路线从没存在过）</summary>
    public void OnRouteCommitted(VehicleRuntime v, Route route, string label) =>
        AuditRoute(v, route, null, RouteStatus.Planned, RouteStateCause.Committed, null, false, null, $"{label}：提交版本 {route.CommitVersion}");

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】覆盖式重发：旧路线 → 失败（原因 = 被覆盖）。旧路线已许可未走完的部分另成残余占用，库记录已随提交写组删除，只发审计</summary>
    public void AuditRouteSuperseded(VehicleRuntime v, Route oldRoute, RouteStateRecord? oldState, Route newRoute) =>
        AuditRoute(v, oldRoute, oldState?.Status, RouteStatus.Failed, RouteStateCause.Superseded, null, false, null,
                   $"被新路线 {newRoute.RouteId} 覆盖（提交版本 {newRoute.CommitVersion}）");

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】非终态迁移的唯一入口（→ 已下发 / 执行中 / 收尾中）：
    /// yzc: ① 过合法边表，不合法 → 拒绝并留痕，返回 false；② 自环（收尾中再进收尾中）只审计，意图与计时不变；
    /// yzc: ③ 改内存（进收尾中记收尾意图，取消属性保留）；④ 副作用：进收尾中 = 停止签发、删已许可步之后的软预约、"等停稳证据"计时起点、
    /// yzc:    停止同号重发、规划代次 / 场地版本 +1，然后**同步**写位置组（失败进 PersistFault 对账，不抛出）；已下发 / 执行中只是进度，位置组异步写；
    /// yzc: ⑤ 审计 RouteStateChanged
    /// </summary>
    public async Task<bool> ChangeRouteStateAsync(VehicleRuntime v, RouteStatus to, RouteStateCause cause, string detail, RouteStatus? intent = null, int? stopStep = null) {
        var r = v.Route!;
        var cur = v.RouteState!;
        if (!RouteStateRules.IsLegal(cur.Status, to, cause)) { RejectRoute(v, r, cur.Status, to, cause, detail); return false; }
        if (cur.Status == to) {   // yzc: 自环：只审计
            AuditRoute(v, r, cur.Status, to, cause, cur.Intent, cur.CancelMode != null, stopStep, detail);
            return true;
        }
        var next = new RouteStateRecord(r.RouteId, to, cause, to == RouteStatus.Closing ? intent ?? RouteStatus.Failed : null, cur.CancelMode, _clock.UtcNow, detail);
        v.ApplyRouteState(next, _ticks.Now);
        if (to == RouteStatus.Closing) {
            StopGranting(v, r);
            StopResend(v, "路线已进收尾中，停止同号重发（重发 = 把已作废的命令再发给设备）");
            v.Generation++; _state.ChangeVersion++;
            // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中属于位置组，状态改完后同步写（重启后据此还原收尾中，不让已作废的路线复活）；失败进 PersistFault 对账
            await _flags.TryPersistSyncAsync(v, () => _io.SaveProgressAsync(v, sync: true), "进入收尾中").ConfigureAwait(false);
        } else {
            await _io.SaveProgressAsync(v, sync: false).ConfigureAwait(false);   // yzc: 已下发 / 执行中只是进度：丢了重启按已下发对账，处置相同
        }
        AuditRoute(v, r, cur.Status, to, cause, next.Intent, next.CancelMode != null, stopStep, detail);
        return true;
    }

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】取消属性的唯一入口（人工取消 / 两段式人工登记待确认）：只对未结束的路线；已在取消中则幂等（仍可再发一次取消要证据）。
    /// yzc: 顺序：改内存 → 停止签发 / 删已许可步之后的软预约 / "等停稳证据"计时起点 → **同步写位置组**（取消请求跨重启保持，重启后不续跑）→ 审计 → 最后才对外发取消。
    /// yzc: 下发结果未知中的路线不再同号重发（ServiceFreezes 按 ShouldResend 判），超时转收尾（意图 = 已取消）。取消调用抛错只告警：取消属性保留，等停稳证据滞留会再要
    /// </summary>
    public async Task<bool> RequestRouteCancelAsync(VehicleRuntime v, CancelMode mode, RouteStateCause cause, string detail, bool notifyAdapter) {
        if (v.Route is not { } r || v.RouteState is not { } cur || RouteStateRules.IsTerminal(cur.Status)) return false;
        if (cur.CancelMode == null) {
            v.ApplyRouteState(cur with { CancelMode = mode, Detail = detail }, v.RouteStateSinceTick);
            StopGranting(v, r);
            v.Generation++; _state.ChangeVersion++;
            await _flags.TryPersistSyncAsync(v, () => _io.SaveProgressAsync(v, sync: true), "请求取消").ConfigureAwait(false);
            AuditRoute(v, r, cur.Status, cur.Status, cause, cur.Intent, true, null, detail);
        }
        if (notifyAdapter) {
            try { await _io.WaitDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, mode, ct), "取消路线").ConfigureAwait(false); }   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
            catch (Exception ex) {
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                      $"车{v.RmsId} 取消路线 {r.RouteId} 的调用失败：{ex.Message}；取消请求已落库保持，等停稳证据滞留时会再次要求");
            }
        }
        return true;
    }

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】停止签发（收尾中 / 取消中共用）：出待重评估清单、删已许可步之后的软预约（不会再去的格不挡别人规划）、"等停稳证据"计时从此刻起</summary>
    public void StopGranting(VehicleRuntime v, Route r) {
        VehicleFlags.ClearPendingReeval(v);
        _table.RemoveStepsAfter(r.RouteId, v.GrantedStep);
        v.ClosingSinceTick = _ticks.Now; v.ClosingEvidenceRequested = false;   // yzc: 【章节8.4-Shk-执行期占用】§9.4 收尾 / 取消滞留从这一拍起算
    }

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】进终态的唯一入口（原 EndRoute）：车停在 stopPose，删软预约，路线结束。
    /// yzc: 编排层 #14a/#14b：调用方必须已经核实过结束证据（完成判据合取 / 停稳步三条校验 / 人工登记），这里不再钳位、不再推断。
    /// yzc: stopEvidence = false 只用于"路线从未执行就被拒绝"：车没动过，不能据此清车尾格。
    /// yzc: 结束写组（同步，按顺序）：位置组（最后确认位姿 + 车尾 + 残余 + **终态记录**）→ 删路线 → 清待发命令；崩在两步之间时重建按终态记录补完删除（RouteStateRules.Rebuild）。
    /// yzc: afterEnd：内存收尾做完、审计之前执行（如从停稳位姿重新排队），返回是否已自动重排（进审计 Requeued）。表外迁移 → 拒绝，路线不结束，返回 false
    /// </summary>
    public async Task<bool> FinishRouteAsync(VehicleRuntime v, Pose stopPose, RouteStatus to, RouteStateCause cause, string detail,
                             bool stopEvidence = true, int? stopStep = null, Func<Task<bool>>? afterEnd = null) {
        var r = v.Route!;
        var cur = v.RouteState!;
        if (!RouteStateRules.IsTerminal(to) || !RouteStateRules.IsLegal(cur.Status, to, cause)) { RejectRoute(v, r, cur.Status, to, cause, detail); return false; }
        bool cancelPending = cur.CancelMode != null;
        v.LastConfirmed = stopPose;
        _table.RemoveRoute(r.RouteId);
        // yzc: UpdateKUn D-1 收回规则③：有停稳证据 → 清空车尾格（与最后确认位姿同一组写）
        if (stopEvidence) v.TailCells.Clear();
        if (to == RouteStatus.Completed) { v.IdleRecoverCount = 0; v.FailedJob = null; }   // 走完一段：自动恢复次数清零
        else if (to is RouteStatus.Failed or RouteStatus.Rejected) v.FailedJob = r.Job?.JobId;
        v.Route = null; v.ConfirmedStep = -1; v.GrantedStep = -1;
        // yzc: 【章节10-Shk-指令与任务状态机】终态记录留在车上（最近一条路线结果），随下面的位置组同步落库；取消属性随路线结束（CancelPending 因无路线自然为假）
        v.ApplyRouteState(new RouteStateRecord(r.RouteId, to, cause, null, cur.CancelMode, _clock.UtcNow, detail), _ticks.Now);
        v.CompletedReported = false;   // yzc: 编排层 #14c：待终点确认记账随路线结束
        v.YieldExempt = null;          // yzc: 编排层 #25：豁免只绑定那条路线
        v.SupersededRoutes.Clear();    // yzc: 【章节8.4-Shk-执行期占用】路线链已结束：之后才到的旧路线停稳步一律按迟到处理，不能作废之后新下发的路线
        v.Generation++;                // yzc: 编排层 #4
        _flags.SetHold(v, null);   // yzc: 段许可更新（评审第 8 条）：挂起记录只经 SetHold 写
        v.DelayTicks = 0;
        VehicleFlags.ClearPendingReeval(v); v.DispatchUnconfirmed = false;   // yzc: 段许可更新 §8.9 开发规格：路线结束，出待重评估清单
        StopResend(v, null);   // yzc: 编排层 #3：路线已结束，不用再重发（只清下发结果未知；落库待对账另算，E-11 两种冻结独立）
        // yzc: 路线结束：这条路线还处于 Prepared / Unknown 的待发命令已无意义，同步清掉；否则重启核对会把它当成
        // yzc: "不属于当前路线的未决命令"误报 RecoveryInconsistent 并置待人工
        bool clearCmd = false;
        if (v.Command is { } endCmd && endCmd.RouteId == r.RouteId && endCmd.Status is DispatchStatus.Prepared or DispatchStatus.Unknown) {
            clearCmd = true;
            v.Command = null;
        }
        // yzc: 【章节8.4-Shk-执行期占用】S4：内存收尾全部做完后才写库，失败不抛出、进 PersistFault 对账；顺序：位置组先写、删路线在后（崩在两步之间只会多占，
        // yzc: 且 E-11 重建按位置组里的终态记录补完删除，路线不复活），失败时旧路线号作为残留号交对账删除
        // shk：线 B：结束写组的三步（位置组 → 删路线 → 清待发命令）合并为一次整行快照写（Kind=RouteEnd，一个事务：v0.4 §10.1"有效结束 / 停稳收回"）——
        // shk：快照里已是无路线、终态记录、清掉的命令，并删除旧路线行（仍被残余引用时存储保留）；不再有"崩在两步之间"的半写状态【迁移方案§2.3.8】
        await _flags.TryPersistSyncAsync(v, () => _io.WaitStoreAsync(_io.SaveVehicleTask(v, VehicleWriteKind.RouteEnd, deleteRouteIds: new[] { r.RouteId }), "结束写组"),
                       "结束路线", staleRouteId: r.RouteId).ConfigureAwait(false);   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        _ = clearCmd;   // shk：清命令已体现在内存 v.Command = null，随整行快照一并写【迁移方案§2.3.8】
        _state.ChangeVersion++;   // yzc: 路线结束，占用变化
        // yzc: 【章节8.3-Shk-车辆状态机】不再写"空闲"：路线清空后可调度的车自然投影为空闲，冻结车保持原生命周期（§8.3.1 派生）
        _leases.ReconcileLeases(v);   // yzc: 【章节8.1-Shk-资源类型】路线结束：巷道锁随"无活跃路线"释放；设施只要还压着成员格就继续持有（充电中占桩）
        // yzc: 避让规格 §16.6：业务移动（或授权移位）路线在原目标正常完成、且没有该请求未结束的排队 / 续程 → 业务段完成，记下请求号、结束进展记账；
        // yzc: 临时退让路线完成只是执行证据，不是业务完成（之后续程）
        if (to == RouteStatus.Completed && r.Purpose != RoutePurpose.TemporaryEvasion && r.Job?.RequestId is string rid
            && v.Continuation == null && v.Pending?.Job.RequestId != rid
            && (v.ReqProgress == null || v.ReqProgress.RequestId != rid || v.ReqProgress.GoalCell == stopPose.CellIdx))
            await _requests.FinishRequestAsync(v, rid, r.RouteId).ConfigureAwait(false);   // yzc: 【章节12-Shk-策略模块】E-13：声明完成（带路线号）
        // yzc: 【章节12-Shk-策略模块】E-13：按路线终态声明请求结局——只有请求因此离开全部执行槽（未重排、无续程）时才在操作收尾生效；
        // yzc: 完成已由 FinishRequest 先声明（优先）；路线完成却不在原目标 → 失败（不再留下只剩记账的死请求）
        RequestTracker.DeclareEnd(v, r.Job?.RequestId, to switch {
            RouteStatus.Completed or RouteStatus.Failed => RequestOutcome.Failed,
            RouteStatus.Rejected => RequestOutcome.Rejected,
            _ => RequestOutcome.Cancelled,
        }, r.RouteId, to == RouteStatus.Completed ? $"路线 {r.RouteId} 完成但不在请求原目标" : $"路线 {r.RouteId} {to}（{cause}）：{detail}");
        bool requeued = afterEnd != null && await afterEnd().ConfigureAwait(false);
        AuditRoute(v, r, cur.Status, to, cause, cur.Intent, cancelPending, stopStep,
                   cancelPending && to == RouteStatus.Completed ? $"{detail}（取消未生效：设备已走完，按设备事实记完成）" : detail, requeued);
        return true;
    }

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】下发结果未知的同号重发义务就此解除（路线进收尾 / 进终态）。msg 为空则不告警（路线结束时静默清）。
    /// yzc: 只清下发结果未知，不动落库待对账（E-11：两种冻结独立）
    /// </summary>
    public void StopResend(VehicleRuntime v, string? msg) {
        if (!v.DispatchUnknown) return;
        v.DispatchUnknown = false;
        _state.ChangeVersion++;
        if (msg != null) _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}");
    }

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】表外迁移被拒：Critical + 审计，状态与占用不变；严格模式（附录 A #40）抛异常暴露实现缺陷</summary>
    public void RejectRoute(VehicleRuntime v, Route r, RouteStatus from, RouteStatus to, RouteStateCause cause, string detail) {
        string reason = $"路线 {r.RouteId} {from} → {to}（原因 {cause}）不在 §10 合法边表内：{detail}";
        if (_cfg.StrictStateTransitions) throw new InvalidOperationException($"非法路线状态迁移：车{v.RmsId} {reason}");
        _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId, $"非法路线状态迁移已拒绝：车{v.RmsId} {reason}；状态与占用不变（实现缺陷，请排查触发点）");
        _journal.Audit((seq, tick, utc) => new RouteStateRejected(seq, tick, utc, v.RmsId, r.RouteId, from, to, cause, reason));
    }

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】发一条路线状态审计（对外的指令进度事件）</summary>
    public void AuditRoute(VehicleRuntime v, Route r, RouteStatus? from, RouteStatus to, RouteStateCause cause, RouteStatus? intent,
                            bool cancelPending, int? stopStep, string detail, bool requeued = false) =>
        _journal.Audit((seq, tick, utc) => new RouteStateChanged(seq, tick, utc, v.RmsId, r.RouteId, r.Job?.RequestId, r.Purpose, r.CommitVersion,
                                                        from, to, cause, intent, cancelPending, requeued, stopStep, detail));
}
