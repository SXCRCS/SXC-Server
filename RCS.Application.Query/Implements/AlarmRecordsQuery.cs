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
    private static string? Wall(DateTime value) => value == default ? null :
        value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    private static string? Utc(DateTime? value) => value is DateTime time && time != default ?
        DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture) : null;

    public async Task<AlarmBatch> GetAsync(string site, string source, CancellationToken stop)
    {
        var context = database.Context;
        Task<IEnumerable<T>> Read<T>(string sql) => context.Connection.QueryAsync<T>(
            new CommandDefinition(WebReadSite.SiteGuard + sql, new { Site = WebReadSite.SiteKey(site), Take = Window + 1 },
                context.Transaction, commandTimeout: 5, cancellationToken: stop));
        IEnumerable<AlarmItem> rows = source switch
        {
            "kernel" => (await Read<vehicle_alarm>("""
                SELECT TOP (@Take) alarm_id, rms_id, site_id, code, kind, [level], [message],
                       layer, cell_idx, route_id, at_utc, cleared_at_utc
                FROM dbo.vehicle_alarm
                WHERE site_id = @Site AND site_id COLLATE Latin1_General_100_BIN2 = @Site
                  AND DATALENGTH(site_id) = DATALENGTH(@Site)
                ORDER BY at_utc DESC, alarm_id DESC;
                """)).Select(x => new AlarmItem(x.alarm_id, x.rms_id?.ToString(CultureInfo.InvariantCulture),
                    x.code, Utc(x.at_utc), Utc(x.cleared_at_utc), null, x.site_id, x.level, x.kind, x.message,
                    x.layer, x.cell_idx, x.route_id)),
            "current" => (await Read<T_DEVICE_MAIN>("""
                SELECT TOP (@Take) DEVICE_ID, DEVICE_TYPE, DEVICE_ERROR, DEVICE_STATUS_TIME
                FROM (
                    SELECT DEVICE_ID, DEVICE_TYPE, DEVICE_ERROR, DEVICE_STATUS_TIME
                    FROM dbo.T_DEVICE_MAIN WHERE DEVICE_STATUS = 'Error' AND DEVICE_TYPE <> 'FourWayVehicle'
                    UNION ALL
                    -- 四向车的实时状态在 rms_vehicles：已启用且 rms_status = 30 为故障，类型对前端仍是 Rgv
                    SELECT m.DEVICE_ID, 'Rgv', 30, ISNULL(v.update_time, m.DEVICE_STATUS_TIME)
                    FROM dbo.T_DEVICE_MAIN m JOIN dbo.rms_vehicles v ON v.rms_id = TRY_CAST(m.DEVICE_ID AS int)
                    WHERE m.DEVICE_TYPE = 'FourWayVehicle' AND v.connected <> 0 AND v.rms_status = 30
                ) d
                ORDER BY DEVICE_STATUS_TIME DESC, DEVICE_ID;
                """)).Select(x => new AlarmItem(x.DEVICE_ID, x.DEVICE_ID, x.DEVICE_ERROR,
                    Wall(x.DEVICE_STATUS_TIME), null, x.DEVICE_TYPE)),
            "history" => (await Read<T_DEVICE_ERROR>("""
                SELECT TOP (@Take) ERROR_ID, ERROR_DEVICE, ERROR_CODE, ERROR_START, ERROR_END
                FROM dbo.T_DEVICE_ERROR ORDER BY ERROR_START DESC, ERROR_ID DESC;
                """)).Select(x => new AlarmItem(x.ERROR_ID, x.ERROR_DEVICE, x.ERROR_CODE, Wall(x.ERROR_START), Wall(x.ERROR_END))),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        var items = rows.ToArray();
        if (source == "current" && (items.Any(x => string.IsNullOrWhiteSpace(x.Device)) ||
            items.Select(x => x.Device).Distinct(StringComparer.Ordinal).Count() != items.Length))
            throw new InvalidOperationException("Current device identity is ambiguous.");
        return new(source, items.Length > Window, items.Take(Window).ToArray());
    }
}
