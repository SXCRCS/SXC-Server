using System.Data;
using System.Reflection;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Repository;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>框架拼出来的 SQL 和参数类型：真实的 SQL Server 上下文，连接是假的，命令发出去之前截下来看，不连数据库。</summary>
static class DbParameterTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var one = "R-1";
        var single = await SentAsync(db => db.From<route>().Where(r => r.route_id == one).Select());
        check(Types(single) is [DbType.AnsiString], "单个字符串参数：纯英文数字按 varchar 传");

        var ids = new List<string> { "R-1", "R-2", "R-3" };
        var list = await SentAsync(db => db.From<route>().Where(r => ids.Contains(r.route_id)).Select());
        check(Types(list) is [DbType.AnsiString, DbType.AnsiString, DbType.AnsiString] && Values(list).SequenceEqual(ids) && list.CommandText.Contains("IN ("),
            $"字符串列表参数：和单个的一样按 varchar 传（{string.Join("、", Types(list))}）");
        var array = new[] { "R-1", "R-2" };
        check(Types(await SentAsync(db => db.From<route>().Where(r => array.Contains(r.route_id)).Select())) is [DbType.AnsiString, DbType.AnsiString], "字符串数组同样按 varchar 传");
        check(Types(await SentAsync(db => db.From<route>().Where(r => ids.Contains(r.route_id)).Delete())) is [DbType.AnsiString, DbType.AnsiString, DbType.AnsiString], "按列表删除同样按 varchar 传");

        ids = ["R-1", "一层自由避让点", "R-3"];
        var mixed = await SentAsync(db => db.From<route>().Where(r => ids.Contains(r.route_id)).Select());
        check(Types(mixed) is [DbType.String, DbType.String, DbType.String] && Values(mixed).SequenceEqual(ids), "列表里有一个带中文：整个按 nvarchar 传，中文不丢");

        ids = [];
        check((await SentAsync(db => db.From<route>().Where(r => ids.Contains(r.route_id)).Select())).CommandText.Contains("1 = 0"), "空列表照旧查不到东西，不报错");
        var numbers = new List<int> { 1, 2 };
        check(Types(await SentAsync(db => db.From<vehicle_runtime>().Where(v => numbers.Contains(v.rms_id)).Select())) is [DbType.Int32, DbType.Int32], "数字列表不受影响");

        var alarm = await SentAsync(db => new KernelAuditRepository(null, new Db(db), NullLogger<KernelAuditRepository>.Instance).InsertAlarmAsync(new VehicleAlarmModel { rms_id = 1 }));
        check(alarm.CommandText.Contains("rms_tasks") && !alarm.CommandText.Contains("NOLOCK"), "写告警时查车上的任务：业务查询不用 NOLOCK");
        // 业务流程的查询一律不用 NOLOCK（用户 2026-12-26 定），只有前端显示的可以
        var tasks = (IDbContext db) => new DeviceTaskRepository(null, new Db(db), NullLogger<DeviceTaskRepository>.Instance);
        var runtime = (IDbContext db) => new KernelRuntimeRepository(null, new Db(db), new Db(db), NullLogger<KernelRuntimeRepository>.Instance);
        var jobs = (IDbContext db) => new KernelJobRepository(null, new Db(db), NullLogger<KernelJobRepository>.Instance);
        var orders = (IDbContext db) => new RMSTaskRepository(null, new Db(db));
        var business = (IDbContext db) => new BusinessTaskRepository(null, new Db(db), new Db(db), NullLogger<BusinessTaskRepository>.Instance, null, null, orders(db), null, null, null);
        foreach (var (what, run) in new (string, Func<IDbContext, Task>)[]
        {
            ("按车取活动作业号", db => tasks(db).GetActiveJobIdAsync("SXC", 1)), ("按作业号读设备任务", db => tasks(db).GetByJobAsync("SXC", "RMS-1", 20)),
            ("读车的意图", db => runtime(db).GetActiveIntentAsync("SXC", 1, "Pending")), ("查路线在不在", db => runtime(db).RouteExistsAsync("SXC", "R-1")),
            ("清理结束的记录", db => runtime(db).DeleteFinishedAsync("SXC", DateTime.UtcNow, 10)), ("读历史认领版本", db => jobs(db).GetArchivedClaimVersionAsync("SXC", "RMS-1")),
            ("读充电记录", db => jobs(db).GetChargeEndsAsync("SXC")), ("读业务单", db => orders(db).GetRmsTaskByTaskNo(1)), ("读 WMS 控制单", db => business(db).GetOpenControlsAsync()),
        })
            check(await SentAsync(run) is { CommandText: var sql } && sql.Contains("SELECT") && !sql.Contains("NOLOCK"), $"{what}：不用 NOLOCK");
        foreach (var (what, run) in new (string, Func<IDbContext, Task>)[]
        {
            ("人工取消、完成读业务单", db => orders(db).GetRmsTaskByTaskNo(1)), ("取单前查同号", db => orders(db).GetRMSTaskNoAlreadyExist(1)), ("人工取消、完成写状态", db => orders(db).updateRmsStatusBayHand(1, 900)),
            ("改优先级", db => orders(db).UpdateAsyncTaskLevel(new() { Task_no = 1 })), ("收尾删行", db => orders(db).DeleteRmsTask(new() { Task_no = 1 })),
            ("收尾归档", db => new RMSTaskHisRepository(new Db(db), orders(db)).ArchiveRmsTask(1, DateTime.Now, 900)), ("写开始时间", db => business(db).TryMarkStartedAsync(1, DateTime.Now)),
            ("绑作业", db => business(db).TryBindJobAsync(1, "RMS-1", DateTime.Now)), ("写进度", db => business(db).UpdateProgressIfChangedAsync(1, 1, 7, DateTime.Now)),
        })
            check(await SentAsync(run) is { CommandText: var sql } && sql.StartsWith("SELECT") && sql.Contains("[Task_id]") && !sql.Contains("[status]") && !sql.Contains("[job_id]") && !sql.Contains("*"),
                $"{what}：先按任务号只取主键，不碰别的单的行（{(await SentAsync(run)).CommandText}）");
        var stations = (IDbContext db) => new DeviceRepository(null, new Db(db), null);
        foreach (var (what, run) in new (string, Func<IDbContext, Task>)[] { ("占用设备", db => stations(db).LockDevice("1", 1)), ("去掉占用", db => stations(db).UnlockDevice("1", 1)), ("改路径负载", db => stations(db).LoadRoute(1, 1)) })
            check((await SentAsync(run)).CommandText.Contains("UPDLOCK"), $"{what}：读的时候就占住这一行，同时改的不会丢一次");

        // 归档：没关完的单挑的时候就排除
        foreach (var skip in new List<string>[] { [], ["RMS-1", "RMS-2"] })
        {
            var archive = await SentAsync(db => db.From<kernel_job>().Where(j => j.site_id == "SXC" && !skip.Contains(j.job_id)).Take(200).Select());
            check(archive.CommandText.Contains(skip.Count == 0 ? "1 = 0" : "IN (") && archive.CommandText.Contains("NOT", StringComparison.OrdinalIgnoreCase), $"归档挑单：排除 {skip.Count} 张没关完的（{archive.CommandText[archive.CommandText.IndexOf("WHERE")..]}）");
        }

        // 插入和查询的参数类型是同一条规则
        var add = await SentAsync(db => db.From<device_task>().Add(new device_task { site_id = "SXC", job_id = "RMS-1", route_id = "一号路线", created_at_utc = DateTime.UtcNow }));
        DbType Of(string name) => add.Parameters.Cast<SqlParameter>().First(p => p.ParameterName.TrimStart('@') == name).DbType;
        check(Of("site_id") == DbType.AnsiString && Of("job_id") == DbType.AnsiString && Of("route_id") == DbType.String && Of("created_at_utc") == DbType.DateTime2 && Of("payload_hash") == DbType.Binary,
            "插入：英文数字按 varchar、带中文按 nvarchar、时间按 datetime2、空的二进制照样写得进");
        var plain = await SentAsync(db => db.From<claim_fence>().Add(new claim_fence { site_id = "SXC", job_id = "RMS-1" }));
        check(Types(plain).Count(t => t == DbType.AnsiString) == 2, "插入：认领关闭记录的字符串同样按 varchar 传");

        var complete = await SentAsync(db => new Kean.Infrastructure.Interface.Wms.IntermediateDbClient(new Db(db), new Db(db)).VehicleCompleteTask(7));
        check(complete.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) && complete.CommandText.Contains("[CONTROL_STATUS] <= @") && complete.Parameters.Cast<SqlParameter>().Any(p => p.Value is 12), $"报已送到：只改还没取消、没完成的控制单（{complete.CommandText}）");
        var oldMaps = await SentAsync(db => new SiteMapRepository(null, new Db(db), NullLogger<SiteMapRepository>.Instance).DeleteOtherBuildsAsync("SXC", 7));
        check(oldMaps.CommandText.Contains("DELETE", StringComparison.OrdinalIgnoreCase) && oldMaps.CommandText.Contains("site_id") && oldMaps.CommandText.Contains("<>")
            && oldMaps.Parameters.Cast<SqlParameter>().Any(p => p.Value is 7L), $"删旧地图：只删本场地、不是当前这一份的（{oldMaps.CommandText}）");
    }

    private static DbType[] Types(SqlCommand c) => c.Parameters.Cast<SqlParameter>().Select(p => p.DbType).ToArray();
    private static IEnumerable<string> Values(SqlCommand c) => c.Parameters.Cast<SqlParameter>().Select(p => (string)p.Value);

    /// <summary>执行一次，返回发出去的第一条命令（没有真连接，到执行那一步就停）</summary>
    private static async Task<SqlCommand> SentAsync(Func<IDbContext, Task> run)
    {
        SqlCommand sent = null;
        var connection = DispatchProxy.Create<IDbConnection, Proxy>();
        ((Proxy)(object)connection).Call = (name, _) => name switch
        {
            "get_State" => ConnectionState.Open,
            "CreateCommand" => sent = new SqlCommand(),
            _ => null,
        };
        var type = typeof(IDbContext).Assembly.GetType("Kean.Infrastructure.Database.MssqlDapperContext")!;
        var context = (IDbContext)Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, ["Server=."], null)!;
        type.GetField("<Connection>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(context, connection);
        try { await run(context); }
        catch (Exception ex) when (sent is not null && ex is InvalidOperationException or NullReferenceException) { }
        return sent;
    }
}

