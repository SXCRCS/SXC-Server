using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Repositories
{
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

        Task<VehicleRuntimeModel?> GetVehicleForUpdateAsync(string siteId, int rmsId);
        Task<VehicleRuntimeModel?> GetVehicleAsync(string siteId, int rmsId);
        Task InsertVehicleAsync(VehicleRuntimeModel model);
        Task UpdateVehicleAsync(VehicleRuntimeModel model);

        Task<bool> RouteExistsForUpdateAsync(string siteId, string routeId);
        Task InsertRouteAsync(RouteModel route, IReadOnlyList<RouteStepModel> steps);

        Task<VehicleIntentModel?> GetActiveIntentForUpdateAsync(string siteId, int rmsId, string intentKind);
        Task UpdateIntentStateAsync(Guid intentId, string toState, long newVersion, DateTime updatedAtUtc);
        Task InsertIntentAsync(VehicleIntentModel model);

        Task DeleteUnreferencedRoutesAsync(string siteId, IReadOnlyList<string> candidateRouteIds);

        Task<KernelOperationModel?> GetOperationAsync(string siteId, Guid operationId);
        Task InsertOperationAsync(KernelOperationModel model);

        Task<LeaseModel?> GetLeaseForUpdateAsync(Guid leaseId);
        Task InsertLeaseAsync(LeaseModel model);
        Task UpdateLeaseAsync(LeaseModel model);

        Task<long> NextRouteSeqAsync();
        Task<long> NextRouteSeqRangeAsync(int count);
        Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId);
    }
}
