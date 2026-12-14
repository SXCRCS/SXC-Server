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
    Task<AlarmAnalysisView> GetAsync(AlarmSiteClock site, string source, string period, DateOnly? date,
        DateTimeOffset now, CancellationToken stop);
}

public enum AlarmSeries { Kernel, Archive }

// SQL 只看按来源转换过的边界，不接收客户端提供的站点、偏移、SQL 字段或分组表达式。
public sealed record AlarmWindow(AlarmSeries Series, string SiteId, string? HistoryDatabase,
    IReadOnlyList<DateTime> Boundaries);

public sealed class AlarmGroup
{
    public int Mask { get; set; }
    public int? Slot { get; set; }
    public string? Device { get; set; }
    public int? FloorId { get; set; }
    public int? Cell { get; set; }
    public long Quantity { get; set; }
}

public interface IAlarmAnalysisReadModel
{
    Task<IReadOnlyList<AlarmGroup>> ReadAsync(AlarmWindow window, CancellationToken stop);
}

public sealed class AlarmHistoryNotScopedException() : InvalidOperationException("Single-site archive required.");
public sealed class InvalidAlarmPeriodException() : ArgumentException("Invalid alarm period.");
