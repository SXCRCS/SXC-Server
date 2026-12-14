using Kean.Application.Query.ViewModels;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public interface IDailyTaskQuery
{
    Task<DailyTaskView> GetAsync(string site, TimeZoneInfo zone, DateOnly? date, DateTimeOffset utcNow, CancellationToken stop);
}

public interface IDailyTaskReadModel
{
    Task<DailyTaskCounts> CountCompletedAsync(string site, DateTime fromInclusive, DateTime untilExclusive, CancellationToken stop);
}
