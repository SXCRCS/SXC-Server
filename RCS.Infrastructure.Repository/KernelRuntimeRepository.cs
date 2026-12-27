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
using System.Reflection;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 调度内核运行态仓库（site_runtime / tick_epoch / vehicle_runtime / route / route_step / vehicle_intent / lease）
    /// </summary>
    public class KernelRuntimeRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<KernelRuntimeRepository> logger
    ) : Domain.Kernel.Repositories.IKernelRuntimeRepository
    {
        // 之后每条 SQL 最多跑这么多秒，到点报错、事务回滚，锁随之放开
        public void SetCommandTimeout(int seconds) => database.CommandTimeout = seconds;

        // 平时写库只核对写权令牌，用共享锁，各台车互不等；接管写权时才独占，等在途的写都结束
        public async Task<SiteRuntimeModel> GetSiteRuntimeAsync(string siteId, bool forUpdate = false)
        {
            var row = await database.From<site_runtime>()
                .Lock(forUpdate ? Lock.UHoldLock : Lock.Slock)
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
            // 锁住车辆行，删路线期间不会又被引用（只在接管写权时做）
            var used = RoutesOf(await database.From<vehicle_runtime>()
                .Lock(Lock.Ulock)
                .Where(v => v.site_id == siteId)
                .Select()
                .ConfigureAwait(false));
            var routes = await database.From<route>()
                .Where(r => r.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            var orphans = routes
                .Select(r => r.route_id)
                .Where(id => !string.IsNullOrEmpty(id) && !used.Contains(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            await DeleteRoutesAsync(siteId, orphans).ConfigureAwait(false);
        }

        public async Task ClearForNewMapAsync(string siteId)
        {
            // 作业要留在历史表里：同一张业务单重新入池时，认领版本从历史接着往上加，不会和以前的设备任务对上号
            var jobs = (await database.From<kernel_job>().Where(j => j.site_id == siteId).Select().ConfigureAwait(false)).ToList();
            if (jobs.Count > 0)
            {
                await database.From<kernel_job_his>().AddRange(mapper.Map<List<kernel_job_his>>(jobs)).ConfigureAwait(false);
                await database.From<kernel_job>().Where(j => j.site_id == siteId).Delete().ConfigureAwait(false);
            }
            await database.From<device_task>().Where(t => t.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<move_request>().Where(m => m.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<claim_fence>().Where(f => f.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<lease>().Where(l => l.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<vehicle_intent>().Where(i => i.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<route_step>().Where(s => s.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<route>().Where(r => r.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<vehicle_occupancy>().Where(o => o.site_id == siteId).Delete().ConfigureAwait(false);
            await database.From<evasion_stat>().Where(e => e.site_id == siteId).Delete().ConfigureAwait(false);
            int vehicles = await database.From<vehicle_runtime>().Where(v => v.site_id == siteId).Delete().ConfigureAwait(false);
            logger.LogInformation("换了地图，旧格号的运行记录已清：车 {Vehicles} 台，作业 {Jobs} 个迁入历史", vehicles, jobs.Count);
        }

        private static HashSet<string> RoutesOf(IEnumerable<vehicle_runtime> vehicles) =>
            vehicles.SelectMany(v => new[] { v.current_route_id, v.residual_route_id }).Where(id => !string.IsNullOrEmpty(id)).ToHashSet(StringComparer.Ordinal);

        public async Task DeleteRoutesAsync(string siteId, List<string> ids)
        {
            foreach (string id in ids)   // 一条一条删，只锁自己的行；一次删一批，表小时会整表扫、等别的车的锁
            {
                await database.From<route_step>().Where(st => st.site_id == siteId && st.route_id == id).Delete().ConfigureAwait(false);
                await database.From<route>().Where(r => r.site_id == siteId && r.route_id == id).Delete().ConfigureAwait(false);
            }
        }

        public async Task<bool> VehicleExistsAsync(string siteId, int rmsId)
        {
            return await database.From<vehicle_runtime>()
                .Where(v => v.site_id == siteId && v.rms_id == rmsId)
                .Single()
                .ConfigureAwait(false) != null;
        }

        public async Task InsertVehicleAsync(VehicleRuntimeModel model)
        {
            await database.From<vehicle_runtime>()
                .Add(mapper.Map<vehicle_runtime>(model))
                .ConfigureAwait(false);
        }

        private static readonly PropertyInfo[] VehicleColumns = typeof(vehicle_runtime).GetProperties().Where(p => p.GetCustomAttribute<IdentifierAttribute>() == null).ToArray();

        public async Task<bool> TryUpdateVehicleAsync(VehicleRuntimeModel model)
        {
            var row = mapper.Map<vehicle_runtime>(model);
            string site = row.site_id;
            int rms = row.rms_id;
            long version = row.version;
            var values = new Parameters();   // 按实体更新会把前面的 Where 丢掉，条件更新只能传参数
            foreach (var column in VehicleColumns) values.Add(column.Name, column.GetValue(row));
            return await database.From<vehicle_runtime>()
                .Where(v => v.site_id == site && v.rms_id == rms && v.version < version)
                .Update(values)
                .ConfigureAwait(false) == 1;
        }

        public async Task<bool> RouteExistsAsync(string siteId, string routeId)
        {
            var row = await database.From<route>()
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

        // 查找时可能扫过别的车的行：写库时要放在最前面读，先写了再读，两台车会互相等
        public async Task<VehicleIntentModel> GetActiveIntentAsync(string siteId, int rmsId, string intentKind)
        {
            var row = await database.From<vehicle_intent>()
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

        /// <summary>
        /// 结束后的行不会再变，先把三张表的都挑出来，再按主键删；不锁场地行，内核写库不用等它。
        /// </summary>
        public async Task<int> DeleteFinishedAsync(string siteId, DateTime beforeUtc, int batch)
        {
            var operations = (await database.From<kernel_operation>()
                .Where(o => o.site_id == siteId && o.at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).Select(o => o.operation_id).ToList();
            var intents = (await database.From<vehicle_intent>()
                .Where(i => i.site_id == siteId && i.state != "Active" && i.updated_at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).Select(i => i.intent_id).ToList();
            byte released = (byte)LeaseStatus.Released;
            var leases = (await database.From<lease>()
                .Where(l => l.site_id == siteId && l.status == released && l.updated_at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).Select(l => l.lease_id).ToList();
            int most = Math.Max(operations.Count, Math.Max(intents.Count, leases.Count));
            if (most == 0) return 0;

            if (operations.Count > 0)
                await database.From<kernel_operation>().Where(o => o.site_id == siteId && operations.Contains(o.operation_id)).Delete().ConfigureAwait(false);
            if (intents.Count > 0)
                await database.From<vehicle_intent>().Where(i => intents.Contains(i.intent_id) && i.state != "Active").Delete().ConfigureAwait(false);
            if (leases.Count > 0)
                await database.From<lease>().Where(l => leases.Contains(l.lease_id) && l.status == released).Delete().ConfigureAwait(false);
            return most;
        }

        /// <summary>
        /// 挑出一批，再按主键删，不挡归档。作业、行走请求、消息按最后更新时间算，审计按发生时间，设备任务按创建时间（只有这一列有索引）。
        /// </summary>
        public async Task<int> DeleteHistoryAsync(KernelHistory table, string siteId, DateTime beforeUtc, int batch)
        {
            switch (table)
            {
                case KernelHistory.Audit:
                    var audits = (await database.From<kernel_audit_his>()
                        .Where(a => a.site_id == siteId && a.at_utc < beforeUtc)
                        .Take(batch).Select(a => new { a.audit_id }).ConfigureAwait(false)).Select(a => (Guid)a.audit_id).ToList();
                    return audits.Count == 0 ? 0 : await database.From<kernel_audit_his>().Where(a => audits.Contains(a.audit_id)).Delete().ConfigureAwait(false);
                case KernelHistory.Outbox:
                    var messages = (await database.From<outbox_msg_his>()
                        .Where(o => o.site_id == siteId && o.updated_at_utc < beforeUtc)
                        .Take(batch).Select(o => new { o.outbox_id }).ConfigureAwait(false)).Select(o => (Guid)o.outbox_id).ToList();
                    return messages.Count == 0 ? 0 : await database.From<outbox_msg_his>().Where(o => messages.Contains(o.outbox_id)).Delete().ConfigureAwait(false);
                case KernelHistory.DeviceTask:
                    var tasks = (await database.From<device_task_his>()
                        .Where(t => t.site_id == siteId && t.created_at_utc < beforeUtc)
                        .Take(batch).Select(t => new { t.task_id }).ConfigureAwait(false)).Select(t => (long)t.task_id).ToList();
                    return tasks.Count == 0 ? 0 : await database.From<device_task_his>().Where(t => tasks.Contains(t.task_id)).Delete().ConfigureAwait(false);
                case KernelHistory.MoveRequest:
                    var moves = (await database.From<move_request_his>()
                        .Where(m => m.site_id == siteId && m.updated_at_utc < beforeUtc)
                        .Take(batch).Select(m => new { m.request_id }).ConfigureAwait(false)).Select(m => (string)m.request_id).ToList();
                    return moves.Count == 0 ? 0 : await database.From<move_request_his>().Where(m => m.site_id == siteId && moves.Contains(m.request_id)).Delete().ConfigureAwait(false);
                case KernelHistory.Job:
                    var jobs = (await database.From<kernel_job_his>()
                        .Where(j => j.site_id == siteId && j.updated_at_utc < beforeUtc)
                        .Take(batch).Select(j => new { j.job_id }).ConfigureAwait(false)).Select(j => (string)j.job_id).Distinct().ToList();
                    // 任务号会再用：同一个作业号近期的那几行不删
                    return jobs.Count == 0 ? 0 : await database.From<kernel_job_his>().Where(j => j.site_id == siteId && jobs.Contains(j.job_id) && j.updated_at_utc < beforeUtc).Delete().ConfigureAwait(false);
                default:
                    throw new ArgumentOutOfRangeException(nameof(table), table, null);
            }
        }

        /// <summary>写行走请求；库里的版本不小于这次的（晚到的旧写）就不写，返回是否写了</summary>
        public async Task<bool> UpsertMoveRequestAsync(MoveRequestModel model)
        {
            string site = model.site_id;
            string id = model.request_id;
            var cur = await database.From<move_request>()
                .Lock(Lock.Ulock)   // 不锁空档，别的车插新请求不用等；同一请求的写在内核里排队，不会重复插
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
            if (cur.version >= model.version) return false;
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
                .Lock(Lock.Ulock)   // 同上，不锁空档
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

            List<route> routes = [];
            List<route_step> steps = [];
            var routeIds = RoutesOf(vehicles).ToList();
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

            return new KernelRawSnapshotData(
                mapper.Map<List<VehicleRuntimeModel>>(vehicles.AsUtc()),
                mapper.Map<List<RouteModel>>(routes.AsUtc()),
                mapper.Map<List<RouteStepModel>>(steps.AsUtc()),
                mapper.Map<List<VehicleIntentModel>>(intents.AsUtc()),
                mapper.Map<List<LeaseModel>>(leases.AsUtc()));
        }
    }
}
