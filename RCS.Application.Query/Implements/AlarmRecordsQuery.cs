#nullable enable
using Dapper;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 限定列、稳定排序、最多多读一行。设备旧表是仓库墙钟，内核时间才标注 UTC。
public sealed class AlarmRecordsQuery(IDefaultDb database) : IAlarmRecordsQuery
{
    private const int Window = 500;
    private const int ExportWindow = 20000;
    private const string KernelColumns = """
        SELECT TOP (@Take) alarm_id, rms_id, site_id, code, kind, [level], [message],
               layer, cell_idx, route_id, at_utc, cleared_at_utc, cell_code, axis, task_no, barcode
        FROM dbo.vehicle_alarm
        WHERE site_id = @Site AND site_id COLLATE Latin1_General_100_BIN2 = @Site
          AND DATALENGTH(site_id) = DATALENGTH(@Site)
        """;
    private const string HistoryColumns = """
        SELECT TOP (@Take) e.ERROR_ID, e.ERROR_DEVICE, e.ERROR_CODE, e.ERROR_START, e.ERROR_END,
               e.ERROR_TASK, e.ERROR_BARCODE, e.ERROR_LOCATION, e.ERROR_REMARK, m.DEVICE_TYPE
        FROM dbo.T_DEVICE_ERROR e LEFT JOIN dbo.T_DEVICE_MAIN m ON m.DEVICE_ID = e.ERROR_DEVICE
        """;
    private sealed class DeviceErrorRow : T_DEVICE_ERROR { public string? DEVICE_TYPE { get; set; } }
    private sealed class CurrentRow
    {
        public string DEVICE_ID { get; set; } = "";
        public string? DEVICE_TYPE { get; set; }
        public int DEVICE_ERROR { get; set; }
        public DateTime DEVICE_STATUS_TIME { get; set; }
        public string? TaskNo { get; set; }
        public string? Barcode { get; set; }
        public string? Location { get; set; }
        public string? TaskInfo { get; set; }
    }
    private static string? Wall(DateTime value) => value == default ? null :
        value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    private static string? Utc(DateTime? value) => value is DateTime time && time != default ?
        DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture) : null;

    private static AlarmItem Item(vehicle_alarm x) => new(x.alarm_id, x.rms_id?.ToString(CultureInfo.InvariantCulture),
        x.code, Utc(x.at_utc), Utc(x.cleared_at_utc), null, x.site_id, x.level, x.kind, x.message,
        x.layer, x.cell_idx, x.route_id, x.cell_code, x.axis, x.task_no?.ToString(CultureInfo.InvariantCulture), x.barcode, x.cell_code);

    private static AlarmItem Item(DeviceErrorRow x) => new(x.ERROR_ID, x.ERROR_DEVICE, x.ERROR_CODE, Wall(x.ERROR_START), Wall(x.ERROR_END),
        x.DEVICE_TYPE, TaskNo: x.ERROR_TASK?.ToString(CultureInfo.InvariantCulture), Barcode: x.ERROR_BARCODE,
        Location: x.ERROR_LOCATION, TaskInfo: x.ERROR_REMARK);

    public async Task<AlarmBatch> ExportAsync(AlarmWindow window, string source, CancellationToken stop)
    {
        var context = database.Context;
        bool kernel = window.Series == AlarmSeries.Kernel;
        // 与统计同一范围：内核只取警告 / 严重
        var sql = kernel
            ? KernelColumns + """

                  AND [level] IN ('Warning','Critical') AND at_utc >= @Begin AND at_utc < @End
                  AND (@Device IS NULL OR rms_id = TRY_CONVERT(int, @Device))
                ORDER BY at_utc DESC, alarm_id DESC;
                """
            : HistoryColumns + """

                WHERE e.ERROR_START >= @Begin AND e.ERROR_START < @End AND (@Device IS NULL OR e.ERROR_DEVICE = @Device)
                ORDER BY e.ERROR_START DESC, e.ERROR_ID DESC;
                """;
        var command = new CommandDefinition(sql, new { Site = WebReadSite.SiteKey(window.SiteId), Take = ExportWindow + 1,
            Begin = window.Boundaries[0], End = window.Boundaries[^1], window.Device }, context.Transaction, commandTimeout: 6, cancellationToken: stop);
        var items = kernel
            ? (await context.Connection.QueryAsync<vehicle_alarm>(command)).Select(Item).ToArray()
            : (await context.Connection.QueryAsync<DeviceErrorRow>(command)).Select(Item).ToArray();
        return new(source, items.Length > ExportWindow, items.Take(ExportWindow).ToArray());
    }

    public async Task<AlarmBatch> GetAsync(string site, string source, CancellationToken stop)
    {
        var context = database.Context;
        Task<IEnumerable<T>> Read<T>(string sql) => context.Connection.QueryAsync<T>(
            new CommandDefinition(WebReadSite.SiteGuard + sql, new { Site = WebReadSite.SiteKey(site), Take = Window + 1 },
                context.Transaction, commandTimeout: 5, cancellationToken: stop));
        IEnumerable<AlarmItem> rows = source switch
        {
            "kernel" => (await Read<vehicle_alarm>(KernelColumns + "\nORDER BY at_utc DESC, alarm_id DESC;")).Select(Item),
            "current" => (await Read<CurrentRow>("""
                SELECT TOP (@Take) d.DEVICE_ID, d.DEVICE_TYPE, d.DEVICE_ERROR, d.DEVICE_STATUS_TIME,
                       CONVERT(varchar(20), COALESCE(i.TASK_NUMBER, r.Task_no)) AS TaskNo, COALESCE(i.TASK_BARCODE, r.pallet_barcode) AS Barcode,
                       COALESCE(d.CELL, NULLIF(i.CURRENT_LOCATION, ''), d.DEVICE_ID) AS Location,
                       COALESCE(CONCAT(i.TASK_TYPE, ' ' + i.TASK_START, N' → ' + i.TASK_END), '') + COALESCE(r.Start_cell + N' → ' + r.End_Cell, '') AS TaskInfo
                FROM (
                    SELECT DEVICE_ID, DEVICE_TYPE, DEVICE_ERROR, DEVICE_STATUS_TIME, DEVICE_TASK, CONVERT(varchar(50), NULL) AS CELL
                    FROM dbo.T_DEVICE_MAIN WHERE DEVICE_STATUS = 'Error' AND DEVICE_TYPE <> 'FourWayVehicle'
                    UNION ALL
                    -- 四向车的实时状态在 rms_vehicles：已启用且 rms_status = 30 为故障，类型对前端仍是 Rgv
                    SELECT m.DEVICE_ID, 'Rgv', 30, ISNULL(v.update_time, m.DEVICE_STATUS_TIME), 0, v.current_cell
                    FROM dbo.T_DEVICE_MAIN m JOIN dbo.rms_vehicles v ON v.rms_id = TRY_CAST(m.DEVICE_ID AS int)
                    WHERE m.DEVICE_TYPE = 'FourWayVehicle' AND v.connected <> 0 AND v.rms_status = 30
                ) d
                OUTER APPLY (SELECT TOP (1) t.* FROM dbo.T_DEVICE_TASK t WHERE d.DEVICE_TASK > 0 AND t.TASK_NUMBER = d.DEVICE_TASK ORDER BY t.TASK_ID DESC) i
                OUTER APPLY (SELECT TOP (1) t.* FROM dbo.rms_tasks t WHERE d.DEVICE_TYPE = 'Rgv' AND d.CELL IS NOT NULL
                               AND t.Rms_Id = TRY_CONVERT(int, d.DEVICE_ID) AND t.status > 0 AND t.status < 600 ORDER BY t.Task_id DESC) r
                ORDER BY d.DEVICE_STATUS_TIME DESC, d.DEVICE_ID;
                """)).Select(x => new AlarmItem(x.DEVICE_ID, x.DEVICE_ID, x.DEVICE_ERROR,
                    Wall(x.DEVICE_STATUS_TIME), null, x.DEVICE_TYPE, TaskNo: x.TaskNo, Barcode: x.Barcode, Location: x.Location,
                    TaskInfo: string.IsNullOrWhiteSpace(x.TaskInfo) ? null : x.TaskInfo.Trim())),
            "history" => (await Read<DeviceErrorRow>(HistoryColumns + "\nORDER BY e.ERROR_START DESC, e.ERROR_ID DESC;")).Select(Item),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        var items = rows.ToArray();
        if (source == "current" && (items.Any(x => string.IsNullOrWhiteSpace(x.Device)) ||
            items.Select(x => x.Device).Distinct(StringComparer.Ordinal).Count() != items.Length))
            throw new InvalidOperationException("Current device identity is ambiguous.");
        return new(source, items.Length > Window, items.Take(Window).ToArray());
    }
}
