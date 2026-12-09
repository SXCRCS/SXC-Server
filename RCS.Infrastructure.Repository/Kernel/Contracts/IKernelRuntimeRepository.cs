#nullable enable
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>
/// 调度内核运行态持久化仓储接口（对应 site_runtime / tick_epoch / vehicle_runtime / route / route_step / vehicle_intent / lease / kernel_operation）
/// </summary>
public interface IKernelRuntimeRepository
{
    Task<site_runtime?> GetSiteRuntimeForUpdateAsync(string siteId, bool holdLock = false);
    Task InsertSiteRuntimeAsync(site_runtime model);
    Task UpdateSiteRuntimeAsync(site_runtime model);
    Task UpdateActiveEpochAsync(string siteId, long epochId);
    Task CloseOpenEpochsAsync(string siteId, DateTime endedAtUtc);
    Task<long> InsertTickEpochAsync(tick_epoch model);
    Task DeleteOrphanRoutesAsync(string siteId);

    Task<vehicle_runtime?> GetVehicleForUpdateAsync(string siteId, int rmsId);
    Task<vehicle_runtime?> GetVehicleAsync(string siteId, int rmsId);
    Task InsertVehicleAsync(vehicle_runtime model);
    Task UpdateVehicleAsync(vehicle_runtime model);

    Task<bool> RouteExistsForUpdateAsync(string siteId, string routeId);
    Task InsertRouteAsync(route route, IReadOnlyList<route_step> steps);

    Task<vehicle_intent?> GetActiveIntentForUpdateAsync(string siteId, int rmsId, string intentKind);
    Task UpdateIntentStateAsync(Guid intentId, string toState, long newVersion, DateTime updatedAtUtc);
    Task InsertIntentAsync(vehicle_intent model);

    Task DeleteUnreferencedRoutesAsync(string siteId, IReadOnlyList<string> candidateRouteIds);

    Task<kernel_operation?> GetOperationAsync(string siteId, Guid operationId);
    Task InsertOperationAsync(kernel_operation model);

    Task<lease?> GetLeaseForUpdateAsync(Guid leaseId);
    Task InsertLeaseAsync(lease model);
    Task UpdateLeaseAsync(lease model);

    Task<long> NextRouteSeqAsync();
    Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId);
}
