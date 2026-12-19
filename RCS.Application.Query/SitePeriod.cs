#nullable enable
using Kean.Application.Query.Interfaces;
using System;

namespace Kean.Application.Query;

/// <summary>统计周期（站点日历）：日 / 周（周一起）/ 月 / 年 / 近 7 天。报警与充电统计共用</summary>
internal static class SitePeriod
{
    internal static DateOnly Start(string period, DateOnly anchor) => period switch
    {
        "day" => anchor,
        "last7" => anchor.AddDays(-6),
        "week" => anchor.AddDays(-(((int)anchor.DayOfWeek + 6) % 7)),
        "month" => new DateOnly(anchor.Year, anchor.Month, 1),
        "year" => new DateOnly(anchor.Year, 1, 1),
        _ => throw new InvalidAlarmPeriodException()
    };

    internal static DateOnly Until(string period, DateOnly anchor)
    {
        var start = Start(period, anchor);
        return period switch
        {
            "day" => start.AddDays(1), "month" => start.AddMonths(1), "year" => start.AddYears(1), _ => start.AddDays(7)
        };
    }

    /// <summary>站点墙钟 − UTC 的分钟数（取该日零点的偏移）</summary>
    internal static int OffsetMinutes(TimeZoneInfo zone, DateOnly day) =>
        (int)zone.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified)).TotalMinutes;
}
