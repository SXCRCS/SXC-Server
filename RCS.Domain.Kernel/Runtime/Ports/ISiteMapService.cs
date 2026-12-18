using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 场地地图领域服务端口（供 StartKernelCommandHandler 等使用：发布/校验/加载地图与字典）
/// </summary>
public interface ISiteMapService
{
    /// <summary>从业务库生成地图、校验并发布；校验不通过抛 InvalidOperationException</summary>
    Task<SitePublication> PublishAsync(SiteMapOptions options, string createdBy);

    /// <summary>加载已发布的地图（buildId 为空 = 最新版本）；没有发布过返回 null</summary>
    Task<SitePublication?> LoadAsync(long? buildId = null);

    /// <summary>读业务库格表的实测坐标（WCS_CELL.x_seer / y_seer，毫米），键为格码</summary>
    Task<IReadOnlyDictionary<string, CellSeer>> LoadSeerAsync() =>
        Task.FromResult<IReadOnlyDictionary<string, CellSeer>>(new Dictionary<string, CellSeer>());

    /// <summary>读旧字典（sys_dict_data）里指定键的当前值</summary>
    Task<IReadOnlyDictionary<string, string>> LoadDictAsync(IEnumerable<string> codes) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    /// <summary>读 T_DEVICE_MAIN 中的提升机设备（设备号 + 参数）</summary>
    /// <summary>shk：按设备号读 T_DEVICE_MAIN 的设备（设备号 + 参数）</summary>
    Task<IReadOnlyList<KernelLiftDeviceModel>> LoadDevicesAsync(IReadOnlyCollection<string> ids) =>
        Task.FromResult<IReadOnlyList<KernelLiftDeviceModel>>(Array.Empty<KernelLiftDeviceModel>());

    Task<IReadOnlyList<KernelLiftDeviceModel>> LoadLiftDevicesAsync() =>
        Task.FromResult<IReadOnlyList<KernelLiftDeviceModel>>(Array.Empty<KernelLiftDeviceModel>());

    /// <summary>读业务库 WCS_CELL 中当前有货（cell_status == 1）的格码列表</summary>
    Task<IReadOnlyList<string>> LoadLoadedCellsAsync() =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
}
