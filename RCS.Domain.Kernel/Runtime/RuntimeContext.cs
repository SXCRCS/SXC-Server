using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Models;

namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 单写者循环共享基础设施上下文（聚合地图、配置、时钟、端口、车辆表、预约表、账本、拍号、IO 与日志）：
/// 统一注入各个 Runtime 领域服务，服务之间只单向依赖。
/// </summary>
internal sealed class RuntimeContext
{
    public required SiteMap Map { get; init; }
    public required KernelConfig Cfg { get; init; }
    public required IClock Clock { get; init; }
    public required IVehicleCommandPort Cmd { get; init; }
    public required IKernelStore Store { get; init; }
    public required Dictionary<string, IVehicleAdapter> Models { get; init; }
    public required Dictionary<int, VehicleRuntime> Vehicles { get; init; }
    public required ReservationTable Table { get; init; }
    public required ResourceCatalog Catalog { get; init; }
    public required ResourceLedger Ledger { get; init; }
    public required LaneIndex Lanes { get; init; }
    public required DistanceCache Dist { get; init; }
    public required PathPlanner Planner { get; init; }
    public required SiteState State { get; init; }
    public required SiteTicks Ticks { get; init; }
    public required KernelIo Io { get; init; }
    public required StoreQueue Saves { get; init; }
    public required KernelJournal Journal { get; init; }
    public required StepGuard Guard { get; init; }
    public required List<PermitPush> Pushes { get; init; }
    public required EvasionConfig EvasionCfg { get; init; }
    public required IReadOnlySet<int> KeyCells { get; init; }
    public required SpotMap Spots { get; init; }
    public required LiftZone Lifts { get; init; }
}
