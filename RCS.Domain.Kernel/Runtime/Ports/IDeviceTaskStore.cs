using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>设备任务运行期存储端口</summary>
public interface IDeviceTaskStore
{
    Task SaveAsync(DeviceTask task);
    Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId);
    Task<IReadOnlyList<DeviceTask>> LoadActiveAsync();
    /// <summary>作业最近下发过的设备指令（含已归档的），新的在前；判断取货、放货、行驶有没有做完只看它</summary>
    Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId);
    Task ClearAsync();
}
