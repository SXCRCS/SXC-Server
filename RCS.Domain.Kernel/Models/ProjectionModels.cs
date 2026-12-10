using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>
/// shk：一台内核车的投影（按旧表语义换算好的值）
/// </summary>
public sealed record VehicleProjection(
    int RmsId,
    string? CellCode,
    int Layer,
    int? Battery,
    bool Charging,
    int RmsStatus,
    int TaskNo,
    int HandStatus,
    bool Loaded,
    string FrontState,
    IReadOnlyList<(int Layer, int Local)> Occupied,
    IReadOnlyList<string> OccupiedCodes,
    string SourceRef);

/// <summary>shk：一批投影</summary>
public sealed record ProjectionBatch(string SiteId, long BuildId, long SourceVersion, bool WriteCellLocks, bool WriteOccupancy, IReadOnlyList<VehicleProjection> Vehicles);

/// <summary>shk：一批投影的写入结果</summary>
public sealed record ProjectionWriteResult(IReadOnlyList<int> MissingVehicles, int LockConflicts);

