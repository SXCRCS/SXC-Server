using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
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
                              () => _permits.EvaluatePermit(rmsId, routeId, fromStep, toStep), onDisposed: NotReady);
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

}

// yzc: 段许可更新 §8.9 开发规格辅助结构：他车及其执行期占用快照。【章节8.1-Shk-资源类型】原 PendingLane 由通用的 ResourceClaim 取代（ResourceLedger.cs）
internal readonly record struct OtherOcc(VehicleRuntime U, HashSet<int> Occ);
