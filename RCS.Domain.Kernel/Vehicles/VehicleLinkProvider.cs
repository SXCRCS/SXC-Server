using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Vehicles;

/// <summary>
/// shk：车辆链路提供者：按设备配置建好 IVehicleLink（未打开），交给内核启动组装；作用逻辑：内核领域不引用 Domain.Device
/// shk：（Domain.Device 已引用内核，反向会循环引用），由 Domain.Device 实现并在其 DependencyInjection 注册（Galaxis = GalaxisVehicleLinkProvider）【迁移方案§2.3.12 E-1 / E-Q4】
/// </summary>
public interface IVehicleLinkProvider {
    /// <summary>shk：加载设备、建链路（生产实现只管下行，TCP 连接归原程序）；OpenAsync 由组装方最后调用（生产实现只确认连接在监听，测试链路在此打开）</summary>
    Task<VehicleLinkSession> CreateAsync(CancellationToken ct = default);
}

/// <summary>
/// shk：提升机换层提供者（2026-12-18 换层重构，替换 ILiftPortProvider）：按内核提升机清单建换层服务 ILiftService 与换层指令组台账 ILiftTaskLog，交给内核启动组装；内核领域不引用 Domain.Device，
/// shk：由基础设施连接层实现（提升机服务 LiftService + T_DEVICE_TASK）并在其 DependencyInjection 注册
/// </summary>
public interface ILiftServiceProvider {
    /// <summary>shk：没有一台配了设备号的提升机时返回 null（含换层段的路线报 LiftUnavailable、内核不允许换层）</summary>
    Task<LiftBinding?> CreateAsync(IReadOnlyList<Models.LiftOptions> lifts, CancellationToken ct = default);
}

/// <summary>shk：换层服务与换层指令组台账</summary>
public sealed record LiftBinding(ILiftService Service, ILiftTaskLog Log);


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
