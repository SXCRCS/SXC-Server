#nullable enable
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.Repositories
{
    /// <summary>
    /// 表示场地地图仓库
    /// </summary>
    public interface ISiteMapRepository
    {
        /// <summary>
        /// 获取 WCS_CELL 全部货位（地图发布源数据，不按 is_delete 过滤）
        /// </summary>
        Task<List<KernelWcsCellModel>> GetActiveSourceCellsAsync();

        /// <summary>
        /// 获取 WCS_CELL 中当前有货（cell_status == 1）的格码
        /// </summary>
        Task<List<string>> GetLoadedCellCodesAsync();

        /// <summary>
        /// 获取 sys_dict_data 全部字典项
        /// </summary>
        Task<List<KernelDictModel>> GetAllDictItemsAsync();

        /// <summary>
        /// 获取 T_DEVICE_MAIN 中的提升机设备（DEVICE_TYPE = Elevator）
        /// </summary>
        Task<List<KernelLiftDeviceModel>> GetLiftDevicesAsync();

        /// <summary>
        /// 按设备号取 T_DEVICE_MAIN 的设备（设备号 + 参数；提升机层间线格要读 conveyor{层} 设备的 pickCoordinate / dropCoordinate）
        /// </summary>
        Task<List<KernelLiftDeviceModel>> GetDevicesAsync(IReadOnlyCollection<string> ids);

        /// <summary>
        /// 获取最近一次发布的场地配置并加更新锁（发布时防并发）
        /// </summary>
        /// <param name="siteId">场地号</param>
        Task<SiteConfigModel?> GetLatestConfigForUpdateAsync(string siteId);

        /// <summary>
        /// 获取场地配置
        /// </summary>
        /// <param name="siteId">场地号</param>
        /// <param name="buildId">构建号，为空取最新</param>
        Task<SiteConfigModel?> GetConfigAsync(string siteId, long? buildId = null);

        /// <summary>
        /// 写入一次地图发布的全部静态定义
        /// </summary>
        /// <param name="config">场地配置</param>
        /// <param name="cells">格</param>
        /// <param name="lanes">巷道</param>
        /// <param name="laneCells">巷道格</param>
        /// <param name="resources">资源定义</param>
        Task SavePublicationAsync(
            SiteConfigModel config,
            IReadOnlyList<SiteCellModel> cells,
            IReadOnlyList<SiteLaneModel> lanes,
            IReadOnlyList<SiteLaneCellModel> laneCells,
            IReadOnlyList<SiteResourceModel> resources);

        /// <summary>
        /// 删掉本场地其他构建的地图，只留 keepBuildId 这一份
        /// </summary>
        Task DeleteOtherBuildsAsync(string siteId, long keepBuildId);

        /// <summary>
        /// 获取指定构建的格
        /// </summary>
        Task<List<SiteCellModel>> GetCellsByBuildAsync(string siteId, long buildId);

        /// <summary>
        /// 获取指定构建的巷道
        /// </summary>
        Task<List<SiteLaneModel>> GetLanesByBuildAsync(string siteId, long buildId);

        /// <summary>
        /// 获取指定构建的巷道格
        /// </summary>
        Task<List<SiteLaneCellModel>> GetLaneCellsByBuildAsync(string siteId, long buildId);

        /// <summary>
        /// 获取指定构建的资源定义
        /// </summary>
        Task<List<SiteResourceModel>> GetResourcesByBuildAsync(string siteId, long buildId);
    }
}
