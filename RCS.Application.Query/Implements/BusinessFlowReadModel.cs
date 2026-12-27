#nullable enable
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 控制单 → 设备段 → 作业 → 移动请求 → 路线，逐层查出来在内存里拼成行。
// 实时优先读 T_DEVICE_TASK，完成后回退读 business_flow_segment，并关联 business_flow_trace 补齐入库 PLC 扫码时间。
internal sealed class BusinessFlowReadModel(IWmsDb wms, IDefaultDb database)
{
    internal const int DeviceLimit = 12;
    internal const int MoveLimit = 4;

    private sealed record Order(int Id, int? Kind, int? State, string? Wh1, string? Point1, string? Wh2, string? Point2, string? Barcode,
        string? ManageId, string? MaterialName, string? ErrorText, DateTime? Began, DateTime? Ended, int Archive)
    {
        internal bool Done => State == 900 || (State == 999 && Ended != null);
    }

    private sealed record Segment(int OrderId, int DeviceId, int Ord, string? TaskType, int Number, string? State, string? Error, string? StartDevice, string? EndDevice, string? StartCell, string? EndCell,
        DateTime? TaskTime, DateTime? StartTime, DateTime? EndTime, string? SavedJobId, int FromSnapshot);

    private static Order Live(IO_CONTROL c) => new(c.CONTROL_ID, c.CONTROL_TASK_TYPE, c.CONTROL_STATUS, c.START_WAREHOUSE_CODE, c.START_DEVICE_CODE,
        c.END_WAREHOUSE_CODE, c.END_DEVICE_CODE, c.STOCK_BARCODE, c.MANAGE_ID, c.MATERIALNAME, c.ERROR_TEXT, c.CONTROL_BEGIN_TIME, c.CONTROL_END_TIME, 0);

    private static Order Archived(IO_CONTROL_HIS c) => new(c.CONTROL_ID, c.CONTROL_TASK_TYPE, c.CONTROL_STATUS, c.START_WAREHOUSE_CODE, c.START_DEVICE_CODE,
        c.END_WAREHOUSE_CODE, c.END_DEVICE_CODE, c.STOCK_BARCODE, c.MANAGE_ID, c.MATERIALNAME, c.ERROR_TEXT,
        QueryHelper.ParseTime(c.CONTROL_BEGIN_TIME), QueryHelper.ParseTime(c.CONTROL_END_TIME), 1);

