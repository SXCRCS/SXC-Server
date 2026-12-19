#nullable enable
using Dapper;
using Kean.Application.Query.Interfaces;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Wms;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

/// <summary>任务历史导出与充电统计：每类最多 2 万行，多读一行判断是否截断</summary>
internal sealed class HistoryQuery(IDefaultDb database, IWmsDb wms) : IHistoryQuery
{
    private const int Window = 20000;

    private static async Task<HistoryBatch<T>> ReadAsync<T>(IDbContext db, string sql, object args, CancellationToken stop)
    {
        var rows = (await db.Connection.QueryAsync<T>(new CommandDefinition(sql, args, db.Transaction,
            commandTimeout: 6, cancellationToken: stop)).ConfigureAwait(false)).AsList();
        return new(rows.Count > Window, rows.Take(Window).ToArray());
    }

    private static DateTime Midnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue);

    public Task<HistoryBatch<OrderHistory>> GetOrdersAsync(DateOnly from, DateOnly to, CancellationToken stop) =>
        ReadAsync<OrderHistory>(wms.Context, """
            SELECT TOP (@Take) h.CONTROL_ID AS ControlId, h.MANAGE_ID AS ManageId, h.STOCK_BARCODE AS Barcode, h.CONTROL_TASK_TYPE AS Type,
                   h.CONTROL_STATUS AS Status, h.START_DEVICE_CODE AS StartCode, h.END_DEVICE_CODE AS EndCode,
                   CONVERT(varchar(19), t.B, 126) AS BeginAt, CONVERT(varchar(19), t.E, 126) AS EndAt, DATEDIFF(SECOND, t.B, t.E) AS Seconds,
                   h.ERROR_TEXT AS Error, h.CONTROL_REMARK AS Remark, h.DEVICE_CODE AS Device, h.MATERIALNAME AS Material, h.CONTROL_BATCH AS Batch
            FROM dbo.IO_CONTROL_HIS h
            CROSS APPLY (SELECT COALESCE(TRY_CONVERT(datetime2(0), h.CONTROL_BEGIN_TIME, 126), TRY_CONVERT(datetime2(0), h.CONTROL_BEGIN_TIME, 121)) AS B,
                                COALESCE(TRY_CONVERT(datetime2(0), h.CONTROL_END_TIME, 126), TRY_CONVERT(datetime2(0), h.CONTROL_END_TIME, 121)) AS E) t
            WHERE t.E >= @From AND t.E < @Until
            ORDER BY t.E DESC, h.CONTROL_ID DESC;
            """, new { Take = Window + 1, From = Midnight(from), Until = Midnight(to.AddDays(1)) }, stop);

    public Task<HistoryBatch<VehicleTaskHistory>> GetTasksAsync(DateOnly from, DateOnly to, CancellationToken stop) =>
        ReadAsync<VehicleTaskHistory>(database.Context, """
            SELECT TOP (@Take) CONVERT(varchar(20), h.Task_no) AS TaskNo, CONVERT(varchar(20), NULLIF(h.Relative_task_no, -1)) AS OrderId,
                   CONVERT(int, h.Rms_Id) AS RmsId, h.pallet_barcode AS Barcode, h.Start_cell AS StartCell, h.End_Cell AS EndCell, h.task_kind AS Kind,
                   CONVERT(varchar(19), h.create_time, 126) AS CreatedAt, CONVERT(varchar(19), h.start_time, 126) AS StartAt,
                   CONVERT(varchar(19), h.end_time, 126) AS EndAt, DATEDIFF(SECOND, h.start_time, h.end_time) AS Seconds, h.job_id AS JobId,
                   s.Segments, ISNULL(s.Millis, 0) / 1000 AS MoveSeconds
            FROM dbo.rms_tasks_his h
            OUTER APPLY (SELECT COUNT(*) AS Segments, SUM(DATEDIFF_BIG(MILLISECOND, ISNULL(d.started_at_utc, d.created_at_utc), d.finished_at_utc)) AS Millis
                         FROM dbo.device_task d WHERE d.job_id = h.job_id AND d.rms_id = h.Rms_Id) s
            WHERE h.end_time >= @From AND h.end_time < @Until
            ORDER BY h.end_time DESC, h.Task_id DESC;
            """, new { Take = Window + 1, From = Midnight(from), Until = Midnight(to.AddDays(1)) }, stop);

    public Task<HistoryBatch<TaskSegment>> GetSegmentsAsync(string site, TimeZoneInfo zone, DateOnly from, DateOnly to, CancellationToken stop)
    {
        int offset = SitePeriod.OffsetMinutes(zone, from);
        return ReadAsync<TaskSegment>(database.Context, """
            SELECT TOP (@Take) CONVERT(varchar(20), d.task_id) AS TaskId, d.job_id AS JobId, CONVERT(varchar(20), t.TaskNo) AS TaskNo, t.Barcode,
                   d.rms_id AS RmsId, d.seq AS Seq, d.kind AS Kind, d.state AS State, a.cell_code AS FromCell, b.cell_code AS ToCell,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, d.created_at_utc), 126) AS SentAt,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, d.started_at_utc), 126) AS StartAt,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, d.finished_at_utc), 126) AS EndAt,
                   DATEDIFF(SECOND, ISNULL(d.started_at_utc, d.created_at_utc), d.finished_at_utc) AS Seconds
            FROM dbo.device_task d
            JOIN dbo.site_runtime r ON r.site_id = d.site_id
            LEFT JOIN dbo.cell a ON a.site_id = d.site_id AND a.build_id = r.build_id AND a.layer = d.from_layer AND a.cell_idx = d.from_cell_idx
            LEFT JOIN dbo.cell b ON b.site_id = d.site_id AND b.build_id = r.build_id AND b.layer = d.to_layer AND b.cell_idx = d.to_cell_idx
            CROSS APPLY (SELECT CASE WHEN d.job_id LIKE 'RMS-%' THEN TRY_CONVERT(bigint, SUBSTRING(d.job_id, 5, 20)) END AS No) n
            OUTER APPLY (SELECT TOP (1) x.TaskNo, x.Barcode FROM (
                            SELECT w.Task_no AS TaskNo, w.pallet_barcode AS Barcode FROM dbo.rms_tasks w WHERE w.Task_no = n.No
                            UNION ALL
                            SELECT h.Task_no, h.pallet_barcode FROM dbo.rms_tasks_his h WHERE h.job_id = d.job_id) x) t
            WHERE d.site_id = @Site AND d.created_at_utc >= @From AND d.created_at_utc < @Until
            ORDER BY d.created_at_utc DESC, d.task_id DESC;
            """, new { Take = Window + 1, Site = WebReadSite.SiteKey(site), Offset = offset,
                  From = Midnight(from).AddMinutes(-offset), Until = Midnight(to.AddDays(1)).AddMinutes(-offset) }, stop);
    }

    public async Task<ChargeStats> GetChargesAsync(string site, TimeZoneInfo zone, string period, DateOnly? date, DateTimeOffset now, CancellationToken stop)
    {
        const int recent = 200;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var anchor = date ?? today;
        if (anchor.Year is < 1754 or > 9998 || anchor > today) throw new InvalidAlarmPeriodException();
        DateOnly from = SitePeriod.Start(period, anchor), until = SitePeriod.Until(period, anchor);
        int offset = SitePeriod.OffsetMinutes(zone, from);
        var args = new { Take = recent + 1, Site = WebReadSite.SiteKey(site), Offset = offset,
            From = Midnight(from).AddMinutes(-offset), Until = Midnight(until).AddMinutes(-offset) };
        // 只有正常结束的（有结束时间）计入次数；结束电量 100% 的算满充
        var vehicles = await ReadAsync<VehicleCharge>(database.Context, """
            SELECT TOP (@Take) v.rms_id AS RmsId, ISNULL(c.Charges, 0) AS Charges, ISNULL(c.FullCharges, 0) AS FullCharges, ISNULL(c.Minutes, 0) AS Minutes,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, l.LastCharge), 126) AS LastChargeAt,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, l.LastFull), 126) AS LastFullAt,
                   v.battey AS Battery, CONVERT(bit, CASE WHEN v.batteing = 1 THEN 1 ELSE 0 END) AS Charging
            FROM dbo.rms_vehicles v
            OUTER APPLY (SELECT COUNT(*) AS Charges, SUM(CASE WHEN x.end_soc >= 100 THEN 1 ELSE 0 END) AS FullCharges,
                                SUM(DATEDIFF(MINUTE, x.start_utc, x.end_utc)) AS Minutes
                         FROM dbo.vehicle_charge x WHERE x.site_id = @Site AND x.rms_id = v.rms_id AND x.end_utc IS NOT NULL
                           AND x.start_utc >= @From AND x.start_utc < @Until) c
            OUTER APPLY (SELECT MAX(x.end_utc) AS LastCharge, MAX(CASE WHEN x.end_soc >= 100 THEN x.end_utc END) AS LastFull
                         FROM dbo.vehicle_charge x WHERE x.site_id = @Site AND x.rms_id = v.rms_id) l
            ORDER BY v.rms_id;
            """, args, stop).ConfigureAwait(false);
        var items = await ReadAsync<ChargeItem>(database.Context, """
            SELECT TOP (@Take) job_id AS JobId, rms_id AS RmsId, charger_code AS ChargerCode, start_soc AS StartSoc, end_soc AS EndSoc,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, start_utc), 126) AS StartAt,
                   CONVERT(varchar(19), DATEADD(MINUTE, @Offset, end_utc), 126) AS EndAt
            FROM dbo.vehicle_charge
            WHERE site_id = @Site AND start_utc >= @From AND start_utc < @Until
            ORDER BY start_utc DESC, charge_id DESC;
            """, args, stop).ConfigureAwait(false);
        return new(period, site, today.ToString("yyyy-MM-dd"), from.ToString("yyyy-MM-dd"), until.ToString("yyyy-MM-dd"),
            vehicles.Items, items.Items.Take(recent).ToArray(), items.Items.Count > recent);
    }
}
