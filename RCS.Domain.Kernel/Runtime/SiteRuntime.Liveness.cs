using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;


// 定时拍：晚点顺延、停滞检测、排队重试、预放行、堵车处理、在线不变量
public sealed partial class SiteRuntime {

    public Task SetTrafficPlanAsync(TrafficPlan plan) => RunAsync(() => { _evasion.Traffic = plan; return Task.CompletedTask; }, null, "SetTrafficPlan");

    /// <summary>取走内核让不开的堵车</summary>
    public Task<IReadOnlyList<JamReport>> TakeJamsAsync() => RunAsync(() => Task.FromResult(_jams.Take()), null, "TakeJams");

    public Task SetOneWayAsync(IReadOnlyDictionary<int, bool> segments) => RunAsync(() => { _evasion.SetOneWay(segments); return Task.CompletedTask; }, null, "SetOneWay");
    public Task<IReadOnlyList<SegmentStat>> DrainEvasionStatsAsync() => RunAsync(() => Task.FromResult(_evasion.DrainStats()), null, "DrainEvasionStats");

    public Task<int?> PickParkingAsync(int rmsId, int? goal, IReadOnlySet<int>? avoid, bool clearWay = false) =>
        RunAsync(() => Task.FromResult(_evasion.PickParking(rmsId, new EvasionService.SpotQuery(goal, Avoid: avoid, NearGoal: goal is not null), clearWay)), rmsId, "PickParking");

    /// <summary>每拍一次。各步互相隔开：一步出错只跳过它自己，后面的照做；步骤里面再逐台车隔开（StepGuard）</summary>
    public Task PumpAsync() => RunAsync(async () => {
        int now = Now;
        // 写权被新实例接管后，什么都不再做
        Task Step(string what, Func<Task> work) => _fence.IsFenced ? Task.CompletedTask : _guard.RunAsync(what, null, work);
        void Do(string what, Action work) { if (!_fence.IsFenced) _guard.Run(what, null, work); }
        await Step("处理冻结", () => _dispatch.ServiceFreezesAsync(now)).ConfigureAwait(false);   // 同号重发 / 落库对账，恢复期也要做（冻结与对账不依赖软预约）
        await Step("补写异步落库", _flags.ServiceAsyncWriteFaultsAsync).ConfigureAwait(false);   // 取出异步落库失败 → 告警 + 审计 + 同步补写（在写者线程内做，单写者不变）
        // 释放规则每拍兜底：释放判定只看执行期占用，事件后漏判最多晚一拍释放，不会永久泄漏（恢复期也做，只缩小）
        await Step("释放资源", _leases.ReconcileAllLeasesAsync).ConfigureAwait(false);
        Do("检查人工登记", () => _life.ScanPendingRegistrations(now));   // 人工登记等作废确认超时 → 拒绝（恢复期也扫）
        // 恢复期不判环、不重试排队、不签发许可、不查不变量（库里 ConfirmedStep 可能偏旧，恢复期内占用允许暂时偏大甚至相交）。
        // 恢复期定时拍只判断能否结束恢复、更新顺延量——不再扫停滞：恢复期车的水位是库里的旧值、许可计时从重建时刻起算，
        // 拿它判"有许可却不走"会把正在定位 / 刚自洽的车误转故障；停滞检测从恢复结束（转 Running）的那一拍开始
        if (_state.RunState == SiteRunState.Recovering) {
            await Step("结束恢复", () => _recovery.TryFinishRecoveryAsync(now)).ConfigureAwait(false);
            if (_state.RunState == SiteRunState.Recovering) { Do("更新顺延", () => _exec.UpdateDelays(now)); return; }
        }
        Do("更新顺延", () => _exec.UpdateDelays(now));
        await Step("检查离线", _life.ScanOfflineTimeoutAsync).ConfigureAwait(false);   // 定位中且失联超时 → 转维护（运行期才扫）
        Do("离线报警", _exec.ScanOfflineAlarms);
        await Step("检查停滞", () => _liveness.DetectStallsAsync(now)).ConfigureAwait(false);
        await Step("检查收尾", () => _exec.ScanClosingAsync(now)).ConfigureAwait(false);   // 收尾滞留：告警要证据 → 再超时转故障转人工（占用不缩）
        await Step("检查完成", () => _liveness.ScanFinishingAsync(now)).ConfigureAwait(false);   // 完成滞留：到了末步迟迟无终态 → 告警并要终态 → 再超时转故障（占用不缩）
        await Step("补做取消", RunHeldCancelsAsync).ConfigureAwait(false);
        await Step("重试排队", () => _liveness.RetryPendingMovesAsync(now)).ConfigureAwait(false);
        await Step("放行", _permits.ReevaluateAsync).ConfigureAwait(false);         // 兜底重算（含待重评估清单里的车）
        await Step("处理堵车", _jams.ResolveAsync).ConfigureAwait(false);           // 堵车兜底：场上变了、上次没办法的再试
        Do("检查滞留", () => _liveness.ScanPendingReeval(now));   // 重算后仍在清单里、停在许可末端超时的 → 告警"无阻塞方滞留"
        Do("检查占用", _liveness.CheckInvariants);
        Do("统计避让", _evasion.Track);
    }, name: "Pump");

}
