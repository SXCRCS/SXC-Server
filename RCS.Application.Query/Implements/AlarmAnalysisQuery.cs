#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

public sealed class AlarmAnalysisQuery(IAlarmAnalysisReadModel reader, IAlarmRecordsQuery records) : IAlarmAnalysisQuery
{
    private sealed record Scope(AlarmWindow Window, DateTimeOffset Wall, DateOnly From, DateOnly Until, string[] Keys);

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async Task<AlarmAnalysisView> GetAsync(AlarmSiteClock site, string source, string period,
        DateOnly? date, string? device, DateTimeOffset now, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var scope = Resolve(site, source, period, date, device, now);
        var groups = await reader.ReadAsync(scope.Window, stop).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        return Project(scope, source, period, groups);
    }

    public Task<AlarmBatch> ExportAsync(AlarmSiteClock site, string source, string period,
        DateOnly? date, string? device, DateTimeOffset now, CancellationToken stop) =>
        records.ExportAsync(Resolve(site, source, period, date, device, now).Window, source, stop);

    private static Scope Resolve(AlarmSiteClock site, string source, string period, DateOnly? date, string? device, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(site.ZoneId) || string.IsNullOrWhiteSpace(site.SiteId) ||
            !Regex.IsMatch(site.SiteId, @"\A[a-zA-Z0-9_.:\-]{1,32}\z", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("Explicit site clock required.");
        var zone = TimeZoneInfo.FindSystemTimeZoneById(site.ZoneId);
        var wall = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(wall.DateTime);
        var anchor = date ?? today;
        if (anchor.Year is < 1754 or > 9998 || anchor > today) throw new InvalidAlarmPeriodException();
        var series = source switch
        {
            "kernel" => AlarmSeries.Kernel,
            "history" => AlarmSeries.Archive,
            _ => throw new InvalidAlarmPeriodException()
        };
        if (series == AlarmSeries.Archive && (site.HistorySiteId != site.SiteId ||
            string.IsNullOrWhiteSpace(site.HistoryDatabase) || site.HistoryDatabase.Length > 128))
            throw new AlarmHistoryNotScopedException();

        var from = SitePeriod.Start(period, anchor);
        var slots = period switch
        {
            "day" => 24, "week" or "last7" => 7, "month" => DateTime.DaysInMonth(anchor.Year, anchor.Month), _ => 12
        };
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        DateTime Edge(int i) => period switch
        {
            "day" => start.AddHours(i), "year" => start.AddMonths(i), _ => start.AddDays(i)
        };
        var until = DateOnly.FromDateTime(Edge(slots));
        var format = period switch { "day" => "yyyy-MM-dd'T'HH", "year" => "yyyy-MM", _ => "yyyy-MM-dd" };
        var keys = Enumerable.Range(0, slots).Select(i => Edge(i).ToString(format, CultureInfo.InvariantCulture)).ToArray();
        // 对当期数据截到请求快照时刻；尚未发生的桶不进行数据库扫描。
        var cutoff = series == AlarmSeries.Kernel ? now.UtcDateTime : wall.DateTime;
        var boundaries = new DateTime[slots + 1];
        for (var i = 0; i <= slots; i++)
        {
            var time = series == AlarmSeries.Kernel ? AsUtc(zone, Edge(i)) : Edge(i);
            boundaries[i] = time > cutoff ? cutoff : time;
            if (i > 0 && boundaries[i] < boundaries[i - 1])
                throw new InvalidOperationException("Ambiguous site calendar.");
        }
        var window = new AlarmWindow(series, site.SiteId, series == AlarmSeries.Archive ? site.HistoryDatabase : null, boundaries,
            string.IsNullOrWhiteSpace(device) ? null : device.Trim(),
            series == AlarmSeries.Kernel ? (int)(start - AsUtc(zone, start)).TotalMinutes : 0);
        return new(window, wall, from, until, keys);
    }

    // 夏令时跳过的小时为空；回拨小时按同一个当地小时标签合计。旧归档本来就是墙钟，不做重复转换。
    private static DateTime AsUtc(TimeZoneInfo zone, DateTime local)
    {
        for (int i = 0; i < 180 && zone.IsInvalidTime(local); ++i) local = local.AddMinutes(1);
        if (zone.IsInvalidTime(local)) throw new InvalidOperationException("Unsupported calendar gap.");
        return zone.IsAmbiguousTime(local)
            ? new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).UtcDateTime
            : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    private static AlarmAnalysisView Project(Scope scope, string source, string period, IReadOnlyList<AlarmGroup> groups)
    {
        var (window, wall, from, until, keys) = scope;
        var buckets = new long[keys.Length];
        var devices = new Dictionary<string, long>(StringComparer.Ordinal);
        var points = new Dictionary<string, long>(StringComparer.Ordinal);
        var codes = new Dictionary<string, long>(StringComparer.Ordinal);
        var hours = new long[24];
        // 时段内一条报警都没有时，SQL Server 连合计行也不返回，按 0 条算
        long total = groups.Count == 0 ? 0 : -1, unknownDevice = 0, unknownPoint = 0, unknownCode = 0;
        foreach (var g in groups)
        {
            long n = g.Quantity;
            if (n < 0 || (n == 0 && g.Mask != 31)) throw Invalid();
            // GROUPING_ID(Slot, Device, Point, Code, Hour)：不同维度的 NULL 不能混为一组。
            switch (g.Mask)
            {
                case 31 when total == -1: total = n; break;
                case 15 when g.Slot is int s && s >= 0 && s < keys.Length && buckets[s] == 0:
                    buckets[s] = n;
                    break;
                case 23 when g.Device is string device && !string.IsNullOrWhiteSpace(device):
                    if (device.Length > 32 || device.Any(char.IsControl) || !devices.TryAdd(device, n)) throw Invalid();
                    break;
                case 23 when unknownDevice == 0: unknownDevice = n; break;
                case 27 when g.Point is string point: if (!points.TryAdd(point, n)) throw Invalid(); break;
                case 27 when unknownPoint == 0: unknownPoint = n; break;
                case 29 when g.Code is string code: if (!codes.TryAdd(code, n)) throw Invalid(); break;
                case 29 when unknownCode == 0: unknownCode = n; break;
                case 30 when g.Hour is >= 0 and < 24 && hours[g.Hour.Value] == 0: hours[g.Hour.Value] = n; break;
                default: throw Invalid();
            }
        }
        if (total is < 0 or > 9007199254740991L || buckets.Sum() != total ||
            checked(devices.Values.Sum() + unknownDevice) != total || checked(points.Values.Sum() + unknownPoint) != total ||
            checked(codes.Values.Sum() + unknownCode) != total || hours.Sum() != total)
            throw Invalid();
        return new(source, period, window.SiteId, wall.ToString("zzz", CultureInfo.InvariantCulture), Day(DateOnly.FromDateTime(wall.DateTime)),
            wall.Hour, Day(from), Day(until), total, true,
            keys.Select((key, i) => new AlarmTrendBucket(key, buckets[i])).ToArray(),
            devices.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new AlarmDeviceCount(p.Key, p.Value)).ToArray(), unknownDevice,
            points.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new AlarmPointCount(p.Key, p.Value)).ToArray(), unknownPoint, window.Device,
            codes.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new AlarmCodeCount(p.Key, p.Value)).ToArray(), unknownCode, hours);
        static InvalidOperationException Invalid() => new("Incomplete alarm aggregation.");
    }
}
