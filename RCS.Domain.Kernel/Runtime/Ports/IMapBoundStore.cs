using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 需要绑定地图几何与版本的存储端口
/// shk：按会话绑定：存储按 Scoped 注册，每次启动内核开一个新作用域，取到只属于本会话的实例（地图、版本、写权令牌、拍号换算、缓存各自独立）；
/// shk：作用逻辑：内核重启后旧会话迟到的写仍拿它自己的令牌，被库里的新令牌围栏拒绝，不会借用新会话的绑定【TCP车辆链路补齐方案 T7】
/// </summary>
public interface IMapBoundStore
{
    /// <summary>shk：绑定本会话的地图与版本，只能绑一次【TCP车辆链路补齐方案 T7】</summary>
    void Bind(SiteMap map, long buildId, long configVersion);
}
