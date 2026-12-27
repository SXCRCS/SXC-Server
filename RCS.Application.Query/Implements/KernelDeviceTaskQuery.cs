using AutoMapper;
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
    /// 四向车设备指令只读查询。device_task 只留执行中的，已结束的定时迁入 device_task_his：
    /// 按作业 / 路线查两张表都读；不带作业和路线时 history 为 false 只读实时表、为 true 只读历史表、不传则两张表都读。
    /// device_task 只记 route_id：
    /// 进行中的路线在 route 表里（带 job_id、build_id）；路线结束后 route 会被清掉，
    /// 此时由 move_request.current_route_id 找回作业和下发时的地图版本。都找不到的（如充电、自恢复等服务路线）按站点当前地图翻译格码。
    /// </summary>
    public sealed class KernelDeviceTaskQuery(IDefaultDb database, IMapper mapper) : IKernelDeviceTaskQuery
    {
        private sealed record Owner(string JobId, long Build);

        public async Task<IEnumerable<KernelDeviceTaskView>> GetAsync(string siteId, string jobId, string routeId, int? rmsId, bool? history, int limit)
        {
            // 新数据每一段都记了作业号；升级前的只能经路线找
            var routesOfJob = string.IsNullOrWhiteSpace(jobId) ? new List<string>() : await RoutesOf(jobId);
            bool both = history == null || !string.IsNullOrWhiteSpace(jobId) || !string.IsNullOrWhiteSpace(routeId);
            var frames = new List<device_task>();
            if (both || history == false) frames.AddRange(await LiveOf(siteId, jobId, routesOfJob, routeId, rmsId, limit));
            if (both || history == true) frames.AddRange(mapper.Map<List<device_task>>(await ArchivedOf(siteId, jobId, routesOfJob, routeId, rmsId, limit)));
            // 先读实时表再读历史表，两次读之间刚好被归档的行会读到两次，按 task_id 去重
            frames = frames
                .DistinctBy(x => x.task_id)
                .OrderByDescending(x => x.created_at_utc)
                .ThenByDescending(x => x.task_id)
                .Take(limit)
                .ToList();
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
            var tickets = await new KernelJobTicketReadModel(database).ReadAsync(frames.Select(JobOf));

            return frames.Select(f =>
            {
                var owner = OwnerOf(f);
                var job = JobOf(f);
                var ticket = job != null ? tickets.GetValueOrDefault(job) : null;
                var map = owner == null ? null : maps[(f.site_id, owner.Build)];
                return new KernelDeviceTaskView
                {
                    TaskId = f.task_id.ToString(CultureInfo.InvariantCulture),
                    RmsId = f.rms_id,
                    JobId = job,
                    TaskNo = ticket?.TaskNo.ToString(CultureInfo.InvariantCulture),
                    Barcode = ticket?.PalletBarcode,
                    RouteId = f.route_id,
                    Seq = f.seq,
                    Kind = f.kind,
                    State = f.state,
                    Active = f.active,
                    FromStep = f.from_step,
                    ToStep = f.to_step,
                    FromCell = map?.Code(f.from_layer, f.from_cell_idx),
                    ToCell = map?.Code(f.to_layer, f.to_cell_idx),
                    Axis = f.axis,
                    WireCommandId = f.wire_command_id,
                    CreatedAtUtc = DateTime.SpecifyKind(f.created_at_utc, DateTimeKind.Utc),
                    StartedAtUtc = f.started_at_utc.HasValue ? DateTime.SpecifyKind(f.started_at_utc.Value, DateTimeKind.Utc) : null,
                    Seconds = f.finished_at_utc.HasValue ? (int)(f.finished_at_utc.Value - (f.started_at_utc ?? f.created_at_utc)).TotalSeconds : null,
                    FinishedAtUtc = f.finished_at_utc.HasValue ? DateTime.SpecifyKind(f.finished_at_utc.Value, DateTimeKind.Utc) : null,
                };
            }).ToList();
        }

        /// <summary>实时表 device_task（执行中 + 刚结束、尚未归档的）</summary>
        private async Task<IEnumerable<device_task>> LiveOf(string siteId, string jobId, List<string> routesOfJob, string routeId, int? rmsId, int limit)
        {
            var schema = database.From<device_task>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                var jobs = JobsOf(jobId);
                schema = routesOfJob.Count == 0
                    ? schema.Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs))
                    : schema.Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs) || routesOfJob.Contains(x.route_id));
            }
            if (!string.IsNullOrWhiteSpace(routeId)) schema = schema.Where(x => x.route_id == routeId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            return await schema
                .OrderBy(x => x.active, Order.Descending) // 未结束的优先，不被刚结束的挤出条数上限
                .OrderBy(x => x.created_at_utc, Order.Descending)
                .OrderBy(x => x.task_id, Order.Descending)
                .Take(limit)
                .Select();
        }

        /// <summary>历史表 device_task_his（已结束并归档的），过滤条件与实时表相同</summary>
        private async Task<IEnumerable<device_task_his>> ArchivedOf(string siteId, string jobId, List<string> routesOfJob, string routeId, int? rmsId, int limit)
        {
            var schema = database.From<device_task_his>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (!string.IsNullOrWhiteSpace(jobId))
            {
                var jobs = JobsOf(jobId);
                schema = routesOfJob.Count == 0
                    ? schema.Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs))
                    : schema.Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs) || routesOfJob.Contains(x.route_id));
            }
            if (!string.IsNullOrWhiteSpace(routeId)) schema = schema.Where(x => x.route_id == routeId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            return await schema
                .OrderBy(x => x.created_at_utc, Order.Descending)
                .OrderBy(x => x.task_id, Order.Descending)
                .Take(limit)
                .Select();
        }

        /// <summary>业务作业号是 RMS-任务号-主键，只输 RMS-任务号 也能查到：用过这个任务号的单都列出来</summary>
        private static string JobsOf(string jobId) => jobId + "-";

        private async Task<List<string>> RoutesOf(string jobId)
        {
            var jobs = JobsOf(jobId);
            var live = await database.From<route>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs)).Select();
            var requested = await database.From<move_request>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs)).Select();
            var archived = await database.From<move_request_his>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.job_id == jobId || x.job_id.StartsWith(jobs)).Select();
            return live.Select(x => x.route_id).Concat(requested.Concat(archived).Select(x => x.current_route_id).Where(x => x != null)).Distinct().ToList();
        }

        private async Task<Dictionary<(string Site, string RouteId), Owner>> OwnersOf(List<string> routeIds)
        {
            var owners = new Dictionary<(string, string), Owner>();
            var requested = await database.From<move_request>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => routeIds.Contains(x.current_route_id)).Select();
            var archived = await database.From<move_request_his>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => routeIds.Contains(x.current_route_id)).Select();
            foreach (var r in requested.Concat(archived))
                owners[(r.site_id, r.current_route_id)] = new Owner(r.job_id, r.expected_build_id);
            foreach (var r in await database.From<route>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => routeIds.Contains(x.route_id)).Select())
                owners[(r.site_id, r.route_id)] = new Owner(r.job_id, r.build_id);
            return owners;
        }
    }
}
