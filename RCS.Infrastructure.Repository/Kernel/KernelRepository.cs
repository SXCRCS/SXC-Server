#nullable enable
using AutoMapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// 调度内核运行态持久化仓储（对应 site_runtime / tick_epoch / vehicle_runtime / route / route_step / vehicle_intent / lease / kernel_operation）
    /// </summary>
    public sealed class KernelRepository(IMapper mapper, IDefaultDb database, KernelOptions options) : IKernelRuntimeRepository
    {
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);

        private IDefaultDb Db()
        {
            database.CommandTimeout = _timeoutSec;
            return database;
        }

        public async Task<SiteRuntimeModel?> GetSiteRuntimeForUpdateAsync(string siteId, bool holdLock = false)
        {
            var row = await Db().From<site_runtime>()
                .Lock(holdLock ? Lock.UHoldLock : Lock.Ulock)
                .Where(s => s.site_id == siteId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<SiteRuntimeModel?>(row);
        }

        public async Task InsertSiteRuntimeAsync(SiteRuntimeModel model)
        {
            await Db().From<site_runtime>()
                .Add(mapper.Map<site_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateSiteRuntimeAsync(SiteRuntimeModel model)
        {
            await Db().From<site_runtime>()
                .Update(mapper.Map<site_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateActiveEpochAsync(string siteId, long epochId)
        {
            await Db().From<site_runtime>()
                .Where(s => s.site_id == siteId)
                .Update(new { active_epoch_id = epochId })
                .ConfigureAwait(false);
        }

        public async Task CloseOpenEpochsAsync(string siteId, DateTime endedAtUtc)
        {
            await Db().From<tick_epoch>()
                .Where(e => e.site_id == siteId && e.ended_at_utc == null)
                .Update(new { ended_at_utc = endedAtUtc })
                .ConfigureAwait(false);
        }

        public async Task<long> InsertTickEpochAsync(TickEpochModel model)
        {
            var entity = mapper.Map<tick_epoch>(model);
            var id = await Db().From<tick_epoch>().Add(entity).ConfigureAwait(false);
            return Convert.ToInt64(id);
        }

        public async Task DeleteOrphanRoutesAsync(string siteId)
        {
            var db = Db();
            var vehicles = await db.From<vehicle_runtime>()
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

            var routes = await db.From<route>()
                .Where(r => r.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            var orphans = routes
                .Select(r => r.route_id)
                .Where(id => !string.IsNullOrEmpty(id) && !keep.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (orphans.Count == 0) return;

            await db.From<route_step>()
                .Where(st => st.site_id == siteId && orphans.Contains(st.route_id))
                .Delete()
                .ConfigureAwait(false);
            await db.From<route>()
                .Where(r => r.site_id == siteId && orphans.Contains(r.route_id))
                .Delete()
                .ConfigureAwait(false);
        }

        public async Task<VehicleRuntimeRowModel?> GetVehicleForUpdateAsync(string siteId, int rmsId)
        {
            var row = await Db().From<vehicle_runtime>()
                .Lock(Lock.Ulock)
                .Where(v => v.site_id == siteId && v.rms_id == rmsId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<VehicleRuntimeRowModel?>(row);
        }

        public async Task<VehicleRuntimeRowModel?> GetVehicleAsync(string siteId, int rmsId)
        {
            var row = await Db().From<vehicle_runtime>()
                .Where(v => v.site_id == siteId && v.rms_id == rmsId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<VehicleRuntimeRowModel?>(row);
        }

        public async Task InsertVehicleAsync(VehicleRuntimeRowModel model)
        {
            await Db().From<vehicle_runtime>()
                .Add(mapper.Map<vehicle_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateVehicleAsync(VehicleRuntimeRowModel model)
        {
            await Db().From<vehicle_runtime>()
                .Update(mapper.Map<vehicle_runtime>(model))
                .ConfigureAwait(false);
        }

        public async Task<bool> RouteExistsForUpdateAsync(string siteId, string routeId)
        {
            var row = await Db().From<route>()
                .Lock(Lock.UHoldLock)
                .Where(r => r.site_id == siteId && r.route_id == routeId)
                .Single()
                .ConfigureAwait(false);
            return row != null;
        }

        public async Task InsertRouteAsync(RouteRowModel route, IReadOnlyList<RouteStepRowModel> steps)
        {
            var db = Db();
            await db.From<route>().Add(mapper.Map<route>(route)).ConfigureAwait(false);
            if (steps.Count > 0)
            {
                await db.From<route_step>().AddRange(mapper.Map<List<route_step>>(steps)).ConfigureAwait(false);
            }
        }

        public async Task<VehicleIntentRowModel?> GetActiveIntentForUpdateAsync(string siteId, int rmsId, string intentKind)
        {
            var row = await Db().From<vehicle_intent>()
                .Lock(Lock.Ulock)
                .Where(i => i.site_id == siteId && i.rms_id == rmsId && i.intent_kind == intentKind && i.state == "Active")
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<VehicleIntentRowModel?>(row);
        }

        public async Task UpdateIntentStateAsync(Guid intentId, string toState, long newVersion, DateTime updatedAtUtc)
        {
            await Db().From<vehicle_intent>()
                .Where(i => i.intent_id == intentId)
                .Update(new { state = toState, version = newVersion, updated_at_utc = updatedAtUtc })
                .ConfigureAwait(false);
        }

        public async Task InsertIntentAsync(VehicleIntentRowModel model)
        {
            await Db().From<vehicle_intent>()
                .Add(mapper.Map<vehicle_intent>(model))
                .ConfigureAwait(false);
        }

        public async Task DeleteUnreferencedRoutesAsync(string siteId, IReadOnlyList<string> candidateRouteIds)
        {
            if (candidateRouteIds.Count == 0) return;

            var db = Db();
            var vehicles = await db.From<vehicle_runtime>()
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

            await db.From<route_step>()
                .Where(st => st.site_id == siteId && drop.Contains(st.route_id))
                .Delete()
                .ConfigureAwait(false);
            await db.From<route>()
                .Where(r => r.site_id == siteId && drop.Contains(r.route_id))
                .Delete()
                .ConfigureAwait(false);
        }

        public async Task<KernelOperationRowModel?> GetOperationAsync(string siteId, Guid operationId)
        {
            var row = await Db().From<kernel_operation>()
                .Where(o => o.site_id == siteId && o.operation_id == operationId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<KernelOperationRowModel?>(row);
        }

        public async Task InsertOperationAsync(KernelOperationRowModel model)
        {
            await Db().From<kernel_operation>()
                .Add(mapper.Map<kernel_operation>(model))
                .ConfigureAwait(false);
        }

        public async Task<LeaseRowModel?> GetLeaseForUpdateAsync(Guid leaseId)
        {
            var row = await Db().From<lease>()
                .Lock(Lock.Ulock)
                .Where(l => l.lease_id == leaseId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<LeaseRowModel?>(row);
        }

        public async Task InsertLeaseAsync(LeaseRowModel model)
        {
            await Db().From<lease>()
                .Add(mapper.Map<lease>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateLeaseAsync(LeaseRowModel model)
        {
            await Db().From<lease>()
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

        public Task<long> NextRouteSeqAsync()
        {
            return Db().NextSequenceAsync("kernel_route_seq");
        }

        public async Task<KernelRawSnapshotData> LoadRawSnapshotAsync(string siteId)
        {
            var db = Db();
            var vehicles = (await db.From<vehicle_runtime>()
                .Lock(Lock.Slock)
                .Where(v => v.site_id == siteId)
                .OrderBy(v => v.rms_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false)).ToList();

            var intents = (await db.From<vehicle_intent>()
                .Lock(Lock.Slock)
                .Where(i => i.site_id == siteId && i.state == "Active")
                .Select()
                .ConfigureAwait(false)).ToList();

            byte releasedByte = (byte)LeaseStatus.Released;
            var leases = (await db.From<lease>()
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
                routes = (await db.From<route>()
                    .Lock(Lock.Slock)
                    .Where(r => r.site_id == siteId && routeIds.Contains(r.route_id))
                    .Select()
                    .ConfigureAwait(false)).ToList();

                steps = (await db.From<route_step>()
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
                mapper.Map<List<VehicleRuntimeRowModel>>(vehicles),
                mapper.Map<List<RouteRowModel>>(routes),
                mapper.Map<List<RouteStepRowModel>>(steps),
                mapper.Map<List<VehicleIntentRowModel>>(intents),
                mapper.Map<List<LeaseRowModel>>(leases));
        }
    }
}
