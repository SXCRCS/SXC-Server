namespace Kean.Domain.Kernel.Repositories;

/// <summary>设备任务持久化仓储接口（对应 device_task）</summary>
public interface IDeviceTaskRepository
{
    Task<int?> GetRouteStepLayerAsync(string siteId, string routeId, int step);
    Task<DeviceTaskRowModel?> GetForUpdateAsync(long taskId);
    Task<long> NextWireCommandSeqAsync();
    Task InsertAsync(DeviceTaskRowModel model);
    Task UpdateAsync(DeviceTaskRowModel model);
    Task<List<DeviceTaskRowModel>> GetByVehicleAsync(string siteId, int rmsId);
    Task<List<DeviceTaskRowModel>> GetActiveAsync(string siteId);
    Task ClearBySiteAsync(string siteId);
}
