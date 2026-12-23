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
        /// <summary>记下人工暂停派车，重启后据此保持</summary>
        Task UpdatePausedAsync(string siteId, bool paused, string? reason);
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
        /// <summary>永久删除 beforeUtc 之前的写库回执、已结束的行走意图、已释放的资源占用（每张表一次最多 batch 条），返回删得最多的那张表的条数</summary>
        Task<int> DeleteFinishedAsync(string siteId, DateTime beforeUtc, int batch);

        // shk：【P0-A】移动请求账本 + 认领关闭 fence
        /// <summary>按版本单调写账本行：库里没有则插入；库里 version 小于入参才覆盖；返回是否写入</summary>
        Task<bool> UpsertMoveRequestAsync(MoveRequestModel model);
        /// <summary>插入认领关闭 fence，已存在忽略（幂等）</summary>
        Task InsertClaimFenceIfAbsentAsync(ClaimFenceModel model);
        /// <summary>读本场地全部认领关闭 fence</summary>
        Task<IReadOnlyList<ClaimFenceModel>> GetClaimFencesAsync(string siteId);
        /// <summary>读尚需保留的账本行：state = Admitted，或认领（job_id + claim_version）没有对应 fence</summary>
        Task<IReadOnlyList<MoveRequestModel>> GetOpenMoveRequestsAsync(string siteId);

        Task<long> NextRouteSeqAsync();
        Task<long> NextRouteSeqRangeAsync(int count);
        Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId);
    }
}
