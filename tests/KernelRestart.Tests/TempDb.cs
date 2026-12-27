using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 本机 SQL Server 上的两个临时库（本地库 + WMS 库），名字以 TMP_R5_ 开头，用完删掉。
/// 结构从 Database:Default 那个库照抄：列、自增、默认值、检查、主键、索引、序列、视图、存储过程、触发器；那个库只 SELECT。
/// </summary>
sealed class TempDb : IAsyncDisposable
{
    public const string Prefix = "TMP_R5_";
    private static readonly string[] Wms = ["IO_CONTROL", "IO_CONTROL_APPLY"];
    /// <summary>运行、单据、历史表：只抄结构不抄数据（withHistory = 历史表的数据也抄）</summary>
    private static readonly string[] Runtime = ["rms_tasks", "rms_instructions", "kernel_job", "device_task", "move_request", "T_DEVICE_TASK", "lease", "route", "route_step", "claim_fence", "outbox_msg",
        "kernel_audit", "site_runtime", "tick_epoch", "vehicle_intent", "vehicle_occupancy", "vehicle_runtime", "IO_CONTROL", "IO_CONTROL_APPLY"];
    private static bool IsHistory(string t) => t.EndsWith("_his", StringComparison.OrdinalIgnoreCase) || t is "T_INF_HIS" or "T_SYS_LOG" or "T_SYS_SECURITY_LOG" or "T_DEVICE_ERROR" or "IO_CONTROL_HIS" or "IO_CONTROL_APPLY_HIS"
        or "business_flow_trace" or "business_flow_segment" or "vehicle_alarm" or "vehicle_charge" or "wcs_user_op" or "evasion_stat";

    private readonly SqlConnection _admin;
    private readonly SqlConnectionStringBuilder _source;
    public string Local { get; }
    public string WmsName { get; }

    private TempDb(SqlConnection admin, SqlConnectionStringBuilder source, string tag)
    {
        (_admin, _source) = (admin, source);
        string stamp = DateTime.Now.ToString("MMdd_HHmmss");
        (Local, WmsName) = ($"{Prefix}{tag}_L_{stamp}", $"{Prefix}{tag}_W_{stamp}");
    }

    public string To(string db) => new SqlConnectionStringBuilder(_source.ConnectionString) { InitialCatalog = db }.ConnectionString;

    /// <summary>子进程连临时库：环境变量优先于 appsettings.json，不改任何文件</summary>
    public Dictionary<string, string> Env => new()
    {
        ["Database__Default__ConnectionString"] = To(Local), ["Database__Wms__ConnectionString"] = To(WmsName),
    };

