using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 四向车物理动作帧只读查询。device_task 只记 route_id：
    /// 进行中的路线在 route 表里（带 job_id、build_id）；路线结束后 route 会被清掉，
    /// 此时由 move_request.current_route_id 找回作业和下发时的地图版本。都找不到的（如充电、自恢复等服务路线）按站点当前地图翻译格码。
    /// </summary>
    public sealed class KernelDeviceTaskQuery(IDefaultDb database) : IKernelDeviceTaskQuery
    {
        private sealed record Owner(string JobId, long Build);

        public async Task<IEnumerable<KernelDeviceTaskView>> GetAsync(string siteId, string jobId, string routeId, int? rmsId, int limit)
        {
            var schema = database.From<device_task>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                var routesOfJob = await RoutesOf(jobId);
                // 新数据每一段都记了作业号；升级前的只能经路线找
                schema = routesOfJob.Count == 0
                    ? schema.Where(x => x.job_id == jobId)
                    : schema.Where(x => x.job_id == jobId || routesOfJob.Contains(x.route_id));
            }
            if (!string.IsNullOrWhiteSpace(routeId)) schema = schema.Where(x => x.route_id == routeId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            var frames = (await schema
                .OrderBy(x => x.created_at_utc, Order.Descending)
                .OrderBy(x => x.task_id, Order.Descending)
                .Take(limit)
                .Select()).ToList();
            if (frames.Count == 0) return [];

            var cells = new KernelCellCodeReader(database);
            var owners = await OwnersOf(frames.Select(x => x.route_id).Distinct().ToList());
            var builds = new Dictionary<string, long?>();
            foreach (var site in frames.Select(f => f.site_id).Distinct())
                builds[site] = await cells.CurrentBuildAsync(site);
            Owner OwnerOf(device_task f) => owners.TryGetValue((f.site_id, f.route_id), out var owner) ? owner
                : builds[f.site_id] is long current ? new Owner(null, current) : null;

            var maps = new Dictionary<(string Site, long Build), CellCodeMap>();
            foreach (var group in frames.Where(f => OwnerOf(f) != null).GroupBy(f => (Site: f.site_id, OwnerOf(f).Build)))
            {
                maps[group.Key] = await cells.LoadAsync(group.Key.Site, group.Key.Build,
                    group.SelectMany(f => new[] { (f.from_layer, f.from_cell_idx), (f.to_layer, f.to_cell_idx) }));
            }

            string JobOf(device_task f) => f.job_id ?? OwnerOf(f)?.JobId;
            var tasks = await TasksOf(frames.Select(JobOf).Where(x => x != null).Distinct().ToList());

            return frames.Select(f =>
            {
                var owner = OwnerOf(f);
                var job = JobOf(f);
                var task = job != null && tasks.TryGetValue(job, out var found) ? found : default;
                var map = owner == null ? null : maps[(f.site_id, owner.Build)];
                return new KernelDeviceTaskView
                {
                    TaskId = f.task_id.ToString(CultureInfo.InvariantCulture),
                    RmsId = f.rms_id,
                    JobId = job,
                    TaskNo = task.TaskNo,
                    Barcode = task.Barcode,
                    RouteId = f.route_id,
                    Seq = f.seq,
                    Kind = f.kind,
                    State = f.state,
                    Active = f.active,
                    FromStep = f.from_step,
                    ToStep = f.to_step,
                    FromCell = map?.Code(f.from_layer, f.from_cell_idx),
                    ToCell = map?.Code(f.to_layer, f.to_cell_idx),
                    WireCommandId = f.wire_command_id,
                    CreatedAtUtc = DateTime.SpecifyKind(f.created_at_utc, DateTimeKind.Utc),
                    StartedAtUtc = f.started_at_utc.HasValue ? DateTime.SpecifyKind(f.started_at_utc.Value, DateTimeKind.Utc) : null,
                    Seconds = f.finished_at_utc.HasValue ? (int)(f.finished_at_utc.Value - (f.started_at_utc ?? f.created_at_utc)).TotalSeconds : null,
                    FinishedAtUtc = f.finished_at_utc.HasValue ? DateTime.SpecifyKind(f.finished_at_utc.Value, DateTimeKind.Utc) : null,
                };
            }).ToList();
        }

        /// <summary>作业对应的车任务号与条码：执行中的在 rms_tasks，完成的在 rms_tasks_his</summary>
        private async Task<Dictionary<string, (string TaskNo, string Barcode)>> TasksOf(List<string> jobs)
        {
            var tasks = new Dictionary<string, (string, string)>();
            if (jobs.Count == 0) return tasks;
            foreach (var t in await database.From<rms_tasks_his>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => jobs.Contains(x.job_id)).Select())
                tasks[t.job_id] = (t.Task_no.ToString(CultureInfo.InvariantCulture), t.pallet_barcode);
            foreach (var t in await database.From<rms_tasks>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => jobs.Contains(x.job_id)).Select())
                tasks[t.job_id] = (t.Task_no.ToString(CultureInfo.InvariantCulture), t.pallet_barcode);
            return tasks;
        }

        private async Task<List<string>> RoutesOf(string jobId)
        {
            var live = await database.From<route>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.job_id == jobId).Select();
            var requested = await database.From<move_request>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.job_id == jobId).Select();
            return live.Select(x => x.route_id).Concat(requested.Select(x => x.current_route_id).Where(x => x != null)).Distinct().ToList();
        }

        private async Task<Dictionary<(string Site, string RouteId), Owner>> OwnersOf(List<string> routeIds)
        {
            var owners = new Dictionary<(string, string), Owner>();
            foreach (var r in await database.From<move_request>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => routeIds.Contains(x.current_route_id)).Select())
                owners[(r.site_id, r.current_route_id)] = new Owner(r.job_id, r.expected_build_id);
            foreach (var r in await database.From<route>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => routeIds.Contains(x.route_id)).Select())
                owners[(r.site_id, r.route_id)] = new Owner(r.job_id, r.build_id);
            return owners;
        }
    }
}
