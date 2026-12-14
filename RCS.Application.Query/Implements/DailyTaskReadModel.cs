using Dapper;
using Kean.Infrastructure.Database.Repository.Default;
using System.Threading;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Wms;
using System;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// One WMS control order is one business task. Never add kernel legs, vehicle moves,
// instructions or outbox events. The active table is authoritative until archival.
public sealed class DailyTaskReadModel(IWmsDb wms, IDefaultDb database) : IDailyTaskReadModel
{
    private const string Sql = """
        ;WITH history AS (
            SELECT h.CONTROL_ID, h.CONTROL_TASK_TYPE AS Kind,
                   COALESCE(TRY_CONVERT(datetime2(7), t.TextTime, 126),
                            TRY_CONVERT(datetime2(7), t.TextTime, 121),
                            TRY_CONVERT(datetime2(7), t.TextTime, 111)) AS DoneAt
            FROM dbo.IO_CONTROL_HIS h
            CROSS APPLY (SELECT NULLIF(LTRIM(RTRIM(h.CONTROL_END_TIME)), N'') AS TextTime) t
            WHERE h.CONTROL_STATUS = 999 AND h.CONTROL_ID IS NOT NULL
              AND (h.INTERFACE2 IS NULL OR h.INTERFACE2 <> '2')
              AND NOT EXISTS (SELECT 1 FROM dbo.IO_CONTROL a WHERE a.CONTROL_ID = h.CONTROL_ID)
        ), ranked AS (
            SELECT Kind, DoneAt, ROW_NUMBER() OVER
                (PARTITION BY CONTROL_ID ORDER BY DoneAt DESC, Kind ASC) AS rn
            FROM history WHERE DoneAt IS NOT NULL
        ), completed AS (
            SELECT CONTROL_TASK_TYPE AS Kind FROM dbo.IO_CONTROL
            WHERE CONTROL_STATUS = 999 AND CONTROL_ID IS NOT NULL
              AND CONTROL_END_TIME >= @FromDay AND CONTROL_END_TIME < @NextDay
            UNION ALL
            SELECT Kind FROM ranked
            WHERE rn = 1 AND DoneAt >= @FromDay AND DoneAt < @NextDay
        )
        SELECT COUNT_BIG(CASE WHEN Kind = 1 THEN 1 END) AS Inbound,
               COUNT_BIG(CASE WHEN Kind = 2 THEN 1 END) AS Outbound,
               COUNT_BIG(CASE WHEN Kind = 3 THEN 1 END) AS Relocation,
               COUNT_BIG(CASE WHEN Kind NOT IN (1,2,3) OR Kind IS NULL THEN 1 END) AS Other
        FROM completed;
        """;

    public async Task<DailyTaskCounts> CountCompletedAsync(string site, DateTime fromInclusive,
        DateTime untilExclusive, CancellationToken stop)
    {
        var source = wms.Context;
        await WebReadSite.RequireSharedDatabaseAsync(source, database.Context, stop).ConfigureAwait(false);
        var command = new CommandDefinition(WebReadSite.SiteGuard + Sql,
            new { Site = WebReadSite.SiteKey(site), FromDay = fromInclusive, NextDay = untilExclusive },
            source.Transaction, commandTimeout: 5, cancellationToken: stop);
        return await source.Connection.QuerySingleAsync<DailyTaskCounts>(command).ConfigureAwait(false);
    }
}