    /// <summary>最近窗口（监控页需关注面板）：先实时单，不够再补最近的历史单。实时表里没做完的全读；做完的 WMS 不清会越攒越多，只取最近要显示的几条</summary>
    internal async Task<IReadOnlyList<TraceRow>> ReadRecentAsync(string site, int limit, CancellationToken stop)
    {
        var open = await wms.From<IO_CONTROL>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.CONTROL_STATUS == null || (c.CONTROL_STATUS != 900 && (c.CONTROL_STATUS != 999 || c.CONTROL_END_TIME == null)))
            .Select().ConfigureAwait(false);
        var done = await wms.From<IO_CONTROL>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.CONTROL_STATUS == 900 || (c.CONTROL_STATUS == 999 && c.CONTROL_END_TIME != null))
            .OrderBy(c => c.CONTROL_END_TIME, Infrastructure.Database.Order.Descending)
            .Take(limit)
            .Select().ConfigureAwait(false);
        var live = open.Concat(done).DistinctBy(c => c.CONTROL_ID).Select(Live).ToList();   // 两次查询之间刚做完的会两边都有
        var history = new List<IO_CONTROL_HIS>();
        if (live.Count < limit)
        {
            history.AddRange(await database.From<IO_CONTROL_HIS>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(h => h.INTERFACE2 == null || h.INTERFACE2 != "2")
                .OrderBy(h => h.CONTROL_END_TIME, Infrastructure.Database.Order.Descending)
                .Take(limit + live.Count)
                .Select().ConfigureAwait(false));
        }
        return await ReadAsync(site, Page(live, history, limit), stop).ConfigureAwait(false);
    }

    /// <summary>指定控制单号（业务单据页当前页）</summary>
    internal async Task<IReadOnlyList<TraceRow>> ReadSelectedAsync(string site, IReadOnlyCollection<int> controlIds, CancellationToken stop)
    {
        var ids = controlIds.ToArray();
        var live = (await wms.From<IO_CONTROL>().Lock(Infrastructure.Database.Lock.NoLock).Where(c => ids.Contains(c.CONTROL_ID)).Select().ConfigureAwait(false)).Select(Live).ToList();
        var history = await database.From<IO_CONTROL_HIS>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(h => ids.Contains(h.CONTROL_ID) && (h.INTERFACE2 == null || h.INTERFACE2 != "2"))
            .Select().ConfigureAwait(false);
        return await ReadAsync(site, Page(live, history, ids.Length), stop).ConfigureAwait(false);
    }

    // 单子还在实时表里的以实时表为准；顺序：实时在前、没做完的在前、时间近的在前
    private static List<Order> Page(List<Order> live, IEnumerable<IO_CONTROL_HIS> history, int limit)
    {
        var ids = live.Select(c => c.Id).ToHashSet();
        return live.Concat(history.Where(h => !ids.Contains(h.CONTROL_ID)).Select(Archived))
            .OrderBy(c => c.Archive).ThenBy(c => c.Done).ThenByDescending(c => c.Ended ?? c.Began).ThenByDescending(c => c.Id)
            .Take(limit).ToList();
    }

    private async Task<List<Segment>> SegmentsAsync(List<Order> page)
    {
        var liveIds = page.Where(p => p.Archive == 0).Select(p => p.Id).ToArray();
        var rows = (await QueryHelper.SelectIn(liveIds, part => database.From<T_DEVICE_TASK>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(t => part.Contains(t.TASK_GROUP)).Select()).ConfigureAwait(false))
            .Select(a => new Segment(a.TASK_GROUP, a.TASK_ID, a.TASK_ORDER, a.TASK_TYPE, a.TASK_NUMBER, a.TASK_STATUS, a.TASK_ERROR, a.TASK_START_DEVICE, a.TASK_END_DEVICE, a.TASK_START_COORD, a.TASK_END_COORD,
                a.TASK_TIME, a.START_TIME, a.END_TIME, null, 0)).ToList();
        var split = rows.Select(r => r.OrderId).ToHashSet();
        rows.AddRange((await QueryHelper.SelectIn(page.Select(p => p.Id).Where(id => !split.Contains(id)), part => database.From<business_flow_segment>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(s => part.Contains(s.control_id)).Select()).ConfigureAwait(false))
            .Select(s => new Segment(s.control_id, s.task_id, s.task_order, s.task_type, s.task_number, s.status, null, s.start_device, s.end_device, null, null,
                s.created_at_local, s.started_at_local, s.ended_at_local, s.job_id, 1)));
        return rows;
    }

    private async Task<IReadOnlyList<TraceRow>> ReadAsync(string site, List<Order> page, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var traces = (await QueryHelper.SelectIn(page.Select(p => p.Id), part => database.From<business_flow_trace>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(t => part.Contains(t.control_id)).Select()).ConfigureAwait(false)).ToDictionary(t => t.control_id);
        var segments = await SegmentsAsync(page).ConfigureAwait(false);
        var bindings = (await QueryHelper.SelectIn(segments.Where(s => s.FromSnapshot == 0 && s.Number > 0).Select(s => (long)s.Number),
            part => database.From<rms_tasks>().Lock(Infrastructure.Database.Lock.NoLock).Where(t => part.Contains(t.Task_no)).Select()).ConfigureAwait(false)).ToLookup(t => t.Task_no);
        // 四向车段做完、整单还没做完的：任务行已转历史
        var ended = (await QueryHelper.SelectIn(segments.Where(s => s is { FromSnapshot: 0, State: "Completed", TaskType: "LanewayVirtual", Number: > 0 }).Select(s => (long)s.OrderId),
            part => database.From<rms_tasks_his>().Lock(Infrastructure.Database.Lock.NoLock).Where(t => part.Contains(t.Relative_task_no)).Select()).ConfigureAwait(false)).ToLookup(t => (t.Relative_task_no, t.Task_no), t => t.job_id);
        stop.ThrowIfCancellationRequested();

        // 设备段对应哪个作业：实时段看 rms_tasks 的绑定，任务行已转历史的看历史，快照段用存下来的作业号
        string? JobId(Segment s, bool unique)
        {
            if (!unique) return null;
            if (s.FromSnapshot == 1) return s.SavedJobId;
            var bound = s.Number > 0 ? bindings[s.Number].ToList() : [];
            return bound.Count switch
            {
                1 when bound[0].Relative_task_no == s.OrderId => bound[0].job_id,
                0 => ended[(s.OrderId, s.Number)].FirstOrDefault(),
                _ => null
            };
        }
        var byOrder = segments.GroupBy(s => s.OrderId).ToDictionary(g => g.Key, g =>
        {
            var same = g.GroupBy(s => s.Number).ToDictionary(n => n.Key, n => n.Count());
            return g.OrderBy(s => s.Ord).ThenBy(s => s.DeviceId).Take(DeviceLimit + 1)
                .Select(s => (Row: s, Same: same[s.Number], JobId: JobId(s, same[s.Number] == 1))).ToList();
        });

        // 作业和行走请求结束后定时迁入 _his 表，两边都查；任务号重用时取最近一次
        var jobIds = byOrder.Values.SelectMany(g => g).Select(s => s.JobId).ToList();
        var liveJobs = await QueryHelper.SelectIn(jobIds, part => database.From<kernel_job>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(j => j.site_id == site && part.Contains(j.job_id)).Select()).ConfigureAwait(false);
        var archivedJobs = await QueryHelper.SelectIn(jobIds, part => database.From<kernel_job_his>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(j => j.site_id == site && part.Contains(j.job_id)).Select()).ConfigureAwait(false);
        var jobs = liveJobs.Concat(archivedJobs).GroupBy(j => j.job_id).ToDictionary(g => g.Key, g => g.MaxBy(j => j.updated_at_utc)!);
        var liveMoves = await QueryHelper.SelectIn(jobs.Keys, part => database.From<move_request>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(m => m.site_id == site && part.Contains(m.job_id)).Select()).ConfigureAwait(false);
        var archivedMoves = await QueryHelper.SelectIn(jobs.Keys, part => database.From<move_request_his>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(m => m.site_id == site && part.Contains(m.job_id)).Select()).ConfigureAwait(false);
        var moves = liveMoves.Concat(archivedMoves).DistinctBy(m => m.request_id)
            .Where(m => jobs[m.job_id].claim_version is > 0 and var claim && m.claim_version == claim)
            .GroupBy(m => m.job_id)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.segment).ThenBy(m => m.submitted_at_utc).ThenBy(m => m.request_id, StringComparer.Ordinal).Take(MoveLimit + 1).ToList());
        var routes = (await QueryHelper.SelectIn(moves.Values.SelectMany(g => g).Select(m => m.current_route_id), part => database.From<route>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(r => r.site_id == site && part.Contains(r.route_id)).Select()).ConfigureAwait(false)).ToDictionary(r => r.route_id);
        var cars = (await QueryHelper.SelectIn(routes.Values.Select(r => r.rms_id), part => database.From<vehicle_runtime>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(v => v.site_id == site && part.Contains(v.rms_id)).Select()).ConfigureAwait(false)).ToDictionary(v => v.rms_id);
        stop.ThrowIfCancellationRequested();

        var result = new List<TraceRow>();
        foreach (var p in page)
        {
            foreach (var d in byOrder.GetValueOrDefault(p.Id) is { Count: > 0 } list ? list.Select(x => ((Segment Row, int Same, string? JobId)?)x) : [null])
            {
                var s = d?.Row;
                var bound = s is { FromSnapshot: 0, Number: > 0 } ? bindings[s.Number].ToList() : [];
                var job = d?.JobId == null ? null : jobs.GetValueOrDefault(d.Value.JobId);
                foreach (var m in job != null && moves.TryGetValue(job.job_id, out var legs) ? legs.Cast<move_request?>() : [null])
                {
                    result.Add(Row(p, traces.GetValueOrDefault(p.Id), s, d?.Same, bound, job, m));
                }
            }
        }
        return result;

        TraceRow Row(Order p, business_flow_trace? ft, Segment? d, int? same, List<rms_tasks> bound, kernel_job? j, move_request? m)
        {
            var r = m?.current_route_id == null ? null : routes.GetValueOrDefault(m.current_route_id);
            if (r != null && (r.job_id != j!.job_id || r.claim_version != j.claim_version || r.request_id != m!.request_id || r.rms_id != m.rms_id ||
                r.build_id != m.expected_build_id || r.config_version != m.expected_config_version)) r = null;
            var v = r != null && m!.state == "Admitted" ? cars.GetValueOrDefault(r.rms_id) : null;
            if (v != null && (v.job_id != j!.job_id || v.claim_version != j.claim_version || v.current_route_id != r!.route_id || v.active_request_id != m!.request_id)) v = null;
            return new TraceRow
            {
                Id = p.Id, Kind = p.Kind, State = p.State, Wh1 = p.Wh1, Point1 = p.Point1, Wh2 = p.Wh2, Point2 = p.Point2,
                Barcode = p.Barcode, ManageId = p.ManageId, MaterialName = p.MaterialName, ErrorText = p.ErrorText,
                Began = p.Began, Ended = p.Ended, Archive = p.Archive, Copies = 1,
                PlcScanAt = ft?.plc_scan_at_local, PlcScanDevice = ft?.plc_scan_device, WmsReceivedAt = ft?.wms_received_at_local,
                DeviceId = d?.DeviceId, Ord = d?.Ord, TaskType = d?.TaskType, Number = d?.Number, DeviceState = d?.State, DeviceError = d?.Error, StartCell = d?.StartCell, EndCell = d?.EndCell,
                StartDevice = d?.StartDevice, EndDevice = d?.EndDevice, TaskTime = d?.TaskTime, StartTime = d?.StartTime, EndTime = d?.EndTime,
                SavedJobId = d?.SavedJobId, FromSnapshot = d?.FromSnapshot ?? 0, SameNumber = same,
                Bindings = bound.Count, BoundId = bound.Count > 0 && bound.Max(b => b.Relative_task_no) == p.Id ? bound.Max(b => b.job_id) : null,
                Created = bound.Max(b => b.create_time),
                JobId = j?.job_id, JobKind = j?.kind, JobState = j?.status, Claim = j?.claim_version, ClaimedBy = j?.claimed_by, CurrentRequest = j?.request_id,
                OrderUtc = j?.order_time_utc, UpdatedUtc = j?.updated_at_utc, CreatedUtc = j?.created_at_utc,
                RequestId = m?.request_id, Vehicle = m?.rms_id, Segment = m?.segment, MoveState = m?.state, Outcome = m?.outcome,
                SubmittedUtc = m?.submitted_at_utc, MoveUtc = m?.updated_at_utc,
                RouteId = r?.route_id, LastStep = r?.last_step,
                Confirmed = v != null && v.confirmed_route_id == r!.route_id ? v.confirmed_step : null,
                Granted = v != null && v.granted_route_id == r!.route_id ? v.granted_step : null
            };
        }
    }
}

