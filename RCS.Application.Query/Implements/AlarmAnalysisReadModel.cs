#nullable enable
using Dapper;
using Kean.Application.Query.Interfaces;
using Kean.Infrastructure.Database.Repository.Default;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 与 BusinessFlowReadModel 一样使用 Default 库当前事务。只处理日历已确定的有界查询，
// 不依赖车队、当前地图、缓存或每页 500 条的明细接口。
internal sealed class AlarmAnalysisReadModel(IDefaultDb database) : IAlarmAnalysisReadModel
{
    // 只限制聚合后的维度数，绝不截取明细进行统计。超过上限整次查询失败。
    private const int MaxGroups = 50000;
    private const string ArchiveScope = """
        IF DB_NAME() COLLATE Latin1_General_100_BIN2 <> @ArchiveDb
           OR DATALENGTH(DB_NAME()) <> DATALENGTH(@ArchiveDb)
           OR (SELECT COUNT_BIG(*) FROM dbo.site_runtime) <> 1
           OR NOT EXISTS (SELECT 1 FROM dbo.site_runtime
                          WHERE site_id COLLATE Latin1_General_100_BIN2 = @Site
                            AND DATALENGTH(site_id) = DATALENGTH(@Site))
            THROW 51000, 'Single-site archive required.', 1;
        """;

    // 两源分别按主键唯一行计数。设备主表只用来取类型（故障码的含义随类型不同），按主键关联不会放大行数；点位只用发生时留存的。
    private const string Kernel = """
        SELECT v.at_utc AS Stamp,
               CASE WHEN v.rms_id > 0 THEN CONVERT(varchar(12),v.rms_id) END AS Device,
               CONVERT(nvarchar(100), COALESCE(v.cell_code, CASE WHEN v.layer IS NOT NULL AND v.cell_idx >= 0
                   THEN CONCAT(N'层 ', v.layer, N' · 格索引 ', v.cell_idx) END)) COLLATE Latin1_General_100_BIN2 AS Point,
               CONVERT(varchar(100), v.code) COLLATE Latin1_General_100_BIN2 AS Code
        FROM dbo.vehicle_alarm v
        WHERE v.site_id = @Site AND v.site_id COLLATE Latin1_General_100_BIN2 = @Site
          AND DATALENGTH(v.site_id) = DATALENGTH(@Site)
          AND v.[level] COLLATE Latin1_General_100_BIN2 IN ('Warning','Critical')
          AND v.at_utc >= @Begin AND v.at_utc < @End AND (@Device IS NULL OR v.rms_id = TRY_CONVERT(int, @Device))
        """;

    private const string History = """
        SELECT h.ERROR_START AS Stamp,
               NULLIF(LTRIM(RTRIM(h.ERROR_DEVICE)), '') COLLATE Latin1_General_100_BIN2 AS Device,
               NULLIF(LTRIM(RTRIM(h.ERROR_LOCATION)), N'') COLLATE Latin1_General_100_BIN2 AS Point,
               CONVERT(varchar(100), CONCAT(m.DEVICE_TYPE, ':', h.ERROR_CODE)) COLLATE Latin1_General_100_BIN2 AS Code
        FROM dbo.T_DEVICE_ERROR h
        LEFT JOIN dbo.T_DEVICE_MAIN m ON m.DEVICE_ID = h.ERROR_DEVICE
        WHERE h.ERROR_START >= @Begin AND h.ERROR_START < @End AND (@Device IS NULL OR h.ERROR_DEVICE = @Device)
        """;

    // 仅服务器生成的整数序号进入 SQL；日期、站点、库名全参数化。< 分界点保证每条记录只落入一桶。
    internal static CommandDefinition Build(AlarmWindow window, IDbTransaction? transaction, CancellationToken stop)
    {
        var edges = window.Boundaries;
        int count = edges.Count - 1;
        bool archive = window.Series == AlarmSeries.Archive;
        if (window.Series is not (AlarmSeries.Kernel or AlarmSeries.Archive) ||
            count is not (24 or 7 or 28 or 29 or 30 or 31 or 12) ||
            string.IsNullOrWhiteSpace(window.SiteId) || window.SiteId.Length > 32 ||
            (archive && string.IsNullOrWhiteSpace(window.HistoryDatabase)))
            throw new InvalidOperationException("Invalid analysis window.");
        var parameters = new DynamicParameters();
        parameters.Add("Site", window.SiteId, DbType.AnsiString, size: 32);
        if (archive) parameters.Add("ArchiveDb", window.HistoryDatabase, DbType.String, size: 128);
        parameters.Add("GroupLimit", MaxGroups + 1, DbType.Int32);
        parameters.Add("Device", window.Device, DbType.AnsiString, size: 32);
        parameters.Add("LocalOffset", window.LocalOffset, DbType.Int32);
        var cases = new List<string>();
        for (int i = 0; i <= count; i++)
        {
            var edge = edges[i];
            if (edge.Kind != (archive ? DateTimeKind.Unspecified : DateTimeKind.Utc) ||
                (i > 0 && edge < edges[i - 1])) throw new InvalidOperationException("Invalid calendar edge.");
            string name = i == 0 ? "Begin" : i == count ? "End" : "B" + i.ToString(CultureInfo.InvariantCulture);
            parameters.Add(name, edge, DbType.DateTime2);
            if (i > 0)
                cases.Add(FormattableString.Invariant($"WHEN Stamp < @{name} THEN {i - 1}"));
        }
        var sql = $"""
            {(archive ? ArchiveScope : "")}
            ;WITH Events AS (
                {(archive ? History : Kernel)}
            ), Classified AS (
                SELECT CASE {string.Join(" ", cases)} END AS Slot, Device, Point, Code,
                       DATEPART(HOUR, DATEADD(MINUTE, @LocalOffset, Stamp)) AS [Hour] FROM Events
            )
            SELECT TOP (@GroupLimit) GROUPING_ID(Slot,Device,Point,Code,[Hour]) AS Mask,
                   Slot,Device,Point,Code,[Hour],COUNT_BIG(*) AS Quantity
            FROM Classified
            GROUP BY GROUPING SETS ((Slot),(Device),(Point),(Code),([Hour]),());
            """;
        return new CommandDefinition(sql, parameters, transaction, commandTimeout: 6,
            commandType: CommandType.Text, cancellationToken: stop);
    }

    public async Task<IReadOnlyList<AlarmGroup>> ReadAsync(AlarmWindow window, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var context = database.Context;
        var command = Build(window, context.Transaction, stop);
        var groups = (await context.Connection.QueryAsync<AlarmGroup>(command).ConfigureAwait(false)).AsList();
        if (groups.Count > MaxGroups) throw new InvalidOperationException("Too many alarm dimensions.");
        return groups;
    }
}
