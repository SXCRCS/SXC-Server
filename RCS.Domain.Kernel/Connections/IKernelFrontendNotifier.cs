using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Connections;

/// <summary>
/// 前端监控推送端口（由设备连接层实现，隔离 ISocketConnection，避免 Domain.Kernel 反向依赖 Domain.Device）
/// </summary>
public interface IKernelFrontendNotifier
{
    /// <summary>广播货位载货状态</summary>
    Task BroadcastCellLoadedAsync(string cellCode, int loaded);

    /// <summary>广播车辆实时状态</summary>
    Task BroadcastVehicleStateAsync(int rmsId, int loaded, string state, int error, int instruction);
}
