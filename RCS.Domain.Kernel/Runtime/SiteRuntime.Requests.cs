// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Requests.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 避让规格批次 A（§16.2 无进展预算、§16.3 / §15.4 三个独立期限）：原请求保护。
// yzc: 所有自动恢复入口（挂起超时绕行、死锁解除、临时退让、续程、晚点重排）都经这里记账；期限每拍独立扫描，不依赖场地变化版本号。
// yzc: 到期 / 耗尽只停止新的自动处理并告警一次（按状态迁移去重），请求、原目标、已获许可与真实占用一律保留；人工 ResumeRequest 才重新启用。
public sealed partial class SiteRuntime {

    /// <summary>yzc: 拍数换成时长（期限一律按 UTC 存，重启换拍号原点不会延长期限）</summary>
    private TimeSpan TicksToSpan(double ticks) => TimeSpan.FromMilliseconds(ticks * _map.TickMs);

    /// <summary>
    /// yzc: §16.2：当前路线的请求进展记账（没有就按路线自带的请求号建一份：旧数据 / 缺记账时的保守补建）。
    /// yzc: 临时退让路线的原目标取续程原终点，不能拿临时停点当原目标
    /// </summary>
    private RequestProgressRecord? EnsureProgress(VehicleRuntime v) {
        if (v.Route?.Job is not { } job) return v.ReqProgress;
        string rid = job.RequestId ?? $"LEGACY-{v.Route.RouteId}";
        if (v.ReqProgress?.RequestId == rid) return v.ReqProgress;
        int goal = v.Continuation?.GoalCell ?? v.Route.Poses[v.Route.LastStep].CellIdx;
        SetReqProgress(v, NewProgress(v, rid, goal));
        return v.ReqProgress;
    }

    /// <summary>
    /// yzc: §16.2：确认位置后更新进展——只有确认格到原目标的车型静态距离创新低才算进展：清零无进展恢复次数与时限、解除"停止自动恢复"。
    /// yzc: 原地动作、退远、回到历史位置、下发成功、已许可步增长都不算进展（预计走到 GrantedStep 不算，只认确认位置）
    /// </summary>
    private void UpdateProgressOnConfirm(VehicleRuntime v, int cell) {
        if (v.ReqProgress is not { } p) return;
        int d = StaticDistance(v, cell, p.GoalCell);
        if (d >= p.BestDistance) return;
        var upd = p with { BestDistance = d, NoProgressRecoveries = 0, RecoverySinceUtc = null, Exhausted = false };
        ObserveAsyncWrite(SaveVehicleTask(v, VehicleWriteKind.RequestProgress, s => s with { RequestProgress = upd }), v.RmsId, "请求进展");   // shk：线 B 整行快照写（异步）【迁移方案§2.3.8】   // shk：异步写失败不再被丢弃，入观测队列告警【迁移方案§5-C-2】   // yzc: 进展只会放宽限制，可异步写（丢了重启后只会更保守）
        v.ReqProgress = upd;
    }

    /// <summary>
    /// yzc: §16.2：能否再做一次自动恢复（绕行 / 退让 / 续程 / 晚点重排）。已停止、预算耗尽、无进展时限到 → 置"停止自动恢复"并告警一次，返回 false。
    /// yzc: countsAsRecovery = true 时预算检查用"已用次数 ≥ 预算"；晚点重排不计次数，只受时限约束
    /// </summary>
    private bool RecoveryAllowed(VehicleRuntime v, string why, bool countsAsRecovery = true) {
        var p = v.Route != null ? EnsureProgress(v) : v.ReqProgress;
        if (p == null) return true;
        if (p.Exhausted) return false;
        string? stop = null;
        if (countsAsRecovery && p.NoProgressRecoveries >= _cfg.ReplanBudget)
            stop = $"自上次真实进展以来已自动恢复 {p.NoProgressRecoveries} 次（预算 {_cfg.ReplanBudget}），原目标 Cell{p.GoalCell} 的静态距离仍未低于 {p.BestDistance}";
        else if (p.RecoverySinceUtc is DateTime since && _clock.UtcNow - since > TicksToSpan(_cfg.NoProgressTimeoutTicks))
            stop = $"进入自动恢复已超过无进展时限 {_cfg.NoProgressTimeoutTicks} 拍，原目标 Cell{p.GoalCell} 的静态距离仍未低于 {p.BestDistance}";
        if (stop == null) return true;
        SetReqProgress(v, p with { Exhausted = true });
        Raise(AlarmLevel.Critical, AlarmKind.ReplanBudgetExhausted, v.RmsId,
              $"车{v.RmsId} 请求 {p.RequestId}（{why}）：{stop}，停止新的自动恢复并转人工；已获许可照常走完，占用与原请求保留");
        return false;
    }

    /// <summary>yzc: §16.2：记一次自动恢复（次数加一；首次进入恢复记下时刻，无进展时限从这里起算）。同步落库，重启后预算不清零</summary>
    private void CountRecovery(VehicleRuntime v, bool increment = true) {
        var p = v.Route != null ? EnsureProgress(v) : v.ReqProgress;
        if (p == null) return;
        var upd = p with {
            NoProgressRecoveries = p.NoProgressRecoveries + (increment ? 1 : 0),
            RecoverySinceUtc = p.RecoverySinceUtc ?? _clock.UtcNow,
        };
        if (upd != p) SetReqProgress(v, upd);
    }

    /// <summary>yzc: 请求是否处于"待人工"：排队 / 续程期限到，或无进展预算 / 时限耗尽</summary>
    private static bool IsManualRequired(VehicleRuntime v) =>
        v.Pending?.ManualRequired == true || v.Continuation?.ManualRequired == true || v.ReqProgress?.Exhausted == true;

