namespace Kean.Domain.Kernel.Runtime;

/// <summary>业务桥接端口（协调 rms_tasks / 货位 / WMS 同步 / 前端广播）</summary>
public interface IBusinessTaskPort
{
    Task<IReadOnlyList<BusinessTask>> ScanAsync();
    Task<bool> BindJobAsync(long taskNo, string jobId);
    Task UpdateProgressAsync(long taskNo, int status, int rmsId);
    /// <summary>【TCP车辆链路补齐方案 §6】业务任务首次开始执行：写开始时间并回告 WMS VehicleExecute（仅首次生效，幂等）</summary>
    Task StartedAsync(BusinessTask task);
    Task PickedUpAsync(BusinessTask task);
    Task DroppedAsync(BusinessTask task);
    Task FinishAsync(BusinessTask task, int rmsId);
    Task CancelledAsync(BusinessTask task);
}
