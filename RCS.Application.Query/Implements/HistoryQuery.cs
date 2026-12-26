#nullable enable
using AutoMapper;
using Kean.Application.Query.Interfaces;
using Kean.Infrastructure.Database;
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

/// <summary>任务历史导出与充电统计：每类最多 2 万行，多读一行判断是否截断。设备任务分段读实时表 device_task 与历史表 device_task_his</summary>
internal sealed class HistoryQuery(IDefaultDb database, IWmsDb wms, IMapper mapper) : IHistoryQuery
{
    private const int Window = 20000;

    private static HistoryBatch<T> Batch<T>(IReadOnlyList<T> rows) => new(rows.Count > Window, rows.Take(Window).ToArray());

    private static DateTime Midnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue);

    public async Task<HistoryBatch<OrderHistory>> GetOrdersAsync(DateOnly from, DateOnly to, CancellationToken stop)
    {
        DateTime begin = Midnight(from), until = Midnight(to.AddDays(1));
        var rows = new List<OrderHistory>();
        // 历史表的时间是文本 yyyy-MM-dd HH:mm:ss，按年月开头逐月查，从近到远，够了就停
        for (var month = new DateOnly(to.Year, to.Month, 1); month.AddMonths(1) > from && rows.Count <= Window; month = month.AddMonths(-1))
        {
            var prefix = month.ToString("yyyy-MM");
            rows.AddRange((await wms.From<IO_CONTROL_HIS>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(h => h.CONTROL_END_TIME.StartsWith(prefix))
                .OrderBy(h => h.CONTROL_END_TIME, Order.Descending)
                .OrderBy(h => h.CONTROL_ID, Order.Descending)
                .Select().ConfigureAwait(false))
                .Select(h => (Row: h, Begin: QueryHelper.ParseTime(h.CONTROL_BEGIN_TIME), End: QueryHelper.ParseTime(h.CONTROL_END_TIME)))
                .Where(x => x.End >= begin && x.End < until)
                .Select(x => new OrderHistory
                {
                    ControlId = x.Row.CONTROL_ID,
                    ManageId = x.Row.MANAGE_ID,
                    Barcode = x.Row.STOCK_BARCODE,
                    Type = x.Row.CONTROL_TASK_TYPE,
                    Status = x.Row.CONTROL_STATUS,
                    StartCode = x.Row.START_DEVICE_CODE,
                    EndCode = x.Row.END_DEVICE_CODE,
                    BeginAt = QueryHelper.TimeText(x.Begin),
                    EndAt = QueryHelper.TimeText(x.End),
                    Seconds = QueryHelper.Seconds(x.Begin, x.End),
                    Error = x.Row.ERROR_TEXT,
                    Remark = x.Row.CONTROL_REMARK,
                    Device = x.Row.DEVICE_CODE,
                    Material = x.Row.MATERIALNAME,
                    Batch = x.Row.CONTROL_BATCH
                }));
            stop.ThrowIfCancellationRequested();
        }
        return Batch(rows);
    }

    public async Task<HistoryBatch<VehicleTaskHistory>> GetTasksAsync(DateOnly from, DateOnly to, CancellationToken stop)
    {
        DateTime begin = Midnight(from), until = Midnight(to.AddDays(1));
        var tasks = (await database.From<rms_tasks_his>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(h => h.end_time >= begin && h.end_time < until && h.status != 900 && h.status != 901)   // 取消和人工完成的不算车任务
            .OrderBy(h => h.end_time, Order.Descending)
            .OrderBy(h => h.Task_id, Order.Descending)
            .Take(Window + 1)
            .Select().ConfigureAwait(false)).ToList();
        stop.ThrowIfCancellationRequested();
        // 完成的工单其分段多半已归档，实时表与历史表都读
        var liveLegs = await QueryHelper.SelectIn(tasks.Select(t => t.job_id), part => database.From<device_task>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(d => part.Contains(d.job_id))
            .Select(d => new { d.job_id, d.rms_id, d.created_at_utc, d.started_at_utc, d.finished_at_utc })).ConfigureAwait(false);
        var archivedLegs = await QueryHelper.SelectIn(tasks.Select(t => t.job_id), part => database.From<device_task_his>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(d => part.Contains(d.job_id))
            .Select(d => new { d.job_id, d.rms_id, d.created_at_utc, d.started_at_utc, d.finished_at_utc })).ConfigureAwait(false);
        var segments = liveLegs.Concat(archivedLegs)
            .ToLookup(d => ((string)d.job_id, (long)(int)d.rms_id), d =>
            {
                DateTime? start = (DateTime?)d.started_at_utc ?? (DateTime)d.created_at_utc, end = d.finished_at_utc;
                return end.HasValue ? (end.Value - start.Value).TotalMilliseconds : 0;
            });
        stop.ThrowIfCancellationRequested();
        return Batch(tasks.Select(h =>
        {
            var legs = segments[(h.job_id, h.Rms_Id)].ToList();
            return new VehicleTaskHistory
            {
                TaskNo = h.Task_no.ToString(),
                OrderId = h.Relative_task_no == -1 ? null : h.Relative_task_no.ToString(),
                RmsId = (int)h.Rms_Id,
                Barcode = h.pallet_barcode,
                StartCell = h.Start_cell,
                EndCell = h.End_Cell,
                Kind = h.task_kind,
                CreatedAt = QueryHelper.TimeText(h.create_time),
                StartAt = QueryHelper.TimeText(h.start_time),
                EndAt = QueryHelper.TimeText(h.end_time),
                Seconds = QueryHelper.Seconds(h.start_time, h.end_time),
                JobId = h.job_id,
                Segments = legs.Count,
                MoveSeconds = (int)(legs.Sum() / 1000)
            };
        }).ToList());
    }

    public async Task<HistoryBatch<TaskSegment>> GetSegmentsAsync(string site, TimeZoneInfo zone, DateOnly from, DateOnly to, CancellationToken stop)
    {
        int offset = SitePeriod.OffsetMinutes(zone, from);
        DateTime begin = Midnight(from).AddMinutes(-offset), until = Midnight(to.AddDays(1)).AddMinutes(-offset);
        var liveRows = await database.From<device_task>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(d => d.site_id == site && d.created_at_utc >= begin && d.created_at_utc < until)
            .OrderBy(d => d.created_at_utc, Order.Descending)
            .OrderBy(d => d.task_id, Order.Descending)
            .Take(Window + 1)
            .Select().ConfigureAwait(false);
        var archivedRows = await database.From<device_task_his>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(d => d.site_id == site && d.created_at_utc >= begin && d.created_at_utc < until)
            .OrderBy(d => d.created_at_utc, Order.Descending)
            .OrderBy(d => d.task_id, Order.Descending)
            .Take(Window + 1)
            .Select().ConfigureAwait(false);
        var rows = liveRows.Concat(mapper.Map<IEnumerable<device_task>>(archivedRows))
            .OrderByDescending(d => d.created_at_utc)
            .ThenByDescending(d => d.task_id)
            .Take(Window + 1)
            .ToList();
        stop.ThrowIfCancellationRequested();

        var build = (await database.From<site_runtime>().Lock(Infrastructure.Database.Lock.NoLock).Where(r => r.site_id == site).Single().ConfigureAwait(false))?.build_id ?? 0;
        var cells = rows.Count == 0 ? [] : (await database.From<cell>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.site_id == site && c.build_id == build)
            .Select(c => new { c.layer, c.cell_idx, c.cell_code }).ConfigureAwait(false))
            .ToDictionary(c => ((int)c.layer, (int)c.cell_idx), c => (string?)c.cell_code);
        // 作业号 RMS-任务号：还在做的查 rms_tasks，做完的查历史表
        static long Number(string? job) => job?.StartsWith("RMS-") == true && long.TryParse(job.AsSpan(4), out var no) ? no : 0;
        var live = (await QueryHelper.SelectIn(rows.Select(d => Number(d.job_id)).Where(n => n > 0), part => database.From<rms_tasks>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(t => part.Contains(t.Task_no)).Select()).ConfigureAwait(false)).GroupBy(t => t.Task_no).ToDictionary(g => g.Key, g => g.First());
        var done = (await QueryHelper.SelectIn(rows.Select(d => d.job_id), part => database.From<rms_tasks_his>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(t => part.Contains(t.job_id)).Select()).ConfigureAwait(false)).GroupBy(t => t.job_id).ToDictionary(g => g.Key, g => g.First());
        stop.ThrowIfCancellationRequested();

        string? Local(DateTime? utc) => QueryHelper.TimeText(utc?.AddMinutes(offset));
        return Batch(rows.Select(d =>
        {
            var task = live.GetValueOrDefault(Number(d.job_id));
            var his = task == null && d.job_id != null ? done.GetValueOrDefault(d.job_id) : null;
            return new TaskSegment
            {
                TaskId = d.task_id.ToString(),
                JobId = d.job_id,
                TaskNo = (task?.Task_no ?? his?.Task_no)?.ToString(),
                Barcode = task?.pallet_barcode ?? his?.pallet_barcode,
                RmsId = d.rms_id,
                Seq = d.seq,
                Kind = d.kind,
                State = d.state,
                FromCell = cells.GetValueOrDefault((d.from_layer, d.from_cell_idx)),
                ToCell = cells.GetValueOrDefault((d.to_layer, d.to_cell_idx)),
                SentAt = Local(d.created_at_utc),
                StartAt = Local(d.started_at_utc),
                EndAt = Local(d.finished_at_utc),
                Seconds = QueryHelper.Seconds(d.started_at_utc ?? d.created_at_utc, d.finished_at_utc)
            };
        }).ToList());
    }

    public async Task<ChargeStats> GetChargesAsync(string site, TimeZoneInfo zone, string period, DateOnly? date, DateTimeOffset now, CancellationToken stop)
    {
        const int recent = 200;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var anchor = date ?? today;
        if (anchor.Year is < 1754 or > 9998 || anchor > today) throw new InvalidAlarmPeriodException();
        DateOnly from = SitePeriod.Start(period, anchor), until = SitePeriod.Until(period, anchor);
        int offset = SitePeriod.OffsetMinutes(zone, from);
        DateTime begin = Midnight(from).AddMinutes(-offset), end = Midnight(until).AddMinutes(-offset);
        string? Local(DateTime? utc) => QueryHelper.TimeText(utc?.AddMinutes(offset));

        var cars = (await database.From<rms_vehicles>().Lock(Infrastructure.Database.Lock.NoLock).OrderBy(v => v.rms_id, Order.Ascending).Select().ConfigureAwait(false)).ToList();
        var charges = (await database.From<vehicle_charge>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.site_id == site && c.start_utc >= begin && c.start_utc < end)
            .OrderBy(c => c.start_utc, Order.Descending)
            .OrderBy(c => c.charge_id, Order.Descending)
            .Select().ConfigureAwait(false)).ToList();
        var last = (await database.From<vehicle_charge>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.site_id == site && c.finished == true)
            .GroupBy(c => c.rms_id)
            .Select(c => new { c.rms_id, At = Function.Max(c.end_utc) }).ConfigureAwait(false))
            .ToDictionary(c => (int)c.rms_id, c => (DateTime?)c.At);
        var lastFull = (await database.From<vehicle_charge>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.site_id == site && c.finished == true && c.end_soc >= 100)
            .GroupBy(c => c.rms_id)
            .Select(c => new { c.rms_id, At = Function.Max(c.end_utc) }).ConfigureAwait(false))
            .ToDictionary(c => (int)c.rms_id, c => (DateTime?)c.At);
        var charging = (await database.From<kernel_job>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(j => j.site_id == site && j.kind == "Charging" && j.status == "InService")
            .Select(j => new { j.job_id }).ConfigureAwait(false)).Select(j => (string)j.job_id).ToHashSet();
        stop.ThrowIfCancellationRequested();

        // 只有正常充完的计入次数和时长；结束电量 100% 的算满充
        var finished = charges.Where(c => c.finished && c.end_utc.HasValue).ToLookup(c => c.rms_id);
        var vehicles = cars.Select(v => new VehicleCharge
        {
            RmsId = v.rms_id,
            Charges = finished[v.rms_id].Count(),
            FullCharges = finished[v.rms_id].Count(c => c.end_soc >= 100),
            Minutes = finished[v.rms_id].Sum(c => (int)(c.end_utc!.Value.Ticks / TimeSpan.TicksPerMinute - c.start_utc.Ticks / TimeSpan.TicksPerMinute)),
            LastChargeAt = Local(last.GetValueOrDefault(v.rms_id)),
            LastFullAt = Local(lastFull.GetValueOrDefault(v.rms_id)),
            Battery = v.battey,
            Charging = v.batteing == 1
        }).ToArray();
        var items = charges.Take(recent).Select(c => new ChargeItem
        {
            JobId = c.job_id,
            RmsId = c.rms_id,
            ChargerCode = c.charger_code,
            StartSoc = c.start_soc,
            EndSoc = c.end_soc,
            StartAt = Local(c.start_utc),
            EndAt = Local(c.end_utc),
            Result = c.finished ? "Finished" : c.end_utc is null && charging.Contains(c.job_id) ? "Charging" : "Interrupted"
        }).ToArray();
        return new(period, site, today.ToString("yyyy-MM-dd"), from.ToString("yyyy-MM-dd"), until.ToString("yyyy-MM-dd"),
            vehicles, items, charges.Count > recent);
    }
}
