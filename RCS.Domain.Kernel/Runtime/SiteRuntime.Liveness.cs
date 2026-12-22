using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Liveness.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 定时拍：晚点顺延、停滞检测、活性闭环（等待图判环 / 挂起超时重规划）、预放行、在线不变量（方案 §7.3、§9、§1.3.5）
public sealed partial class SiteRuntime {

    public Task SetTrafficPlanAsync(TrafficPlan plan) => RunAsync(() => { _evasion.Traffic = plan; return Task.CompletedTask; }, null, "SetTrafficPlan");

    public Task SetOneWayAsync(IReadOnlyDictionary<int, bool> segments) => RunAsync(() => { _evasion.SetOneWay(segments); return Task.CompletedTask; }, null, "SetOneWay");
    public Task<IReadOnlyList<SegmentStat>> DrainEvasionStatsAsync() => RunAsync(() => Task.FromResult(_evasion.DrainStats()), null, "DrainEvasionStats");

    public Task<int?> PickParkingAsync(int rmsId, int? goal, IReadOnlyList<int>? yieldTo, IReadOnlySet<int>? avoid) =>
        RunAsync(() => Task.FromResult(_evasion.PickParking(rmsId, new EvasionService.SpotQuery(goal, Avoid: avoid, ExcludeSoft: yieldTo?.ToHashSet(), NearGoal: goal is not null))), rmsId, "PickParking");

    public Task PumpAsync() => RunAsync(async () => {
        int now = Now;
        await _dispatch.ServiceFreezesAsync(now).ConfigureAwait(false);   // yzc: 编排层 #3/#15：同号重发 / 落库对账，恢复期也要做（冻结与对账不依赖软预约）
        await _flags.ServiceAsyncWriteFaultsAsync().ConfigureAwait(false);   // yzc: 【章节8.4-Shk-执行期占用】S5：取出异步落库失败 → 告警 + 审计 + 同步补写（在写者线程内做，单写者不变）
        // yzc: 【章节8.1-Shk-资源类型】释放规则每拍兜底：释放判定只看执行期占用，事件后漏判最多晚一拍释放，不会永久泄漏（恢复期也做，只缩小）
        await _leases.ReconcileAllLeasesAsync().ConfigureAwait(false);
        _life.ScanPendingRegistrations(now);   // yzc: 【章节8.3-Shk-车辆状态机】E-10 R5：人工登记等作废确认超时 → 拒绝（恢复期也扫）
        // yzc: v0.7A：恢复期（§8.9）不判环、不重试排队、不签发许可、不查不变量（库里 ConfirmedStep 可能偏旧，恢复期内占用允许暂时偏大甚至相交）。
        // yzc: 编排层 #20：恢复期定时拍只判断能否结束恢复、更新顺延量——不再扫停滞：恢复期车的水位是库里的旧值、许可计时从重建时刻起算，
        // yzc: 拿它判"有许可却不走"会把正在定位 / 刚自洽的车误转故障；停滞检测从恢复结束（转 Running）的那一拍开始
        if (_state.RunState == SiteRunState.Recovering) {
            await _recovery.TryFinishRecoveryAsync(now).ConfigureAwait(false);
            if (_state.RunState == SiteRunState.Recovering) { _exec.UpdateDelays(now); return; }
        }
        _exec.UpdateDelays(now);
        await _life.ScanOfflineTimeoutAsync().ConfigureAwait(false);   // yzc: 【章节8.3-Shk-车辆状态机】E-10 R3：定位中且失联超过附录 A #38 → 转维护（运行期才扫）
        await _liveness.DetectStallsAsync(now).ConfigureAwait(false);
        await _exec.ScanClosingAsync(now).ConfigureAwait(false);   // yzc: 【章节8.4-Shk-执行期占用】§9.4 收尾滞留：告警要证据 → 再超时转故障转人工（占用不缩）
        await _liveness.ScanFinishingAsync(now).ConfigureAwait(false);   // yzc: 【章节9.4-Shk-死锁与活性】L5：§9.4 完成滞留：到了末步迟迟无终态 → 告警并要终态 → 再超时转故障（占用不缩）
        // yzc: D-13 修复：long 运算，不会溢出
        if ((long)now - _lastLivenessTick >= _cfg.DeadlockScanEveryTicks) { _lastLivenessTick = now; await _liveness.LivenessAsync(now).ConfigureAwait(false); }
        await _liveness.RetryPendingMovesAsync(now).ConfigureAwait(false);
        await _requests.ScanRequestDeadlinesAsync(now).ConfigureAwait(false);   // yzc: 避让规格 §16.3 / §15.4：排队 / 续程 / 临时退让全程期限每拍独立扫描（场地没变化也扫）
        await _permits.ReevaluateAsync().ConfigureAwait(false);                // yzc: 段许可更新 兜底重算（含待重评估清单里的车，§8.9 开发规格 3.6-四）
        _liveness.ScanPendingReeval(now);      // yzc: 段许可更新 重算后仍在清单里、停在许可末端超时的 → 告警"无阻塞方滞留"
        _liveness.CheckInvariants();
        _evasion.TrackStats();
    }, name: "Pump");

    // ==================== 完成滞留（§9.4，L5）====================

    // yzc: 【章节9.1-Shk-死锁与活性】L9：原 FindCycles（每车单出边的链跟踪）已删除，判环由 WaitGraph.Analyze（与 / 或图约简 + 死锁集合上的 SCC，LivenessPolicy.cs）取代

}