    /// <summary>yzc: 续程是否具备资格：临时路线已结束、车空闲、无残余、不在取消中、没有别的排队</summary>
    private static bool ContinuationEligible(VehicleRuntime v) =>
        v.State == VehicleState.Idle && v.Route == null && v.Residual == null && !v.CancelRequested && v.Pending == null;

    /// <summary>
    /// yzc: §16.3 / §15.4：每拍独立扫描三个期限（场地没变化也扫）：
    /// yzc: ① 普通排队：自请求被接受起超过 PendingDeadlineTicks；
    /// yzc: ② 续程等待：自首次具备续程资格起超过 ContinuationDeadlineTicks（首次具备资格时记下起点并落库）；
    /// yzc: ③ 临时退让全程：临时路线被接受时固定的期限到了还没结束。
    /// yzc: 到期只告警一次并置待人工（停止自动重试 / 恢复），不取消、不转空闲、不删原目标、不释放许可与占用
    /// </summary>
    private void ScanRequestDeadlines(int now) {
        var utc = _clock.UtcNow;
        foreach (var v in _vehicles.Values) {
            if (v.Pending is { ManualRequired: false, AcceptedUtc: DateTime acc } p && utc - acc > TicksToSpan(_cfg.PendingDeadlineTicks)) {
                SetPending(v, p with { ManualRequired = true });
                Raise(AlarmLevel.Warning, AlarmKind.RequestDeadlineExceeded, v.RmsId,
                      $"车{v.RmsId} 排队请求 {p.Job.RequestId}（目标 Cell{p.GoalCell}）超过 {_cfg.PendingDeadlineTicks} 拍仍未提交（最近原因 {p.LastReason}，定时重试 {p.TimerRetries} 次），"
                      + "置待人工；请求与原目标保留，人工确认后可恢复自动重试");
            }
            if (v.Continuation is not { ManualRequired: false } c) continue;
            if (c.EligibleSinceUtc == null && ContinuationEligible(v)) {
                c = c with { EligibleSinceUtc = utc };
                SaveContinuation(v, c);
            }
            if (c.EligibleSinceUtc is DateTime es && utc - es > TicksToSpan(_cfg.ContinuationDeadlineTicks)) {
                SaveContinuation(v, c with { ManualRequired = true });
                Raise(AlarmLevel.Warning, AlarmKind.RequestDeadlineExceeded, v.RmsId,
                      $"车{v.RmsId} 临时退让结束后 {_cfg.ContinuationDeadlineTicks} 拍仍未续程到原终点 Cell{c.GoalCell}（请求 {c.Job.RequestId}），置待人工；续程请求保留");
            } else if (c.TripDeadlineUtc is DateTime td && utc > td && v.Route is { Purpose: RoutePurpose.TemporaryEvasion } tr) {
                SaveContinuation(v, c with { ManualRequired = true });
                if (v.ReqProgress is { Exhausted: false } rp) SetReqProgress(v, rp with { Exhausted = true });
                Raise(AlarmLevel.Warning, AlarmKind.RequestDeadlineExceeded, v.RmsId,
                      $"车{v.RmsId} 临时退让路线 {tr.RouteId} 超过全程期限仍未结束（已确认第 {v.ConfirmedStep} 步 / 已许可第 {v.GrantedStep} 步），"
                      + $"停止新的自动恢复并置待人工；已获许可照常走完，原目标 Cell{c.GoalCell} 与占用保留");   // yzc: 补 $，原来插值不生效
            }
        }
    }

    /// <summary>yzc: 续程记录写库后改内存（同步；写失败抛出，由调用方隔离）</summary>
    private void SaveContinuation(VehicleRuntime v, ContinuationRecord? c) {
        WaitStore(SaveVehicleTask(v, VehicleWriteKind.Continuation, s => s with { Continuation = c }), "SaveContinuationAsync");   // shk：线 B 整行快照写【迁移方案§2.3.8】   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        v.Continuation = c;
    }

    /// <summary>
    /// yzc: §16.3：人工明确授权恢复自动处理——清除待人工，期限从现在重新起算，重试 / 无进展计数清零；请求身份、原目标、原定序键都不变
    /// </summary>
    private void ResumeRequest(VehicleRuntime v) {
        var utc = _clock.UtcNow;
        if (v.Pending is { } p) SetPending(v, p with { ManualRequired = false, AcceptedUtc = utc, TimerRetries = 0 });
        if (v.Continuation is { } c) {
            // yzc: 仍在临时退让路线上时，全程期限按与 TryEvade 同一口径从现在重新固定；原来直接置空，恢复后的临时路线再也不受全程期限保护
            DateTime? trip = v.Route is { Purpose: RoutePurpose.TemporaryEvasion } tr
                ? utc + TicksToSpan(Math.Max(tr.TotalDuration * 1000.0 / _map.TickMs * _cfg.EvasionTripFactor, _cfg.EvasionTripMinTicks))
                : null;
            SaveContinuation(v, c with { ManualRequired = false, EligibleSinceUtc = null, TripDeadlineUtc = trip });
        }
        if (v.ReqProgress is { } rp) SetReqProgress(v, rp with { Exhausted = false, NoProgressRecoveries = 0, RecoverySinceUtc = null });
        v.NextRetryTick = Now;
        _changeVersion++;
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"人工恢复车{v.RmsId} 请求 {CurrentRequestId(v) ?? "-"} 的自动处理");
    }
}
