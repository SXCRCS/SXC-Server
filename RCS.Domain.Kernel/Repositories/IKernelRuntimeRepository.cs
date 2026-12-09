namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// 调度内核运行态持久化仓储接口（对应 site_runtime / tick_epoch / vehicle_runtime / route / route_step / vehicle_intent / lease / kernel_operation）
/// </summary>
public interface IKernelRuntimeRepository
{
    Task<SiteRuntimeModel?> GetSiteRuntimeForUpdateAsync(string siteId, bool holdLock = false);
    Task InsertSiteRuntimeAsync(SiteRuntimeModel model);
    Task UpdateSiteRuntimeAsync(SiteRuntimeModel model);
    Task UpdateActiveEpochAsync(string siteId, long epochId);
    Task CloseOpenEpochsAsync(string siteId, DateTime endedAtUtc);
    Task<long> InsertTickEpochAsync(TickEpochModel model);
    Task DeleteOrphanRoutesAsync(string siteId);

    Task<VehicleRuntimeRowModel?> GetVehicleForUpdateAsync(string siteId, int rmsId);
    Task<VehicleRuntimeRowModel?> GetVehicleAsync(string siteId, int rmsId);
    Task InsertVehicleAsync(VehicleRuntimeRowModel model);
    Task UpdateVehicleAsync(VehicleRuntimeRowModel model);

    Task<bool> RouteExistsForUpdateAsync(string siteId, string routeId);
    Task InsertRouteAsync(RouteRowModel route, IReadOnlyList<RouteStepRowModel> steps);

    Task<VehicleIntentRowModel?> GetActiveIntentForUpdateAsync(string siteId, int rmsId, string intentKind);
    Task UpdateIntentStateAsync(Guid intentId, string toState, long newVersion, DateTime updatedAtUtc);
    Task InsertIntentAsync(VehicleIntentRowModel model);

    Task DeleteUnreferencedRoutesAsync(string siteId, IReadOnlyList<string> candidateRouteIds);

    Task<KernelOperationRowModel?> GetOperationAsync(string siteId, Guid operationId);
    Task InsertOperationAsync(KernelOperationRowModel model);

    Task<LeaseRowModel?> GetLeaseForUpdateAsync(Guid leaseId);
    Task InsertLeaseAsync(LeaseRowModel model);
    Task UpdateLeaseAsync(LeaseRowModel model);

    Task<long> NextRouteSeqAsync();
    Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId);
}
