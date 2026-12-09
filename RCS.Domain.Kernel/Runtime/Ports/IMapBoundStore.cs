namespace Kean.Domain.Kernel.Runtime;

/// <summary>需要绑定地图几何与版本的存储端口</summary>
public interface IMapBoundStore
{
    void BindMap(SiteMap map, long buildId, long configVersion);
}
