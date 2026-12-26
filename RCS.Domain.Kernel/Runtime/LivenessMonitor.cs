using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 定时拍里的检测：停滞 DetectStalls、完成滞留 ScanFinishing、待重评估滞留 ScanPendingReeval；
/// 排队请求重试 RetryPendingMoves（场地变化版本号变化才重试）、在线不变量检查 CheckInvariants。堵车由 JamResolver 处理。
/// RetriedVersion = 上次重试排队请求时的场地变化版本号。只在循环线程上调用。
/// </summary>
internal sealed class LivenessMonitor(RuntimeContext ctx, PermitService permits, RequestTracker requests, VehicleLifecycle life, RouteDispatcher dispatch, EvasionService evasion)
{
    private readonly SiteMap _map = ctx.Map;
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly IVehicleCommandPort _cmd = ctx.Cmd;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly ReservationTable _table = ctx.Table;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelIo _io = ctx.Io;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly PermitService _permits = permits;
    private readonly RequestTracker _requests = requests;
    private readonly VehicleLifecycle _life = life;
    private readonly RouteDispatcher _dispatch = dispatch;
    private readonly EvasionService _evasion = evasion;
    private readonly LiftZone _lifts = ctx.Lifts;
    /// <summary>上次重试排队请求时的场地变化版本号</summary>
    public long RetriedVersion = -1;

    /// <summary>
    /// 待重评估超时告警。在清单里 + 已停在许可末端 + 超过 PendingReevalTimeoutTicks 拍 → 告警一次；
    /// 限流：每个超时周期最多一次。没有对端，不算堵车。
    /// </summary>
    public void ScanPendingReeval(int now) {
        foreach (var v in _vehicles.Values) {
            if (!IsPendingLinger(v, now) || now - v.PendingAlarmTick <= _cfg.PendingReevalTimeoutTicks) continue;
            v.PendingAlarmTick = now;
            _journal.Raise(AlarmLevel.Info, AlarmKind.NoBlockerLinger, v.RmsId,
                $"车{v.RmsId} 无阻塞方滞留：在待重评估清单里（{v.PendingCause}），停在第 {v.GrantedStep} 步已 {now - PendingWaitingSince(v)} 拍（阈值 {_cfg.PendingReevalTimeoutTicks}）");
        }
    }

    /// <summary>待重评估且已停在许可末端、超过固定超时</summary>
    public bool IsPendingLinger(VehicleRuntime v, int now) =>
        v.PendingReeval && v.State == VehicleState.Working && v.Route != null && !v.HasUnwalkedResidual
        && !v.HasUnwalkedGrant && now - PendingWaitingSince(v) > _cfg.PendingReevalTimeoutTicks;

    /// <summary>待重评估车从哪一拍开始真正停着：进入清单时刻与到达许可末端时刻取较晚者</summary>
    public static int PendingWaitingSince(VehicleRuntime v) => Math.Max(v.PendingSinceTick, v.ConfirmedAtTick);

    private HashSet<int>? _liftCells;
    private const double NoCodeLimitMs = 30000;   // 车一直报在走，却这么久没有新格码：按停滞算