    public static async Task<TempDb> CreateAsync(string tag, bool withHistory = false)
    {
        var source = new SqlConnectionStringBuilder(new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build()["Database:Default:ConnectionString"]);
        if (source.DataSource.Split('\\', ',')[0] is not ("." or "(local)" or "localhost" or "127.0.0.1")) throw new InvalidOperationException("只在本机的 SQL Server 上跑");
        var admin = new SqlConnection(new SqlConnectionStringBuilder(source.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await admin.OpenAsync();
        var db = new TempDb(admin, source, tag);
        try { await db.BuildAsync(withHistory); }
        catch { await db.DisposeAsync(); throw; }
        return db;
    }

    public async Task<int> RunAsync(string sql, string? db = null)
    {
        await using var c = new SqlConnection(To(db ?? Local));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
        return await cmd.ExecuteNonQueryAsync();
    }
    public async Task<List<object[]>> RowsAsync(string sql, string? db = null)
    {
        await using var c = new SqlConnection(To(db ?? Local));
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 300 };
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<object[]>();
        while (await r.ReadAsync()) { var row = new object[r.FieldCount]; r.GetValues(row); list.Add(row); }
        return list;
    }
    public async Task<string> TextAsync(string sql, string? db = null) => string.Join("；", (await RowsAsync(sql, db)).Select(r => string.Join(" ", r)));
    public async Task<long> CountAsync(string sql, string? db = null) => Convert.ToInt64((await RowsAsync(sql, db))[0][0]);

    private Task<List<object[]>> SourceAsync(string sql) => RowsAsync(sql, _source.InitialCatalog);

    private async Task BuildAsync(bool withHistory)
    {
        var collation = (await SourceAsync("SELECT CONVERT(nvarchar(200), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))"))[0][0];
        foreach (var name in new[] { Local, WmsName })
        {
            if (await CountAsync($"SELECT COUNT(*) FROM sys.databases WHERE name = '{name}'", "master") > 0) throw new InvalidOperationException($"库 {name} 已经存在");
            await RunAsync($"CREATE DATABASE [{name}] COLLATE {collation}", "master");
            await RunAsync($"ALTER DATABASE [{name}] SET RECOVERY SIMPLE", "master");
        }
        string from = $"[{_source.InitialCatalog}].dbo";
        foreach (var s in await SourceAsync("SELECT name, TYPE_NAME(user_type_id), CONVERT(nvarchar(40), current_value), CONVERT(nvarchar(40), increment), is_cycling, CONVERT(nvarchar(40), minimum_value), CONVERT(nvarchar(40), maximum_value) FROM sys.sequences"))
            await RunAsync($"CREATE SEQUENCE dbo.[{s[0]}] AS {s[1]} START WITH {s[2]} INCREMENT BY {s[3]} MINVALUE {s[5]} MAXVALUE {s[6]} {((bool)s[4] ? "CYCLE" : "NO CYCLE")}");
        var tables = (await SourceAsync("SELECT name FROM sys.tables WHERE is_ms_shipped = 0 ORDER BY name")).Select(r => (string)r[0]).ToList();
        foreach (var t in tables)
        {
            bool data = !Runtime.Contains(t) && (withHistory || !IsHistory(t));
            await RunAsync($"SELECT {(data ? "" : "TOP 0 ")}* INTO dbo.[{t}] FROM {from}.[{t}]");
            if (Wms.Contains(t)) await RunAsync($"SELECT TOP 0 * INTO dbo.[{t}] FROM {from}.[{t}]", WmsName);
        }
        // 约束、索引：按系统表拼出语句
        var ddl = (await SourceAsync("""
            SELECT OBJECT_NAME(d.parent_object_id), 'ALTER TABLE dbo.' + QUOTENAME(OBJECT_NAME(d.parent_object_id)) + ' ADD CONSTRAINT ' + QUOTENAME(d.name) + ' DEFAULT ' + d.definition + ' FOR ' + QUOTENAME(c.name)
              FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
            UNION ALL
            SELECT OBJECT_NAME(k.parent_object_id), 'ALTER TABLE dbo.' + QUOTENAME(OBJECT_NAME(k.parent_object_id)) + ' ADD CONSTRAINT ' + QUOTENAME(k.name) + ' CHECK ' + k.definition FROM sys.check_constraints k
            UNION ALL
            SELECT OBJECT_NAME(i.object_id),
              CASE WHEN i.is_primary_key = 1 OR i.is_unique_constraint = 1
                THEN 'ALTER TABLE dbo.' + QUOTENAME(OBJECT_NAME(i.object_id)) + ' ADD CONSTRAINT ' + QUOTENAME(i.name) + CASE WHEN i.is_primary_key = 1 THEN ' PRIMARY KEY ' ELSE ' UNIQUE ' END + i.type_desc COLLATE DATABASE_DEFAULT + ' (' + k.cols + ')'
                ELSE 'CREATE ' + CASE WHEN i.is_unique = 1 THEN 'UNIQUE ' ELSE '' END + i.type_desc COLLATE DATABASE_DEFAULT + ' INDEX ' + QUOTENAME(i.name) + ' ON dbo.' + QUOTENAME(OBJECT_NAME(i.object_id)) + ' (' + k.cols + ')'
                  + ISNULL(' INCLUDE (' + n.cols + ')', '') + ISNULL(' WHERE ' + i.filter_definition, '') END
              FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id AND t.is_ms_shipped = 0
              CROSS APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN ' DESC' ELSE '' END), ', ') WITHIN GROUP (ORDER BY ic.key_ordinal) cols
                FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) k
              OUTER APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)), ', ') cols
                FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1) n
              WHERE i.type IN (1, 2)
            """)).Select(r => (Table: (string)r[0], Sql: (string)r[1])).OrderBy(x => x.Sql.Contains("CLUSTERED (") && !x.Sql.Contains("NONCLUSTERED") ? 0 : 1).ToList();
        await RunAsync(string.Join(";\n", ddl.Select(x => x.Sql)));
        await RunAsync(string.Join(";\n", ddl.Where(x => Wms.Contains(x.Table)).Select(x => x.Sql)), WmsName);
        // 视图、存储过程、触发器：互相引用的多试几遍
        var modules = (await SourceAsync("SELECT m.definition FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id WHERE o.is_ms_shipped = 0")).Select(r => (string)r[0]).ToList();
        for (int round = 0; modules.Count > 0 && round < 5; round++)
            foreach (var m in modules.ToList())
                try { await RunAsync(m); modules.Remove(m); } catch (SqlException) when (round < 4) { }
    }

    /// <summary>上次中途被停掉、没来得及删的临时库：只删本程序起的名字（TMP_R5_C数字 / MIG / LOAD）</summary>
    public static async Task CleanAsync()
    {
        var cs = new SqlConnectionStringBuilder(new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build()["Database:Default:ConnectionString"]) { InitialCatalog = "master" };
        await using var c = new SqlConnection(cs.ConnectionString);
        await c.OpenAsync();
        var names = new List<string>();
        await using (var r = await new SqlCommand("SELECT name FROM sys.databases WHERE name LIKE 'TMP[_]R5[_]%[_][LW][_]%'", c).ExecuteReaderAsync()) while (await r.ReadAsync()) names.Add(r.GetString(0));
        foreach (var n in names.Where(n => System.Text.RegularExpressions.Regex.IsMatch(n, @"^TMP_R5_(C\d+|MIG|LOAD)_[LW]_\d{4}_\d{6}$")))
        {
            await new SqlCommand($"ALTER DATABASE [{n}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{n}]", c).ExecuteNonQueryAsync();
            Console.WriteLine("删掉 " + n);
        }
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        foreach (var name in new[] { Local, WmsName })
        {
            if (!name.StartsWith(Prefix) || name.Equals(_source.InitialCatalog, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"不是临时库，不删：{name}");
            await using var c = new SqlCommand($"IF DB_ID('{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END", _admin) { CommandTimeout = 120 };
            await c.ExecuteNonQueryAsync();
        }
        await _admin.DisposeAsync();
    }
}
