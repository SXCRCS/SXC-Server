namespace Kean.Domain.Kernel.Vehicles;

/// <summary>
/// shk：车辆链路提供者：按设备配置建好 IVehicleLink（未打开），交给内核启动组装；作用逻辑：内核领域不引用 Domain.Device
/// shk：（Domain.Device 已引用内核，反向会循环引用），由 Domain.Device 实现并在其 DependencyInjection 注册（Galaxis = GalaxisVehicleLinkProvider）【迁移方案§2.3.12 E-1 / E-Q4】
/// </summary>
public interface IVehicleLinkProvider {
    /// <summary>shk：加载设备、建链路并接管连接回调；不打开端口（由组装方在网关订阅完链路事件后调 OpenAsync，避免首帧丢在无人订阅的窗口里）</summary>
    Task<VehicleLinkSession> CreateAsync(CancellationToken ct = default);
}

/// <summary>
/// shk：一次链路会话：链路 + 车号表 + 打开 / 关闭方法；作用逻辑：组装方只依赖这几个成员，协议与连接细节留在提供者里【迁移方案§2.3.12 E-1】
/// </summary>
public sealed class VehicleLinkSession {
    /// <summary>shk：车辆链路（按内核车号收发帧）</summary>
    public required IVehicleLink Link { get; init; }

    /// <summary>shk：链路里的车：内核车号 → 车载设备号（Galaxis 帧里的 deviceNo）；内核据此登记网关执行器、补齐 GalaxisOptions.DeviceNos</summary>
    public required IReadOnlyDictionary<int, int> DeviceNos { get; init; }

    /// <summary>shk：打开链路（如开 TCP 监听）</summary>
    public required Func<Task> OpenAsync { get; init; }

    /// <summary>shk：关闭链路（如关 TCP 监听、断开全部车）；可重复调用</summary>
    public required Func<Task> CloseAsync { get; init; }

    /// <summary>shk：链路是否在监听（状态查询用；不提供 = 未知，按 true 显示）【迁移方案§2.3.12 E-4 / E-3 遗留】</summary>
    public Func<bool>? IsListening { get; init; }
}
