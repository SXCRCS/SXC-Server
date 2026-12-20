#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 取出统计周期内的报警（只取统计要用的列），在内存里按时段、设备、点位、代码、钟点分别计数。
internal sealed class AlarmAnalysisReadModel(IDefaultDb database) : IAlarmAnalysisReadModel
{
    // 只限制聚合后的维度数，绝不截取明细进行统计。超过上限整次查询失败。
    private const int MaxGroups = 50000;

    private sealed record AlarmEvent(DateTime Stamp, string? Device, string? Point, string? Code);

    public async Task<IReadOnlyList<AlarmGroup>> ReadAsync(AlarmWindow window, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var events = window.Series == AlarmSeries.Kernel ? await KernelAsync(window) : await HistoryAsync(window);
        stop.ThrowIfCancellationRequested();
        var edges = window.Boundaries;
        int? Slot(DateTime stamp)
        {
            for (int i = 1; i < edges.Count; i++)
                if (stamp < edges[i]) return i - 1;
            return null;
        }
        // Mask 沿用 AlarmAnalysisQuery 的约定：15 时段、23 设备、27 点位、29 代码、30 钟点、31 合计
        var groups = new List<AlarmGroup>();
        groups.AddRange(events.GroupBy(e => Slot(e.Stamp)).Select(g => new AlarmGroup { Mask = 15, Slot = g.Key, Quantity = g.Count() }));
        groups.AddRange(events.GroupBy(e => e.Device, StringComparer.Ordinal).Select(g => new AlarmGroup { Mask = 23, Device = g.Key, Quantity = g.Count() }));
        groups.AddRange(events.GroupBy(e => e.Point, StringComparer.Ordinal).Select(g => new AlarmGroup { Mask = 27, Point = g.Key, Quantity = g.Count() }));
        groups.AddRange(events.GroupBy(e => e.Code, StringComparer.Ordinal).Select(g => new AlarmGroup { Mask = 29, Code = g.Key, Quantity = g.Count() }));
        groups.AddRange(events.GroupBy(e => e.Stamp.AddMinutes(window.LocalOffset).Hour).Select(g => new AlarmGroup { Mask = 30, Hour = g.Key, Quantity = g.Count() }));
        groups.Add(new AlarmGroup { Mask = 31, Quantity = events.Count });
        if (groups.Count > MaxGroups) throw new InvalidOperationException("Too many alarm dimensions.");
        return groups;
    }

    private async Task<List<AlarmEvent>> KernelAsync(AlarmWindow window)
    {
        DateTime begin = window.Boundaries[0], end = window.Boundaries[^1];
        var schema = database.From<vehicle_alarm>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(a => a.site_id == window.SiteId && (a.level == "Warning" || a.level == "Critical") && a.at_utc >= begin && a.at_utc < end);
        if (window.Device != null)
        {
            if (!int.TryParse(window.Device, out var car)) return [];
            schema = schema.Where(a => a.rms_id == car);
        }
        return (await schema.Select(a => new { a.at_utc, a.rms_id, a.cell_code, a.layer, a.cell_idx, a.code }).ConfigureAwait(false))
            .Select(a =>
            {
                int? car = a.rms_id, layer = a.layer, index = a.cell_idx;
                return new AlarmEvent((DateTime)a.at_utc, car > 0 ? car.Value.ToString(CultureInfo.InvariantCulture) : null,
                    (string?)a.cell_code ?? (layer != null && index >= 0 ? $"层 {layer} · 格索引 {index}" : null), (string?)a.code);
            }).ToList();
    }

    private async Task<List<AlarmEvent>> HistoryAsync(AlarmWindow window)
    {
        DateTime begin = window.Boundaries[0], end = window.Boundaries[^1];
        var schema = database.From<T_DEVICE_ERROR>().Lock(Infrastructure.Database.Lock.NoLock).Where(e => e.ERROR_START >= begin && e.ERROR_START < end);
        if (window.Device != null)
        {
            schema = schema.Where(e => e.ERROR_DEVICE == window.Device);
        }
        // 故障码的含义随设备类型不同，所以代码前面带上类型；点位只用发生时留存的
        var types = await DeviceTypesAsync(database).ConfigureAwait(false);
        return (await schema.Select(e => new { e.ERROR_START, e.ERROR_DEVICE, e.ERROR_LOCATION, e.ERROR_CODE }).ConfigureAwait(false))
            .Select(e =>
            {
                string? device = Text((string?)e.ERROR_DEVICE);
                return new AlarmEvent((DateTime)e.ERROR_START, device, Text((string?)e.ERROR_LOCATION),
                    $"{(device == null ? null : types.GetValueOrDefault(device))}:{(int)e.ERROR_CODE}");
            }).ToList();
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>设备号 → 设备类型</summary>
    internal static async Task<Dictionary<string, string>> DeviceTypesAsync(IDefaultDb database) =>
        (await database.From<T_DEVICE_MAIN>().Lock(Infrastructure.Database.Lock.NoLock).Select(d => new { d.DEVICE_ID, d.DEVICE_TYPE }).ConfigureAwait(false))
            .ToDictionary(d => (string)d.DEVICE_ID, d => (string)d.DEVICE_TYPE, StringComparer.OrdinalIgnoreCase);
}