// 原始行仅供投影，绝不作为接口输出。
internal sealed class TraceRow
{
    public int Id { get; set; }
    public int? Kind { get; set; }
    public int? State { get; set; }
    public string? Wh1 { get; set; }
    public string? Point1 { get; set; }
    public string? Wh2 { get; set; }
    public string? Point2 { get; set; }
    public string? Barcode { get; set; }
    public string? ManageId { get; set; }
    public string? MaterialName { get; set; }
    public string? ErrorText { get; set; }
    public DateTime? Began { get; set; }
    public DateTime? Ended { get; set; }
    public int Archive { get; set; }
    public long Copies { get; set; }
    public DateTime? PlcScanAt { get; set; }
    public string? PlcScanDevice { get; set; }
    public DateTime? WmsReceivedAt { get; set; }
    public int? DeviceId { get; set; }
    public int? Ord { get; set; }
    public string? TaskType { get; set; }
    public int? Number { get; set; }
    public string? DeviceState { get; set; }
    public string? DeviceError { get; set; }
    public string? StartCell { get; set; }
    public string? EndCell { get; set; }
    public string? StartDevice { get; set; }
    public string? EndDevice { get; set; }
    public DateTime? TaskTime { get; set; }
    public DateTime? StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public string? SavedJobId { get; set; }
    public int FromSnapshot { get; set; }
    public long? SameNumber { get; set; }
    public long Bindings { get; set; }
    public string? BoundId { get; set; }
    public DateTime? Created { get; set; }
    public string? JobId { get; set; }
    public string? JobKind { get; set; }
    public string? JobState { get; set; }
    public long? Claim { get; set; }
    public int? ClaimedBy { get; set; }
    public string? CurrentRequest { get; set; }
    public DateTime? OrderUtc { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    public DateTime? CreatedUtc { get; set; }
    public string? RequestId { get; set; }
    public int? Vehicle { get; set; }
    public int? Segment { get; set; }
    public string? MoveState { get; set; }
    public string? Outcome { get; set; }
    public DateTime? SubmittedUtc { get; set; }
    public DateTime? MoveUtc { get; set; }
    public string? RouteId { get; set; }
    public int? LastStep { get; set; }
    public int? Confirmed { get; set; }
    public int? Granted { get; set; }
}