    /// <summary>
    /// 停滞检测：只有手里有许可（GrantedStep > ConfirmedStep）才计停滞；
    /// 阈值 = ceil(下一动作拍数 × (1 + 缓冲)) + 观测补偿 ceil(上报周期 / 拍长) + 附加拍。超阈值 → 故障，占用冻结。
    /// </summary>
    public async Task DetectStallsAsync(int now) {
        // 有没走完的许可才计停滞；走残余段时按残余下一动作计时，否则按当前路线
        foreach (var v in _vehicles.Values.Where(v => v.State == VehicleState.Working && v.Route != null
                     && (v.HasUnwalkedResidual || v.HasUnwalkedGrant)).ToList()) await _guard.RunAsync("检查停滞", v.RmsId, async () => {   // 用有效确认步 c*：许可末端是原地步时 c 推不动
            bool onResidual = v.HasUnwalkedResidual;
            var r = onResidual ? v.Residual!.Route : v.Route!;
            int c = onResidual ? v.Residual!.Confirmed : v.ConfirmedStep;
            int e = onResidual ? v.EffectiveResidualStep() : v.EffectiveConfirmedStep();   // 有效确认步 c*
            // 下一步是进轿厢或乘梯：在等提升机，等多久都不算停滞（提升机坏了由人在任务中心结束换层）
            if (e + 1 <= r.LastStep && (r.Actions[e + 1]?.Kind == MoveKind.ChangeLayer || (_liftCells ??= _map.LiftCells()).Contains(r.Poses[e + 1].CellIdx))) return;
            int threshold = StallThresholdTicks(v, r, c, e);
            int since = Math.Max(v.ConfirmedAtTick, v.LastGrantTick);
            // 车说自己还在走，只是没扫到格码（漏扫）：不算停滞，别的车不用绕它、单子不用放回。一直没有新格码的，太久了照样算
            int still = Math.Max(since, v.MovingAtTick), noCode = Math.Max(threshold, (int)Math.Ceiling(NoCodeLimitMs / _map.TickMs));
            if (now - still <= threshold && now - since <= noCode) {
                if (v.IsStalled && !v.PositionUnsure) { v.StallMark = null; _state.ChangeVersion++; }   // 判成停滞以后又动起来了（位置对不上的，等又读到路线上的格再清）
                return;
            }
            if (_cfg.AutoRecoverOnReconnect) {   // 只提示不报警（用户定）、占用不动：车继续走就自动消除，停着且有空闲证据则按实际位置自动恢复
                if (v.IsStalled) return;
                v.StallMark = v.ProgressMark;
                _state.ChangeVersion++;
                _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleStalled, v.RmsId,
                    $"车{v.RmsId} 停滞：路线 {r.RouteId} 已 {now - since} 拍（阈值 {threshold}）未确认到达第 {e + 1} 步，占用保持，等车继续走或报空闲后自动恢复");
                return;
            }
            await _life.EnterFaultAsync(v, VehicleStateCause.Stalled, "停滞超时").ConfigureAwait(false);
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                onResidual   // 残余段停滞单独说明：占用含旧路线残余，转故障后只能人工登记
                    ? $"车{v.RmsId} 停滞：旧路线 {r.RouteId} 残余许可到第 {v.Residual!.Granted} 步，但 {now - since} 拍（阈值 {threshold}）未确认到达第 {e + 1} 步且无停稳证据，转故障，占用（含残余）冻结，需人工"
                    : $"车{v.RmsId} 停滞：有许可到第 {v.GrantedStep} 步，但 {now - since} 拍（阈值 {threshold}）未确认到达第 {e + 1} 步，转故障，占用冻结");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 停滞 / 完成滞留共用的阈值：阈值基准 = (c, e+1] 各步耗时之和：(c, e] 的原地步取 max(车型动作耗时, 计划到达间隔)
    /// （等待步车型耗时为 0，只能看计划），下一移动步 e+1 只取车型动作耗时（计划含递延等待，也取计划间隔会让停滞判定变慢）；act 为 null 按 0 计。
    /// 阈值 = ceil(基准 × (1 + 缓冲)) + 观测补偿 ceil(上报周期 / 拍长) + 附加拍；缓冲 = StallBufferRatio + 载货加成（载货车动作波动更大）。
    /// c = 已确认步，e = 有效确认步 c*，r = 计时所依据的路线（当前路线或残余路线）
    /// </summary>
    public int StallThresholdTicks(VehicleRuntime v, Route r, int c, int e) {
        double baseTicks = 0;
        for (int s = c + 1; s <= e + 1 && s <= r.LastStep; s++) {
            double actTicks = 0;
            if (r.Actions[s] is { } act) {
                var ctx = new MotionContext(r.Poses[s - 1].Axis, v.Height, v.Load, true, v.TimingMultiplier);
                actTicks = v.Model.GetDuration(act with { StopAtEnd = s == e + 1 }, ctx).TotalMilliseconds / _map.TickMs;
            }
            baseTicks += s <= e ? Math.Max(actTicks, VehicleRuntime.PlannedArrival(r, s) - VehicleRuntime.PlannedArrival(r, s - 1)) : actTicks;
        }
        double buffer = _cfg.StallBufferRatio + (v.Load == LoadState.Loaded ? _cfg.StallLoadedBonus : 0);   // 载货加成
        return (int)Math.Ceiling(baseTicks * (1 + buffer))
             + (int)Math.Ceiling(v.Model.PositionReporting.ReportPeriodMs / _map.TickMs)
             + _cfg.StallExtraTicks;
    }

    /// <summary>完成滞留候选：作业中、非收尾 / 非取消、无残余与附加冻结格、已许可到末步且有效确认步也在末步（c* = g = 末步）——只差一个终态</summary>
    public bool IsFinishCandidate(VehicleRuntime v) =>
        v.State == VehicleState.Working && v.Route is { } r && !v.IsClosing && !v.CancelRequested
        && v.Residual == null && v.ExtraCells.Count == 0
        && v.GrantedStep == r.LastStep && v.EffectiveConfirmedStep() == r.LastStep;

    /// <summary>完成滞留告警阈值 = max(末步停滞阈值, ClosingStallTicks)（与收尾滞留同构）</summary>
    public int FinishWarnTicks(VehicleRuntime v) {
        var r = v.Route!;
        return Math.Max(StallThresholdTicks(v, r, v.ConfirmedStep, r.LastStep), _cfg.ClosingStallTicks);
    }

    /// <summary>完成滞留从哪一拍起算：最近确认与最近签发取较晚者</summary>
    public static int FinishSince(VehicleRuntime v) => Math.Max(v.ConfirmedAtTick, v.LastGrantTick);

    /// <summary>
    /// 完成滞留扫描（与 ScanClosing 同构）。到了末步迟迟没有终态：
    /// 超告警阈值 → 只写日志（用户定）+ 向适配层要一次终态（每条路线只要一次）；再超 ClosingFaultTicks→ 经迁移入口转故障（FinishTimeout）、
    /// 占用冻结不缩（只能人工登记），Critical 告警。超时只告警 / 转状态，从不缩小占用
    /// </summary>
    public async Task ScanFinishingAsync(int now) {
        foreach (var v in _vehicles.Values.Where(x => !x.IsFrozen && IsFinishCandidate(x)).ToList()) await _guard.RunAsync("检查完成", v.RmsId, async () => {
            var r = v.Route!;
            int since = FinishSince(v), warn = FinishWarnTicks(v);
            if (now - since <= warn) return;
            if (v.FinishEvidenceRouteId != r.RouteId) {
                v.MarkFinishEvidenceRequested(r.RouteId);
                _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleStalled, v.RmsId,
                      $"车{v.RmsId} 完成滞留：路线 {r.RouteId} 已到末步 {r.LastStep}，{now - since} 拍没有终态（阈值 {warn}），要求适配层补报");
                AuditLiveness(LivenessEventKind.FinishLinger, new[] { v.RmsId }, v.RmsId,
                              $"路线 {r.RouteId} 已到末步 {now - since} 拍无终态（阈值 {warn}，计时起点 {since}），要求适配层补报终态");
                await _io.TryDeviceAsync(ct => _cmd.RequestStatusReportAsync(v.RmsId, ct), "补报状态", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} 完成滞留要终态的调用失败：{ex.Message}").ConfigureAwait(false);
                return;   // 调用里同线程重入的终态事件可能已经结束了路线，下一拍再看
            }
            if (now - since <= warn + _cfg.ClosingFaultTicks) return;
            await _life.EnterFaultAsync(v, VehicleStateCause.FinishTimeout, "完成滞留超时").ConfigureAwait(false);
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                  $"车{v.RmsId} 完成滞留超时：路线 {r.RouteId} 已到末步 {now - since} 拍仍无终态（阈值 {warn}+{_cfg.ClosingFaultTicks}），转故障，占用冻结不释放，需人工确认后登记");
            AuditLiveness(LivenessEventKind.FinishTimeout, new[] { v.RmsId }, v.RmsId,
                          $"路线 {r.RouteId} 已到末步 {now - since} 拍仍无终态（阈值 {warn}+{_cfg.ClosingFaultTicks}），转故障，占用冻结");
        }).ConfigureAwait(false);
    }

    /// <summary>结构化活性审计：不进业务写组，只进审计环</summary>
    public void AuditLiveness(LivenessEventKind kind, IReadOnlyList<int> members, int? victim, string detail) =>
        _journal.Audit((seq, tick, utc) => new LivenessEvent(seq, tick, utc, kind, members, victim, detail));

    /// <summary>
    /// 排队请求重试：按统一优先序（请求自带的完整定序键）依次尝试；成功即下发并清除排队（随新路线的原子写组一起清），失败继续排队。
    /// 触发 = 场地有变化（事件唤醒），或到了定时重试拍（场地没变也按 RetryEveryTicks 重试，最多 MaxRetryAttempts 次）；
    /// 同一请求同一拍最多试一次；资格不满足（冻结 / 收尾 / 残余）不消耗次数；待人工的请求不再自动试。
    /// 没得出结论的（RetryOwed）接着试；一台车出错只跳过它自己。
    /// 防抖：业务改目的地、重启恢复续跑两类以外的排队（IsDebounceExemptPending），车仍在前进（IsStillProgressing）时不触发规划
    /// </summary>
    public async Task RetryPendingMovesAsync(int now) {
        foreach (var v in _vehicles.Values) await GuardAsync(v, "给剩下的路排重算", () => _life.QueueReplanIfNoReservationsAsync(v)).ConfigureAwait(false);   // 断线回来、重启后，剩下的路要重算
        bool changed = _state.ChangeVersion != RetriedVersion;
        RetriedVersion = _state.ChangeVersion;
        // 让完路回原终点的单独一槽，优先于普通排队请求
        foreach (var v in _vehicles.Values.Where(v => v.Continuation != null).OrderBy(v => v.Continuation!.Job.Key).ToList()) await GuardAsync(v, "让完路回原终点", () => _evasion.RetryContinuationAsync(v, now, changed)).ConfigureAwait(false);
        foreach (var v in _vehicles.Values.Where(v => v.Pending != null).OrderBy(v => v.Pending!.Job.Key).ToList()) await GuardAsync(v, "重试排队的移动请求", () => RetryPendingAsync(v, now, changed)).ConfigureAwait(false);
    }

    private async Task GuardAsync(VehicleRuntime v, string step, Func<Task> work) {
        if (!await _guard.RunAsync(step, v.RmsId, work).ConfigureAwait(false)) v.RetryOwed = true;
    }

    private async Task RetryPendingAsync(VehicleRuntime v, int now, bool changed) {
        var p = v.Pending!;
        if (p.ManualRequired) return;
        bool timer = !changed;
        if (timer && (now < v.NextRetryTick || p.TimerRetries >= _cfg.MaxRetryAttempts && !v.RetryOwed)) return;
        if (v.LastTrialTick == now) { v.RetryOwed = true; return; }
        if (v.State is not (VehicleState.Idle or VehicleState.Working) || v.CancelRequested || !_dispatch.CanReplace(v)) return;
        if (RouteDispatcher.CommitBlockedReason(v) != null) return;   // 冻结 / 收尾中先不重试，解除时场地版本号会变，再按序重试
        // 防抖：非例外的排队请求，车还在作业中且手里有没走完的许可 / 还能签发新许可时不触发规划，
        // 等它停到许可末端且签不出新许可再试（不占本拍试次、不消耗定时重试次数）；例外请求不做签发探测
        if (!IsDebounceExemptPending(v, p) && await IsStillProgressingAsync(v).ConfigureAwait(false)) return;
        // 排队请求所属认领已关闭 / 请求已撤销（如停稳合法化或重启续跑重新排进来的）：不再规划，撤销排队、按已取消结束
        // 停在轿厢里的先照常算路开出来，再取消（RunHeldCancelsAsync）
        if (!_lifts.CancelWaits(v) && _requests.Revoked(p.Job.RequestId, p.Job) is string revoked) {
            await _requests.EndPendingAsync(v, p, RequestOutcome.Cancelled, revoked).ConfigureAwait(false);
            _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 排队的移动请求 {p.Job.RequestId} 已撤销（{revoked}），不再重试");
            return;
        }
        v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
        // 排队的是新请求：旧请求让完路要回的地方作废，不然车到了新终点还会被叫回去
        var back = v.Continuation?.Job.RequestId == p.Job.RequestId ? v.Continuation : null;
        var res = await _dispatch.PlanAndDispatchAsync(v, p.GoalCell, p.Job, false, null, isReplan: false,
                                  intent: new CommitIntent(p.Purpose, back, null, "排队重试")).ConfigureAwait(false);
        // 库出错、算的时候跨了拍，都不是没有路：不计次数，接着试
        v.RetryOwed = res.Outcome == CommitOutcome.PersistFailed || res.Outcome == CommitOutcome.ConflictNoSideEffect && _ticks.Now != now;
        if (!res.Accepted && !v.RetryOwed) v.NoWayVersion = _state.ChangeVersion;
        int retries = p.TimerRetries + (timer && !v.RetryOwed ? 1 : 0);
        if (res.Accepted) {
            _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 排队的移动请求（目标 Cell{p.GoalCell}）重试成功：{res.Message}");
        } else if (res.FailReason == RouteFailReason.NoPath) {
            await _requests.EndPendingAsync(v, p, RequestOutcome.Unreachable, $"排队目标 Cell{p.GoalCell} 在车型静态图上不可达").ConfigureAwait(false);
            _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 排队的移动请求目标 Cell{p.GoalCell} 已不可达，撤销排队（请求 {p.Job.RequestId}）");
        } else if (v.Pending == p && (p.LastReason != res.FailReason || p.TimerRetries != retries)) {
            // 记最后失败原因（诊断，不进等待图）与定时重试次数；不刷新接受时间
            await _requests.SetPendingAsync(v, p with { LastReason = res.FailReason, TimerRetries = retries }).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 防抖的例外："业务显式改目的地"与"恢复续跑"两类排队请求。PendingRecord 没有来源字段，按请求身份识别；以后新增的内部排队默认受防抖约束，要例外须在此补条件：
    /// ① 业务显式提交：请求号与当前路线的不同（同号改目标在提交时已被拒，同号重复提交不新建排队）；
    /// ② 恢复续跑（QueueReplanIfNoReservations）：同一请求、续原终点、且当前路线在预约表里没有窗口（重启后软预约为空）
    /// </summary>
    public bool IsDebounceExemptPending(VehicleRuntime v, PendingRecord p) {
        if (v.Route is not { } r) return true;   // 无路线的车不在作业中
        if (p.Job.RequestId != r.Job?.RequestId) return true;   // ①
        return p.GoalCell == r.Poses[r.LastStep].CellIdx && !_table.HasRoute(r.RouteId);   // ②
    }

    /// <summary>
    /// "仍在前进"：作业中且有路线，并且手里还有没走完的许可（GrantedStep &gt; 有效确认步），或此刻还能签发新许可
    /// （签发成功即已推送，车继续走，本拍不规划）。到了许可末端且签不出新许可才返回 false
    /// </summary>
    public async Task<bool> IsStillProgressingAsync(VehicleRuntime v) =>
        v.State == VehicleState.Working && v.Route != null && (v.HasUnwalkedGrant || await _permits.ReevaluateAsync(v).ConfigureAwait(false));

    /// <summary>
    /// 在线不变量：任意两车的水位占用不相交。被破坏 → 场地暂停（不再签发许可，车自然停在段尾）；
    /// 恢复成立后自动转回运行。越界冻结格是"怀疑区"，不参与此检查。
    /// </summary>
    public void CheckInvariants() {
        var owner = new Dictionary<int, int>();
        string? violation = null;
        foreach (var v in _vehicles.Values) {
            var cells = v.OccupiedCells(); cells.ExceptWith(v.ExtraCells);
            foreach (var c in cells) {
                if (owner.TryGetValue(c, out var o) && o != v.RmsId) { violation = $"车{o} 与车{v.RmsId} 的占用在 Cell{c} 相交"; break; }
                owner[c] = v.RmsId;
            }
            if (violation != null) break;
        }
        if (violation != null && _state.RunState != SiteRunState.Paused) {
            _state.RunState = SiteRunState.Paused;
            _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"不变量被破坏：{violation}，场地暂停签发许可");
        } else if (violation == null && _state.RunState == SiteRunState.Paused) {
            _state.RunState = SiteRunState.Running;
            _journal.ClearSite(AlarmKind.InvariantViolated);
            _journal.Raise(AlarmLevel.Info, AlarmKind.InvariantViolated, null, "不变量恢复成立，场地恢复运行");
        }
    }
}
