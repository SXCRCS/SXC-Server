namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// shk：需要地图几何的存储（库里按 (层, 本层格号) 存、内核用全局格号，换算要地图）；作用逻辑：启动组装在地图发布后、内核恢复前统一绑定，
/// shk：领域层不必认识具体仓储类（KernelRepository、DeviceTaskRepository 在 Infrastructure.Repository 实现本接口）【迁移方案§2.3.12 E-1 / §2.3.10 M-2】
/// </summary>
public interface IMapBoundStore {
    /// <summary>shk：绑定当前发布的地图与版本号（build_id / config_version 随写入落库）</summary>
    void BindMap(SiteMap map, long buildId, long configVersion);
}