/// <summary>默认数据库：全部转给给定的上下文</summary>
file sealed class Db(IDbContext context) : IDefaultDb, IWmsDb
{
    public IDbContext Context => context;
    public int? CommandTimeout { get => context.CommandTimeout; set => context.CommandTimeout = value; }
    public Task<long> NextSequenceAsync(string name) => context.NextSequenceAsync(name);
    public Task<long> NextSequenceRangeAsync(string name, int count) => context.NextSequenceRangeAsync(name, count);
    public void Save() { }
    public void Flush() { }
    public ISchema<T> From<T>() where T : IEntity => context.From<T>();
    public ISchema<T> From<T>(string name = null) where T : IEntity => context.From<T>(name);
    public ISchema<T1, T2> From<T1, T2>() where T1 : IEntity where T2 : IEntity => context.From<T1, T2>();
    public ISchema<T1, T2> From<T1, T2>(string a = null, string b = null) where T1 : IEntity where T2 : IEntity => context.From<T1, T2>(a, b);
    public ISchema<T1, T2, T3> From<T1, T2, T3>() where T1 : IEntity where T2 : IEntity where T3 : IEntity => context.From<T1, T2, T3>();
    public ISchema<T1, T2, T3> From<T1, T2, T3>(string a = null, string b = null, string c = null) where T1 : IEntity where T2 : IEntity where T3 : IEntity => context.From<T1, T2, T3>(a, b, c);
}
