using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;


// 段许可问询入口；判据与签发见 PermitService
public sealed partial class SiteRuntime {

    /// <summary>
    /// 段许可问询入口。作为"段许可请求"消息进单写者收件箱，由循环线程判许可（"检查不相交 + 登记许可"在一条消息内完成）；
    /// 调用线程等本条消息处理完后发布许可推送，返回已完成的 Task——端口契约"调用返回即有结果"（仿真车队据此单线程推进）。
    /// 批下来但还没写进库的，先回"等"，写成后推送（PermitAvailable）。
    /// 实例已关闭或在内核回调中（循环线程上）同步重入时不判许可，回 Hold(NotReady)（不抛给适配层，它稍后重问）。
    /// ct 只表示调用方不再等结果；已批许可不因调用方超时 / 取消而撤销，重试按同一路线号与已许可水位幂等返回
    /// </summary>
    public Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default) {
        SegmentPermitResult NotReady() => new SegmentPermitResult.Hold(new PermitBlocker(null, Math.Max(0, fromStep), WaitReason.NotReady));
        if (_disposed || OnLoop || _recoveryFailed || _fence.IsFenced) return Task.FromResult(NotReady());   // 重建失败 fail-closed 时不判许可
        var pending = EnqueueAsync(KernelMessageKind.Permit, nameof(RequestPermitAsync), (rmsId, routeId, fromStep, toStep),
                                   () => Task.FromResult(_permits.EvaluatePermit(rmsId, routeId, fromStep, toStep)), onDisposed: NotReady);
        return AwaitPermitAsync(pending, ct);
    }

    /// <summary>
    /// 许可问询：await 收件箱结果，不阻塞调用线程；ct 取消只表示调用方不再等——已批许可不撤销，调用方重问按同一路线号幂等拿回。
    /// 宿主异步模式下推送已由有序外发通道发布（pushes 为 null），同步模式下在本任务发布
    /// </summary>
    private async Task<SegmentPermitResult> AwaitPermitAsync(Task<(SegmentPermitResult Result, List<PermitPush>? Pushes)> pending, CancellationToken ct) {
        var (result, pushes) = await pending.WaitAsync(ct).ConfigureAwait(false);
        Publish(pushes);
        return result;
    }

}

// 辅助结构：他车及其执行期占用快照
internal readonly record struct OtherOcc(VehicleRuntime U, HashSet<int> Occ);
