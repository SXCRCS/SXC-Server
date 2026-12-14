#nullable enable
using Dapper;
using Kean.Application.Query.Interfaces;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 老业务表和设备表没有站点字段。任何关联都先核验本站，拒绝空站、拼错站号和混库。
internal sealed class WebReadSite(IDefaultDb database) : IWebReadSite
{
    internal const string SiteGuard = """
        IF (SELECT COUNT_BIG(*) FROM dbo.site_runtime) <> 1
          OR NOT EXISTS (SELECT 1 FROM dbo.site_runtime
                         WHERE site_id COLLATE Latin1_General_100_BIN2 = @Site
                           AND DATALENGTH(site_id) = DATALENGTH(@Site))
          THROW 51000, 'Single site required.', 1;

        """;

    public async Task VerifyAsync(string siteId, string? requiredArchive, CancellationToken stop)
    {
        var context = database.Context;
        var command = new CommandDefinition(SiteGuard + "SELECT DB_NAME();",
            new { Site = SiteKey(siteId) }, context.Transaction, commandTimeout: 3, cancellationToken: stop);
        var actual = await context.Connection.QuerySingleAsync<string>(command).ConfigureAwait(false);
        if (requiredArchive != null && actual != requiredArchive)
            throw new AlarmHistoryNotScopedException();
    }

    internal static DbString SiteKey(string site) => new() { Value = site, IsAnsi = true, Length = 32 };

    // WMS 可能指向另一服务器，即使库名相同也不能合并两个站点的任务。
    internal static async Task RequireSharedDatabaseAsync(IDbContext source, IDbContext local, CancellationToken stop)
    {
        const string stamp = """
            SELECT HASHBYTES('SHA2_256',CONCAT(CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),
                                             N'/', DB_NAME(), N'/', DB_ID()));
            """;
        static Task<byte[]> Identity(IDbContext db, CancellationToken token) =>
            db.Connection.QuerySingleAsync<byte[]>(new CommandDefinition(stamp, transaction: db.Transaction,
                commandTimeout: 3, cancellationToken: token));
        var sourceId = await Identity(source, stop).ConfigureAwait(false);
        var localId = await Identity(local, stop).ConfigureAwait(false);
        if (sourceId is not { Length:32 } || !sourceId.SequenceEqual(localId))
            throw new InvalidOperationException("WMS and kernel must share one site database.");
    }
}
