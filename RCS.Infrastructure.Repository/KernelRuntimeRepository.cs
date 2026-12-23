using AutoMapper;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 调度内核运行态仓库（site_runtime / tick_epoch / vehicle_runtime / route / route_step / vehicle_intent / lease / kernel_operation）
    /// </summary>
    public class KernelRuntimeRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<KernelRuntimeRepository> logger
    ) : Domain.Kernel.Repositories.IKernelRuntimeRepository
    {
        public async Task<SiteRuntimeModel> GetSiteRuntimeForUpdateAsync(string siteId, bool holdLock = false)
        {
            var row = await database.From<site_runtime>()
                .Lock(holdLock ? Lock.UHoldLock : Lock.Ulock)
                .Where(s => s.site_id == siteId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<SiteRuntimeModel>(row.AsUtc());
        }

        public async Task InsertSiteRuntimeAsync(SiteRuntimeModel model)
        {
            logger.LogDebug("插入场地运行态 {SiteId}", model.site_id);
            await database.From<site_runtime>()
                .Add(mapper.Map<site_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateSiteRuntimeAsync(SiteRuntimeModel model)
        {
            await database.From<site_runtime>()
                .Update(mapper.Map<site_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdatePausedAsync(string siteId, bool paused, string reason)
        {
            await database.From<site_runtime>()
                .Where(s => s.site_id == siteId)
                .Update(new { paused, pause_reason = reason })
                .ConfigureAwait(false);
        }

        public async Task UpdateActiveEpochAsync(string siteId, long epochId)
        {
            await database.From<site_runtime>()
                .Where(s => s.site_id == siteId)
                .Update(new { active_epoch_id = epochId })
                .ConfigureAwait(false);
        }

        public async Task CloseOpenEpochsAsync(string siteId, DateTime endedAtUtc)
        {
            await database.From<tick_epoch>()
                .Where(e => e.site_id == siteId && e.ended_at_utc == null)
                .Update(new { ended_at_utc = endedAtUtc })
                .ConfigureAwait(false);
        }

        public async Task<long> InsertTickEpochAsync(TickEpochModel model)
        {
            var id = await database.From<tick_epoch>().Add(mapper.Map<tick_epoch>(model)).ConfigureAwait(false);
            return Convert.ToInt64(id);
        }

        public async Task DeleteOrphanRoutesAsync(string siteId)
        {
            var vehicles = await database.From<vehicle_runtime>()
                .Lock(Lock.Ulock)
                .Where(v => v.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in vehicles)
            {
                if (!string.IsNullOrEmpty(v.current_route_id)) keep.Add(v.current_route_id);
                if (!string.IsNullOrEmpty(v.residual_route_id)) keep.Add(v.residual_route_id);
            }

            var routes = await database.From<route>()
                .Where(r => r.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            var orphans = routes
                .Select(r => r.route_id)
                .Where(id => !string.IsNullOrEmpty(id) && !keep.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (orphans.Count == 0) return;

            await database.From<route_step>()
                .Where(st => st.site_id == siteId && orphans.Contains(st.route_id))
                .Delete()
                .ConfigureAwait(false);
            await database.From<route>()
                .Where(r => r.site_id == siteId && orphans.Contains(r.route_id))
                .Delete()
                .ConfigureAwait(false);
        }

        public async Task<VehicleRuntimeModel> GetVehicleForUpdateAsync(string siteId, int rmsId)
        {
            var row = await database.From<vehicle_runtime>()
                .Lock(Lock.Ulock)
                .Where(v => v.site_id == siteId && v.rms_id == rmsId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<VehicleRuntimeModel>(row.AsUtc());
        }

        public async Task<VehicleRuntimeModel> GetVehicleAsync(string siteId, int rmsId)
        {
            var row = await database.From<vehicle_runtime>()
                .Where(v => v.site_id == siteId && v.rms_id == rmsId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<VehicleRuntimeModel>(row.AsUtc());
        }

        public async Task InsertVehicleAsync(VehicleRuntimeModel model)
        {
            await database.From<vehicle_runtime>()
                .Add(mapper.Map<vehicle_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateVehicleAsync(VehicleRuntimeModel model)
        {
            await database.From<vehicle_runtime>()
                .Update(mapper.Map<vehicle_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task<bool> RouteExistsForUpdateAsync(string siteId, string routeId)
        {
            var row = await database.From<route>()
                .Lock(Lock.UHoldLock)
                .Where(r => r.site_id == siteId && r.route_id == routeId)
                .Single()
                .ConfigureAwait(false);
            return row != null;
        }

        public async Task InsertRouteAsync(RouteModel route, IReadOnlyList<RouteStepModel> steps)
        {
            await database.From<route>().Add(mapper.Map<route>(route)).ConfigureAwait(false);
            if (steps.Count > 0)
            {
                await database.From<route_step>().AddRange(mapper.Map<List<route_step>>(steps)).ConfigureAwait(false);
            }
        }

        public async Task<VehicleIntentModel> GetActiveIntentForUpdateAsync(string siteId, int rmsId, string intentKind)
        {
            var row = await database.From<vehicle_intent>()
                .Lock(Lock.Ulock)
                .Where(i => i.site_id == siteId && i.rms_id == rmsId && i.intent_kind == intentKind && i.state == "Active")
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<VehicleIntentModel>(row.AsUtc());
        }

        public async Task UpdateIntentStateAsync(Guid intentId, string toState, long newVersion, DateTime updatedAtUtc)
        {
            await database.From<vehicle_intent>()
                .Where(i => i.intent_id == intentId)
                .Update(new { state = toState, version = newVersion, updated_at_utc = updatedAtUtc })
                .ConfigureAwait(false);
        }

        public async Task InsertIntentAsync(VehicleIntentModel model)
        {
            await database.From<vehicle_intent>()
                .Add(mapper.Map<vehicle_intent>(model))
                .ConfigureAwait(false);
        }

        public async Task DeleteUnreferencedRoutesAsync(string siteId, IReadOnlyList<string> candidateRouteIds)
        {
            if (candidateRouteIds.Count == 0) return;

            var vehicles = await database.From<vehicle_runtime>()
                .Lock(Lock.Ulock)
                .Where(v => v.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in vehicles)
            {
                if (!string.IsNullOrEmpty(v.current_route_id)) used.Add(v.current_route_id);
                if (!string.IsNullOrEmpty(v.residual_route_id)) used.Add(v.residual_route_id);
            }

            var drop = candidateRouteIds
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.Ordinal)
                .Where(id => !used.Contains(id))
                .ToList();
            if (drop.Count == 0) return;

            await database.From<route_step>()
                .Where(st => st.site_id == siteId && drop.Contains(st.route_id))
                .Delete()
                .ConfigureAwait(false);
            await database.From<route>()
                .Where(r => r.site_id == siteId && drop.Contains(r.route_id))
                .Delete()
                .ConfigureAwait(false);
        }

        public async Task<KernelOperationModel> GetOperationAsync(string siteId, Guid operationId)
        {
            var row = await database.From<kernel_operation>()
                .Where(o => o.site_id == siteId && o.operation_id == operationId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<KernelOperationModel>(row.AsUtc());
        }

        public async Task InsertOperationAsync(KernelOperationModel model)
        {
            await database.From<kernel_operation>()
                .Add(mapper.Map<kernel_operation>(model))
                .ConfigureAwait(false);
        }

        public async Task<LeaseModel> GetLeaseForUpdateAsync(Guid leaseId)
        {
            var row = await database.From<lease>()
                .Lock(Lock.Ulock)
                .Where(l => l.lease_id == leaseId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<LeaseModel>(row.AsUtc());
        }

        public async Task InsertLeaseAsync(LeaseModel model)
        {
            await database.From<lease>()
                .Add(mapper.Map<lease>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateLeaseAsync(LeaseModel model)
        {
            await database.From<lease>()
                .Update(
                    mapper.Map<lease>(model),
                    nameof(lease.site_id),
                    nameof(lease.build_id),
                    nameof(lease.layer),
                    nameof(lease.resource_kind),
                    nameof(lease.resource_id),
                    nameof(lease.acquired_at_utc),
                    nameof(lease.release_op_id))
                .ConfigureAwait(false);
        }

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IKernelRuntimeRepository.DeleteFinishedAsync 方法
         * 结束后的行不会再变，先不加锁挑出一批；删之前先锁场地行，和内核写库（CheckFence）同一个顺序，只排队、不死锁。
         */
        public async Task<int> DeleteFinishedAsync(string siteId, DateTime beforeUtc, int batch)
        {
            var operations = (await database.From<kernel_operation>()
                .Lock(Lock.NoLock)
                .Where(o => o.site_id == siteId && o.at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).Select(o => o.operation_id).ToList();
            var intents = (await database.From<vehicle_intent>()
                .Lock(Lock.NoLock)
                .Where(i => i.site_id == siteId && i.state != "Active" && i.updated_at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).Select(i => i.intent_id).ToList();
            byte released = (byte)LeaseStatus.Released;
            var leases = (await database.From<lease>()
                .Lock(Lock.NoLock)
                .Where(l => l.site_id == siteId && l.status == released && l.updated_at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).Select(l => l.lease_id).ToList();
            int most = Math.Max(operations.Count, Math.Max(intents.Count, leases.Count));
            if (most == 0) return 0;

            await GetSiteRuntimeForUpdateAsync(siteId).ConfigureAwait(false);
            if (operations.Count > 0)
                await database.From<kernel_operation>().Where(o => o.site_id == siteId && operations.Contains(o.operation_id)).Delete().ConfigureAwait(false);
            if (intents.Count > 0)
                await database.From<vehicle_intent>().Where(i => intents.Contains(i.intent_id) && i.state != "Active").Delete().ConfigureAwait(false);
            if (leases.Count > 0)
                await database.From<lease>().Where(l => leases.Contains(l.lease_id) && l.status == released).Delete().ConfigureAwait(false);
            return most;
        }

        // shk：【P0-A】移动请求账本 + 认领关闭 fence
        public async Task<bool> UpsertMoveRequestAsync(MoveRequestModel model)
        {
            string site = model.site_id;
            string id = model.request_id;
            var cur = await database.From<move_request>()
                .Lock(Lock.UHoldLock)
                .Where(m => m.site_id == site && m.request_id == id)
                .Single()
                .ConfigureAwait(false);
            if (cur == null)
            {
                await database.From<move_request>()
                    .Add(mapper.Map<move_request>(model))
                    .ConfigureAwait(false);
                return true;
            }
            if (cur.version >= model.version) return false;   // 版本单调：库里不小于入参 = 晚到的旧写，不写
            await database.From<move_request>()
                .Update(mapper.Map<move_request>(model))
                .ConfigureAwait(false);
            return true;
        }

        public async Task InsertClaimFenceIfAbsentAsync(ClaimFenceModel model)
        {
            string site = model.site_id;
            string job = model.job_id;
            long claim = model.claim_version;
            var cur = await database.From<claim_fence>()
                .Lock(Lock.UHoldLock)
                .Where(f => f.site_id == site && f.job_id == job && f.claim_version == claim)
                .Single()
                .ConfigureAwait(false);
            if (cur != null) return;
            await database.From<claim_fence>()
                .Add(mapper.Map<claim_fence>(model))
                .ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<ClaimFenceModel>> GetClaimFencesAsync(string siteId)
        {
            var rows = await database.From<claim_fence>()
                .Lock(Lock.Slock)
                .Where(f => f.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<ClaimFenceModel>>(rows);
        }

        public async Task<IReadOnlyList<MoveRequestModel>> GetOpenMoveRequestsAsync(string siteId)
        {
            // 还在执行的，加上认领没有关闭的。内核恢复时据此判断，不加 NoLock
            var ids = (await database.From<move_request, claim_fence>()
                .Join(Join.Left, (m, f) => m.site_id == f.site_id && m.job_id == f.job_id && m.claim_version == f.claim_version)
                .Where((m, f) => m.site_id == siteId && (m.state == "Admitted" || (m.job_id != null && f.job_id == null)))
                .Select((m, f) => new { m.request_id })
                .ConfigureAwait(false)).Select(r => (string)r.request_id).ToList();
            var rows = new List<move_request>();
            foreach (var part in ids.Chunk(1000))
            {
                rows.AddRange(await database.From<move_request>()
                    .Where(m => m.site_id == siteId && part.Contains(m.request_id))
                    .Select()
                    .ConfigureAwait(false));
            }
            return mapper.Map<List<MoveRequestModel>>(rows);
        }

        public Task<long> NextRouteSeqAsync()
        {
            return database.NextSequenceAsync("kernel_route_seq");
        }

        public Task<long> NextRouteSeqRangeAsync(int count)
        {
            return database.NextSequenceRangeAsync("kernel_route_seq", count);
        }

        public async Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId)
        {
            var vehicles = (await database.From<vehicle_runtime>()
                .Lock(Lock.Slock)
                .Where(v => v.site_id == siteId)
                .OrderBy(v => v.rms_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false)).ToList();

            var intents = (await database.From<vehicle_intent>()
                .Lock(Lock.Slock)
                .Where(i => i.site_id == siteId && i.state == "Active")
                .Select()
                .ConfigureAwait(false)).ToList();

            byte releasedByte = (byte)LeaseStatus.Released;
            var leases = (await database.From<lease>()
                .Lock(Lock.Slock)
                .Where(l => l.site_id == siteId && l.status != releasedByte)
                .Select()
                .ConfigureAwait(false)).ToList();

            var routeIdSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in vehicles)
            {
                if (!string.IsNullOrEmpty(v.current_route_id)) routeIdSet.Add(v.current_route_id);
                if (!string.IsNullOrEmpty(v.residual_route_id)) routeIdSet.Add(v.residual_route_id);
            }

            List<route> routes;
            List<route_step> steps;
            var routeIds = routeIdSet.ToList();
            if (routeIds.Count > 0)
            {
                routes = (await database.From<route>()
                    .Lock(Lock.Slock)
                    .Where(r => r.site_id == siteId && routeIds.Contains(r.route_id))
                    .Select()
                    .ConfigureAwait(false)).ToList();

                steps = (await database.From<route_step>()
                    .Lock(Lock.Slock)
                    .Where(st => st.site_id == siteId && routeIds.Contains(st.route_id))
                    .OrderBy(st => st.step, Order.Ascending)
                    .Select()
                    .ConfigureAwait(false)).ToList();
            }
            else
            {
                routes = [];
                steps = [];
            }

            return new KernelRawSnapshotData(
                mapper.Map<List<VehicleRuntimeModel>>(vehicles.AsUtc()),
                mapper.Map<List<RouteModel>>(routes.AsUtc()),
                mapper.Map<List<RouteStepModel>>(steps.AsUtc()),
                mapper.Map<List<VehicleIntentModel>>(intents.AsUtc()),
                mapper.Map<List<LeaseModel>>(leases.AsUtc()));
        }
    }
}
