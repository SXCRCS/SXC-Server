namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// shk：一台内核车的投影（按旧表语义换算好的值）：CellCode = 格码（WCS_CELL.cell_code）；Layer = 层号；Battery = 遥测电量（null = 还没收到，不覆盖旧值）；
/// shk：RmsStatus 旧语义（空闲 1 / 作业 2 / 故障、维护、离线 30）；TaskNo = 车载任务号（Galaxis）；HandStatus（维护 0 / 其余 1）；FrontState = 推前端的 state（Idle / Running / Charging / Error / Offline）；
/// shk：Occupied = 执行期占用格（层, 本层格号）与格码，SourceRef = 占用来源（路线号，无路线为 pose）【迁移方案§2.3.12 E-4】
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

/// <summary>
/// shk：一批投影：WriteCellLocks / WriteOccupancy 只在 Active 为真（Shadow 只写 rms_vehicles，E-Q8）；SourceVersion = 内核快照版本【迁移方案§2.3.12 E-4】
/// </summary>
public sealed record ProjectionBatch(string SiteId, long BuildId, long SourceVersion, bool WriteCellLocks, bool WriteOccupancy, IReadOnlyList<VehicleProjection> Vehicles);

/// <summary>shk：一批投影的写入结果：rms_vehicles 里没有行的车号（不新建，只告警）、锁格被非内核车占着而没写上的格数【迁移方案§2.3.12 E-4】</summary>
public sealed record ProjectionWriteResult(IReadOnlyList<int> MissingVehicles, int LockConflicts);

/// <summary>
/// shk：投影输出端口（实现在 Infrastructure.Repository）：把内核车况写回旧表（rms_vehicles、WCS_CELL.run_status_rms、vehicle_occupancy）并按旧格式推前端；
/// shk：作用逻辑：投影是派生数据，失败只告警、下一批重写，不影响内核；内核领域不引用旧仓储 / 前端连接【迁移方案§2.3.12 E-4】
/// </summary>
public interface IKernelProjectionSink
{
    /// <summary>shk：写一批（一个事务；推前端在提交之后）；失败抛出，由调用方下一批重试</summary>
    Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch);
}
