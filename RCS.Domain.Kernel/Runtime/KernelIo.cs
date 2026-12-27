using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 内核对外 IO（循环线程上调用）：设备端口的限时等待，启动时取写权、读库。平时写库不在这里，见 StoreQueue。
/// 只依赖存储端口、配置、写权与内核日志，不回调任何领域服务。
/// </summary>
internal sealed class KernelIo(IKernelStore store, KernelConfig cfg, WriterFence fence, KernelJournal journal)
{
    /// <summary>设备端口"尽力而为"调用：限时等待，失败只记 Warning 告警（结果未知由各处既有出口继续处理）</summary>
    public async Task TryDeviceAsync(Func<CancellationToken, Task> call, string what, AlarmKind kind, int rmsId, Func<Exception, string> message) {
        try { await WaitDeviceAsync(call, what).ConfigureAwait(false); }
        catch (Exception ex) { journal.Raise(AlarmLevel.Warning, kind, rmsId, message(ex)); }
    }

    /// <summary>循环线程上调用设备端口的限时等待（DevicePortTimeoutMs；0 = 不限时）</summary>
    public Task WaitDeviceAsync(Func<CancellationToken, Task> call, string what) =>
        BoundedWait.DeviceAsync(call, what, cfg.DevicePortTimeoutMs);

    /// <summary>
    /// Recover 第一步：向存储取场地写权（fencing_token 原子加一），之后旧实例迟到的写一律被存储拒绝；再读出全部内容。
    /// 只在启动时用，这时场地还没开始运行，等库不影响别人（StoreTimeoutMs；0 = 不限时）
    /// </summary>
    public async Task<KernelStoreSnapshot> LoadAsync(string writerInstanceId) {
        var grant = await BoundedWait.StoreAsync(store.AcquireWriterAsync(writerInstanceId), "取写权", cfg.StoreTimeoutMs).ConfigureAwait(false);
        fence.Acquire(grant.FencingToken);
        return await BoundedWait.StoreAsync(store.LoadAsync(), "读库", cfg.StoreTimeoutMs).ConfigureAwait(false);
    }
}
