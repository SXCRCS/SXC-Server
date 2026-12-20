#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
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
    private static string? Wall(DateTime value) => value == default ? null :
        value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    private static string? Utc(DateTime? value) => value is DateTime time && time != default ?
        DateTime.SpecifyKind(time, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture) : null;

    private static AlarmItem Item(vehicle_alarm x) => new(x.alarm_id, x.rms_id?.ToString(CultureInfo.InvariantCulture),
        x.code, Utc(x.at_utc), Utc(x.cleared_at_utc), null, x.site_id, x.level, x.kind, x.message,
        x.layer, x.cell_idx, x.route_id, x.cell_code, x.axis, x.task_no?.ToString(CultureInfo.InvariantCulture), x.barcode, x.cell_code);

    private static AlarmItem Item(T_DEVICE_ERROR x, Dictionary<string, string> types) => new(x.ERROR_ID, x.ERROR_DEVICE, x.ERROR_CODE, Wall(x.ERROR_START), Wall(x.ERROR_END),
        types.GetValueOrDefault(x.ERROR_DEVICE ?? ""), TaskNo: x.ERROR_TASK?.ToString(CultureInfo.InvariantCulture), Barcode: x.ERROR_BARCODE,
        Location: x.ERROR_LOCATION, TaskInfo: x.ERROR_REMARK);

    public async Task<AlarmBatch> ExportAsync(AlarmWindow window, string source, CancellationToken stop)
    {
        DateTime begin = window.Boundaries[0], end = window.Boundaries[^1];
        AlarmItem[] items;
        if (window.Series == AlarmSeries.Kernel)
        {
            // 与统计同一范围：内核只取警告 / 严重
            var schema = KernelSchema(window.SiteId)
                .Where(a => (a.level == "Warning" || a.level == "Critical") && a.at_utc >= begin && a.at_utc < end);
            if (window.Device != null)
            {
                int car = int.TryParse(window.Device, out var id) ? id : -1;
                schema = schema.Where(a => a.rms_id == car);
            }
            items = (await schema.Take(ExportWindow + 1).Select().ConfigureAwait(false)).Select(Item).ToArray();
        }
        else
        {
            var schema = HistorySchema().Where(e => e.ERROR_START >= begin && e.ERROR_START < end);
            if (window.Device != null)
            {
                schema = schema.Where(e => e.ERROR_DEVICE == window.Device);
            }
            items = await HistoryItemsAsync(schema.Take(ExportWindow + 1)).ConfigureAwait(false);
        }
        stop.ThrowIfCancellationRequested();
        return new(source, items.Length > ExportWindow, items.Take(ExportWindow).ToArray());
    }

    private ISchema<vehicle_alarm> KernelSchema(string site) => database.From<vehicle_alarm>().Lock(Infrastructure.Database.Lock.NoLock)
        .Where(a => a.site_id == site)
        .OrderBy(a => a.at_utc, Order.Descending)
        .OrderBy(a => a.alarm_id, Order.Descending);

    private ISchema<T_DEVICE_ERROR> HistorySchema() => database.From<T_DEVICE_ERROR>().Lock(Infrastructure.Database.Lock.NoLock)
        .OrderBy(e => e.ERROR_START, Order.Descending)
        .OrderBy(e => e.ERROR_ID, Order.Descending);

    private async Task<AlarmItem[]> HistoryItemsAsync(ISchema<T_DEVICE_ERROR> schema)
    {
        var rows = (await schema.Select().ConfigureAwait(false)).ToList();
        var types = await AlarmAnalysisReadModel.DeviceTypesAsync(database).ConfigureAwait(false);
        return rows.Select(x => Item(x, types)).ToArray();
    }

    /// <summary>当前故障：设备主表里状态为 Error 的设备，加上已启用且 rms_status = 30 的四向车（类型对前端仍是 Rgv）</summary>
    private async Task<IEnumerable<AlarmItem>> CurrentAsync()
    {
        var devices = (await database.From<T_DEVICE_MAIN>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(d => d.DEVICE_STATUS == "Error" && d.DEVICE_TYPE != "FourWayVehicle").Select().ConfigureAwait(false)).ToList();
        var cars = (await database.From<rms_vehicles>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(v => v.connected != 0 && v.rms_status == 30).Select().ConfigureAwait(false)).ToDictionary(v => v.rms_id);
        var carDevices = cars.Count == 0 ? [] : (await database.From<T_DEVICE_MAIN>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(d => d.DEVICE_TYPE == "FourWayVehicle").Select().ConfigureAwait(false))
            .Where(d => int.TryParse(d.DEVICE_ID, out var id) && cars.ContainsKey(id)).ToList();

        var instructions = (await QueryHelper.SelectIn(devices.Where(d => d.DEVICE_TASK > 0).Select(d => d.DEVICE_TASK),
            part => database.From<T_DEVICE_TASK>().Lock(Infrastructure.Database.Lock.NoLock).Where(t => part.Contains(t.TASK_NUMBER)).Select()).ConfigureAwait(false))
            .GroupBy(t => t.TASK_NUMBER).ToDictionary(g => g.Key, g => g.MaxBy(t => t.TASK_ID)!);
        var tasks = (await QueryHelper.SelectIn(cars.Keys,
            part => database.From<rms_tasks>().Lock(Infrastructure.Database.Lock.NoLock).Where(t => part.Contains(t.Rms_Id) && t.status > 0 && t.status < 600).Select()).ConfigureAwait(false))
            .GroupBy(t => t.Rms_Id).ToDictionary(g => g.Key, g => g.MaxBy(t => t.Task_id)!);

        var items = devices.Select(d =>
        {
            var i = instructions.GetValueOrDefault(d.DEVICE_TASK);
            var info = i == null ? null : i.TASK_TYPE + (i.TASK_START == null ? "" : " " + i.TASK_START) + (i.TASK_END == null ? "" : " → " + i.TASK_END);
            return new AlarmItem(d.DEVICE_ID, d.DEVICE_ID, d.DEVICE_ERROR, Wall(d.DEVICE_STATUS_TIME), null, d.DEVICE_TYPE,
                TaskNo: i?.TASK_NUMBER.ToString(CultureInfo.InvariantCulture), Barcode: i?.TASK_BARCODE,
                Location: string.IsNullOrEmpty(i?.CURRENT_LOCATION) ? d.DEVICE_ID : i.CURRENT_LOCATION,
                TaskInfo: string.IsNullOrWhiteSpace(info) ? null : info.Trim());
        }).Concat(carDevices.Select(d =>
        {
            var v = cars[int.Parse(d.DEVICE_ID)];
            var t = v.current_cell == null ? null : tasks.GetValueOrDefault(v.rms_id);
            return new AlarmItem(d.DEVICE_ID, d.DEVICE_ID, 30, Wall(v.update_time ?? d.DEVICE_STATUS_TIME), null, "Rgv",
                TaskNo: t?.Task_no.ToString(CultureInfo.InvariantCulture), Barcode: t?.pallet_barcode, Location: v.current_cell ?? d.DEVICE_ID,
                TaskInfo: t?.Start_cell == null || t.End_Cell == null ? null : t.Start_cell + " → " + t.End_Cell);
        }));
        return items.OrderByDescending(x => x.At, StringComparer.Ordinal).ThenBy(x => x.Device, StringComparer.Ordinal).Take(Window + 1);
    }

    public async Task<AlarmBatch> GetAsync(string site, string source, CancellationToken stop)
    {
        IEnumerable<AlarmItem> rows = source switch
        {
            "kernel" => (await KernelSchema(site).Take(Window + 1).Select().ConfigureAwait(false)).Select(Item),
            "current" => await CurrentAsync().ConfigureAwait(false),
            "history" => await HistoryItemsAsync(HistorySchema().Take(Window + 1)).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        stop.ThrowIfCancellationRequested();
        var items = rows.ToArray();
        if (source == "current" && (items.Any(x => string.IsNullOrWhiteSpace(x.Device)) ||
            items.Select(x => x.Device).Distinct(StringComparer.Ordinal).Count() != items.Length))
            throw new InvalidOperationException("Current device identity is ambiguous.");
        return new(source, items.Length > Window, items.Take(Window).ToArray());
    }
}
