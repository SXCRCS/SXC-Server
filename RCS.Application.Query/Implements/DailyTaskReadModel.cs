using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// One WMS control order is one business task. Never add kernel legs, vehicle moves,
// instructions or outbox events. The active table is authoritative until archival.
public sealed class DailyTaskReadModel(IWmsDb wms, IDefaultDb database) : IDailyTaskReadModel
{
    public async Task<DailyTaskCounts> CountCompletedAsync(string site, DateTime fromInclusive,
        DateTime untilExclusive, CancellationToken stop)
    {
        WebReadSite.RequireSharedDatabase(wms.Context, database.Context);
        var kinds = (await wms.From<IO_CONTROL>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.CONTROL_STATUS == 999 && c.CONTROL_END_TIME >= fromInclusive && c.CONTROL_END_TIME < untilExclusive)
            .Select().ConfigureAwait(false)).Select(c => c.CONTROL_TASK_TYPE).ToList();
        stop.ThrowIfCancellationRequested();

        // 历史表的时间是文本 yyyy-MM-dd HH:mm:ss，按日期开头查
        var history = new List<IO_CONTROL_HIS>();
        for (var day = fromInclusive.Date; day < untilExclusive; day = day.AddDays(1))
        {
            var date = day.ToString("yyyy-MM-dd");
            history.AddRange(await wms.From<IO_CONTROL_HIS>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(h => h.CONTROL_STATUS == 999 && (h.INTERFACE2 == null || h.INTERFACE2 != "2") && h.CONTROL_END_TIME.StartsWith(date))
                .Select().ConfigureAwait(false));
        }
        stop.ThrowIfCancellationRequested();
        // 单子还在实时表里的以实时表为准
        var live = (await QueryHelper.SelectIn(history.Select(h => h.CONTROL_ID), part => wms.From<IO_CONTROL>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => part.Contains(c.CONTROL_ID)).Select()).ConfigureAwait(false)).Select(c => c.CONTROL_ID).ToHashSet();
        kinds.AddRange(history.Where(h => !live.Contains(h.CONTROL_ID) &&
            QueryHelper.ParseTime(h.CONTROL_END_TIME) is { } done && done >= fromInclusive && done < untilExclusive).Select(h => h.CONTROL_TASK_TYPE));

        return new DailyTaskCounts
        {
            Inbound = kinds.Count(k => k == 1),
            Outbound = kinds.Count(k => k == 2),
            Relocation = kinds.Count(k => k == 3),
            Other = kinds.Count(k => k is not (1 or 2 or 3))
        };
    }
}
