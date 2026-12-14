using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

public sealed class DailyTaskQuery(IDailyTaskReadModel source) : IDailyTaskQuery
{
    // CONTROL_END_TIME is already a local wall clock value. Only use the site clock to
    // resolve "today"; never shift archived records, or take a browser-provided offset.
    public async Task<DailyTaskView> GetAsync(string site, TimeZoneInfo zone, DateOnly? date, DateTimeOffset utcNow, CancellationToken stop)
    {
        bool manual = Environment.GetEnvironmentVariable("RGV_MODE") == "ManualSim";
        var siteNow = TimeZoneInfo.ConvertTime(utcNow, zone);
        var today = DateOnly.FromDateTime(siteNow.DateTime);
        var day = date ?? today;
        if (day.Year < 1753 || day > today) throw new ArgumentOutOfRangeException(nameof(date));
        var from = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var result = await source.CountCompletedAsync(site, from, from.AddDays(1), stop).ConfigureAwait(false);
        return new DailyTaskView(day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            siteNow.ToString("zzz", CultureInfo.InvariantCulture), manual, result);
    }
}
