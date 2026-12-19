#nullable enable
using Kean.Application.Query.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public sealed record AlarmSiteClock(string SiteId, string ZoneId, string? HistorySiteId, string? HistoryDatabase);

public interface IAlarmAnalysisQuery
{
    /// <summary>按站点日历统计一段时间的报警；device 不为空时只看这台设备</summary>
    Task<AlarmAnalysisView> GetAsync(AlarmSiteClock site, string source, string period, DateOnly? date,
        string? device, DateTimeOffset now, CancellationToken stop);
    /// <summary>同一范围的报警明细（导出用）</summary>
    Task<AlarmBatch> ExportAsync(AlarmSiteClock site, string source, string period, DateOnly? date,
        string? device, DateTimeOffset now, CancellationToken stop);
}

public enum AlarmSeries { Kernel, Archive }

// SQL 只看按来源转换过的边界，不接收客户端提供的站点、偏移、SQL 字段或分组表达式。
// LocalOffset：库里时间 → 站点墙钟要加的分钟数（按小时统计用，取时段起点的偏移）。
public sealed record AlarmWindow(AlarmSeries Series, string SiteId, string? HistoryDatabase,
    IReadOnlyList<DateTime> Boundaries, string? Device, int LocalOffset);

public sealed class AlarmGroup
{
    public int Mask { get; set; }
    public int? Slot { get; set; }
    public string? Device { get; set; }
    public string? Point { get; set; }
    public string? Code { get; set; }
    public int? Hour { get; set; }
    public long Quantity { get; set; }
}

public interface IAlarmAnalysisReadModel
{
    Task<IReadOnlyList<AlarmGroup>> ReadAsync(AlarmWindow window, CancellationToken stop);
}

public sealed class AlarmHistoryNotScopedException() : InvalidOperationException("Single-site archive required.");
public sealed class InvalidAlarmPeriodException() : ArgumentException("Invalid alarm period.");
