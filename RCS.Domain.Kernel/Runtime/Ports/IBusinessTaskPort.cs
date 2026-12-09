namespace Kean.Domain.Kernel.Runtime;

/// <summary>业务桥接端口（协调 rms_tasks / 货位 / WMS 同步 / 前端广播）</summary>
public interface IBusinessTaskPort
{
    Task<IReadOnlyList<BusinessTask>> ScanAsync();
    Task<bool> BindJobAsync(long taskNo, string jobId);
    Task UpdateProgressAsync(long taskNo, int status, int rmsId);
    Task PickedUpAsync(BusinessTask task);
    Task DroppedAsync(BusinessTask task);
    Task FinishAsync(BusinessTask task, int rmsId);
    Task CancelledAsync(BusinessTask task);
}
