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

/// <summary>车辆占用投影行领域模型（映射 vehicle_occupancy）</summary>
public sealed class VehicleOccupancyRowModel
{
    public string SiteId { get; set; } = "";
    public long BuildId { get; set; }
    public int Layer { get; set; }
    public int CellIdx { get; set; }
    public int OwnerRms { get; set; }
    public string Source { get; set; } = "exec";
    public string SourceRef { get; set; } = "";
    public long SourceVersion { get; set; }
    public DateTime ProjectedAtUtc { get; set; }
}
