#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 老业务表和设备表没有站点字段。只读接口进来先核验本站，拒绝空站、拼错站号和混库。
internal sealed class WebReadSite(IDefaultDb database) : IWebReadSite
{
    /// <summary>单条 SQL 的上限（秒）：取消只在两条 SQL 之间生效，单条由驱动自己中止</summary>
    private const int SqlTimeout = 8;

    public async Task VerifyAsync(string siteId, string? requiredArchive, CancellationToken stop)
    {
        database.CommandTimeout = SqlTimeout;
        var sites = (await database.From<site_runtime>().Lock(Infrastructure.Database.Lock.NoLock).Select().ConfigureAwait(false)).ToList();
        stop.ThrowIfCancellationRequested();
        if (sites.Count != 1 || sites[0].site_id != siteId)
            throw new InvalidOperationException("Single site required.");
        if (requiredArchive != null && database.Context.Connection.Database != requiredArchive)
            throw new AlarmHistoryNotScopedException();
    }

    // WMS 可能指向另一服务器，即使库名相同也不能合并两个站点的任务：两个连接串的服务器和库名必须一致。
    internal static void RequireSharedDatabase(IDbContext source, IDbContext local)
    {
        if (source.Connection is not DbConnection a || local.Connection is not DbConnection b ||
            !string.Equals(a.DataSource, b.DataSource, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(a.Database, b.Database, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("WMS and kernel must share one site database.");
    }
}
