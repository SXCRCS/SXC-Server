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
    Task ClearAsync();
}
