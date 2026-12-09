namespace Kean.Domain.Kernel.Repositories;

/// <summary>内核车况投影持久化仓储接口（对应 rms_vehicles / WCS_CELL 锁格 / vehicle_occupancy）</summary>
public interface IKernelProjectionRepository
{
    Task<ProjectionWriteResult> SaveProjectionBatchAsync(ProjectionBatch batch, IReadOnlyList<VehicleOccupancyRowModel> occupancyRows);
}
