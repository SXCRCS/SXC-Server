namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// 场地地图持久化仓储接口（仅暴露纯数据读写契约，返回领域模型）
/// </summary>
public interface ISiteMapRepository
{
    Task<List<KernelWcsCellModel>> GetActiveSourceCellsAsync();
    Task<List<KernelDictModel>> GetAllDictItemsAsync();
    Task<SiteConfigModel?> GetLatestConfigForUpdateAsync(string siteId);
    Task<SiteConfigModel?> GetConfigAsync(string siteId, long? buildId = null);
    Task SavePublicationAsync(
        SiteConfigModel config,
        IReadOnlyList<SiteCellModel> cells,
        IReadOnlyList<SiteLaneModel> lanes,
        IReadOnlyList<SiteLaneCellModel> laneCells,
        IReadOnlyList<SiteResourceModel> resources);
    Task<List<SiteCellModel>> GetCellsByBuildAsync(string siteId, long buildId);
    Task<List<SiteLaneModel>> GetLanesByBuildAsync(string siteId, long buildId);
    Task<List<SiteLaneCellModel>> GetLaneCellsByBuildAsync(string siteId, long buildId);
    Task<List<SiteResourceModel>> GetResourcesByBuildAsync(string siteId, long buildId);
}
