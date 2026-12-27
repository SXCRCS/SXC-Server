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
    /// 调度内核运行态持久化仓储接口（对应 site_runtime / tick_epoch / vehicle_runtime / route / route_step / vehicle_intent / lease）
    /// </summary>
    public interface IKernelRuntimeRepository
    {
        /// <summary>这个工作单元里之后每条 SQL 最多跑多少秒</summary>
        void SetCommandTimeout(int seconds);
        /// <summary>读场地行：平时用共享锁（核对写权令牌，互不等）；forUpdate = 独占（接管写权）</summary>
        Task<SiteRuntimeModel?> GetSiteRuntimeAsync(string siteId, bool forUpdate = false);
        Task InsertSiteRuntimeAsync(SiteRuntimeModel model);
        Task UpdateSiteRuntimeAsync(SiteRuntimeModel model);
        /// <summary>记下人工暂停派车，重启后据此保持</summary>
        Task UpdatePausedAsync(string siteId, bool paused, string? reason);
        Task UpdateActiveEpochAsync(string siteId, long epochId);
        Task CloseOpenEpochsAsync(string siteId, DateTime endedAtUtc);
        Task<long> InsertTickEpochAsync(TickEpochModel model);
        Task DeleteOrphanRoutesAsync(string siteId);
        /// <summary>换了地图、格号对不上了：清掉按旧格号存的运行记录（车、路线、意图、占用、避让统计）；作业、设备任务、行走请求进历史，没做完的记成已取消；业务单和旧作业解开</summary>
        Task ClearForNewMapAsync(string siteId);

        Task<bool> VehicleExistsAsync(string siteId, int rmsId);
        Task InsertVehicleAsync(VehicleRuntimeModel model);
        /// <summary>库里的版本更旧才更新，返回更新了没有；false = 库里没有这台车，或者版本已经够新</summary>
        Task<bool> TryUpdateVehicleAsync(VehicleRuntimeModel model);

        Task<bool> RouteExistsAsync(string siteId, string routeId);
        Task InsertRouteAsync(RouteModel route, IReadOnlyList<RouteStepModel> steps);

        Task<VehicleIntentModel?> GetActiveIntentAsync(string siteId, int rmsId, string intentKind);
        Task UpdateIntentStateAsync(Guid intentId, string toState, long newVersion, DateTime updatedAtUtc);
        Task InsertIntentAsync(VehicleIntentModel model);

        Task DeleteRoutesAsync(string siteId, List<string> ids);

        Task<LeaseModel?> GetLeaseForUpdateAsync(Guid leaseId);
        Task InsertLeaseAsync(LeaseModel model);
        Task UpdateLeaseAsync(LeaseModel model);
        /// <summary>永久删除 beforeUtc 之前的操作回执（kernel_operation，2026-12-25 起不再写，只清旧的）、已结束的行走意图、已释放的资源占用（每张表一次最多 batch 条），返回删得最多的那张表的条数</summary>
        Task<int> DeleteFinishedAsync(string siteId, DateTime beforeUtc, int batch);
        /// <summary>永久删除一张历史表里 before（本地时间）之前结束的记录，一次最多 batch 条，返回删了几条；没结束的不删</summary>
        Task<int> DeleteHistoryAsync(HistoryTable table, string siteId, DateTime before, int batch);

        // 移动请求账本 + 认领关闭 fence
        /// <summary>按版本单调写账本行：库里没有则插入；库里 version 小于入参才覆盖；返回是否写入</summary>
        Task<bool> UpsertMoveRequestAsync(MoveRequestModel model);
        /// <summary>插入认领关闭 fence，已存在忽略（幂等）</summary>
        Task InsertClaimFenceIfAbsentAsync(ClaimFenceModel model);
        /// <summary>读本场地全部认领关闭 fence</summary>
        Task<IReadOnlyList<ClaimFenceModel>> GetClaimFencesAsync(string siteId);
        /// <summary>读尚需保留的账本行：state = Admitted，或认领（job_id + claim_version）没有对应 fence</summary>
        Task<IReadOnlyList<MoveRequestModel>> GetOpenMoveRequestsAsync(string siteId);

        Task<long> NextRouteSeqRangeAsync(int count);
        Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId);
    }
}
