using Microsoft.Data.SqlClient;

/// <summary>临时库里的账目：清空、下单、看单子到哪了、最后核对</summary>
sealed class TempLedger(string local, string wms)
{
    public static TempLedger FromEnv() => new(Safe("Database__Default__ConnectionString"), Safe("Database__Wms__ConnectionString"));
    private static string Safe(string name)
    {
        string s = Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("没有给临时库");
        return new SqlConnectionStringBuilder(s).InitialCatalog.StartsWith(TempDb.Prefix) ? s : throw new InvalidOperationException("不是临时库");
    }
    private static async Task<List<object[]>> RowsAsync(string cs, string sql)
    {
        await using var c = new SqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(sql, c) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<object[]>();
        while (await r.ReadAsync()) { var row = new object[r.FieldCount]; r.GetValues(row); list.Add(row); }
        return list;
    }
    public Task<List<object[]>> LocalAsync(string sql) => RowsAsync(local, sql);
    public Task<List<object[]>> WmsAsync(string sql) => RowsAsync(wms, sql);
    private async Task<string> TextAsync(string cs, string sql) => string.Join("、", (await RowsAsync(cs, sql)).Select(r => string.Join(" ", r)));
    public Task KillAsync(short spid) => RowsAsync(new SqlConnectionStringBuilder(local) { InitialCatalog = "master" }.ConnectionString, $"KILL {spid}");

    /// <summary>运行、单据、历史表清空，货位只留给定的有货；地图、设备、路径不动</summary>
    public async Task ResetAsync(string[] goods)
    {
        string clear = string.Join(";", new[] { "rms_tasks", "rms_tasks_his", "rms_instructions", "kernel_job", "kernel_job_his", "device_task", "device_task_his", "move_request", "move_request_his", "T_DEVICE_TASK", "lease", "route", "route_step", "claim_fence",
            "outbox_msg", "outbox_msg_his", "kernel_audit", "kernel_audit_his", "site_runtime", "tick_epoch", "vehicle_intent", "vehicle_occupancy", "vehicle_runtime", "vehicle_alarm", "vehicle_charge", "wcs_user_op", "evasion_stat",
            "IO_CONTROL_HIS", "IO_CONTROL_APPLY_HIS", "business_flow_trace", "business_flow_segment" }.Select(t => $"DELETE FROM dbo.[{t}]"));
        await LocalAsync(clear + ";UPDATE dbo.T_DEVICE_ROUTE SET ROUTE_LOAD = 0;UPDATE dbo.T_DEVICE_MAIN SET DEVICE_LOCK = '';UPDATE dbo.WCS_CELL SET cell_status = CASE WHEN cell_code IN (" + string.Join(",", goods.Append("-").Select(g => $"'{g}'")) + ") THEN 1 ELSE 0 END, cell_status_rms = 0");
        await WmsAsync("DELETE FROM dbo.IO_CONTROL;DELETE FROM dbo.IO_CONTROL_APPLY;INSERT INTO dbo.IO_CONTROL (STOCK_BARCODE) VALUES ('-');DELETE FROM dbo.IO_CONTROL;DBCC CHECKIDENT ('dbo.IO_CONTROL', RESEED, 0) WITH NO_INFOMSGS");
    }

    public async Task AddAsync(IEnumerable<(int Type, string From, string To)> orders) { foreach (var (type, from, to) in orders) await AddOneAsync(type, from, to); }
    /// <summary>WMS 下一张单，返回控制单号</summary>
    public async Task<int> AddOneAsync(int type, string from, string to) => Convert.ToInt32((await WmsAsync($"""
                INSERT INTO dbo.IO_CONTROL (STOCK_BARCODE, MANAGE_ID, RELATIVE_CONTROL_ID, CONTROL_TASK_TYPE, CONTROL_TASK_LEVEL, START_WAREHOUSE_CODE, END_WAREHOUSE_CODE, START_DEVICE_CODE, END_DEVICE_CODE, PRE_CONTROL_STATUS, CONTROL_STATUS, CONTROL_BEGIN_TIME, CONTROL_REMARK, INTERFACE1)
                VALUES ('TP{Interlocked.Increment(ref _no)}', 'M', -1, {type}, '1', '1', '1', '{from}', '{to}', 0, 0, GETDATE(), '-', '0');
                SELECT CONVERT(int, SCOPE_IDENTITY());
                """))[0][0]);

    private static int _no = Environment.TickCount % 100000;

    public sealed record Job(string Id, string Status, int? Car);
    /// <summary>没结束的搬运作业（断点测试里最多一条）</summary>
    public async Task<Job?> JobAsync() => (await LocalAsync("SELECT job_id, status, claimed_by FROM dbo.kernel_job WHERE kind = 'Transport' AND status NOT IN ('Completed', 'Cancelled')"))
        .Select(r => new Job((string)r[0], (string)r[1], r[2] as int?)).FirstOrDefault();
    public async Task<bool> StartedAsync() => (await LocalAsync("SELECT 1 FROM dbo.rms_tasks WHERE start_time IS NOT NULL")).Count > 0;
    public async Task<bool> EndedAsync(int control) => (await WmsAsync($"SELECT 1 FROM dbo.IO_CONTROL WHERE CONTROL_ID = {control} AND CONTROL_STATUS >= 900")).Count > 0;

    /// <summary>单子都结束，指令、业务单、作业、行走都没有挂着的</summary>
    public async Task<bool> QuietAsync(int orders) =>
        (await WmsAsync("SELECT COUNT(*) FROM dbo.IO_CONTROL WHERE CONTROL_STATUS >= 900"))[0][0] is int n && n >= orders
        && (await LocalAsync("SELECT (SELECT COUNT(*) FROM dbo.T_DEVICE_TASK) + (SELECT COUNT(*) FROM dbo.rms_tasks) + (SELECT COUNT(*) FROM dbo.kernel_job WHERE kind = 'Transport' AND status NOT IN ('Completed', 'Cancelled')) + (SELECT COUNT(*) FROM dbo.device_task WHERE active = 1)"))[0][0] is 0;

    /// <summary>
    /// 最后的账目，正常跑和断开后跑的要一字不差。控制单号只看先后（撤销过的会跳号）；换层行不算在内：别的车这时也可能在换层，残留的由 QuietAsync 看出来
    /// </summary>
    public async Task<string> BooksAsync() => string.Join("；",
        "控制单 " + await TextAsync(wms, "SELECT ROW_NUMBER() OVER (ORDER BY CONTROL_ID), CONTROL_STATUS, END_DEVICE_CODE FROM dbo.IO_CONTROL ORDER BY CONTROL_ID"),
        "控制单历史 " + await TextAsync(local, "SELECT ROW_NUMBER() OVER (ORDER BY CONTROL_ID), CONTROL_STATUS, CASE WHEN CONTROL_REMARK LIKE '%wang%' THEN 'wang' ELSE '' END FROM dbo.IO_CONTROL_HIS ORDER BY CONTROL_ID"),
        "四向车单历史 " + await TextAsync(local, "SELECT DENSE_RANK() OVER (ORDER BY Relative_task_no), status, CASE WHEN start_time IS NULL THEN '没开始' ELSE '' END FROM dbo.rms_tasks_his ORDER BY Task_id"),
        "作业 " + await TextAsync(local, "SELECT status, COUNT(*) FROM (SELECT status FROM dbo.kernel_job WHERE kind = 'Transport' UNION ALL SELECT status FROM dbo.kernel_job_his WHERE kind = 'Transport') x GROUP BY status ORDER BY status"),
        "还挂着的：指令 [" + await TextAsync(local, "SELECT TASK_TYPE, TASK_STATUS FROM dbo.T_DEVICE_TASK WHERE TASK_TYPE NOT LIKE 'Elevator%' ORDER BY TASK_GROUP, TASK_ORDER") + "]" + " 业务单 " + await TextAsync(local, "SELECT status, remark FROM dbo.rms_tasks") + " 设备任务 " + await TextAsync(local, "SELECT COUNT(*) FROM dbo.device_task WHERE active = 1 AND job_id LIKE 'RMS-%'"),
        "分段 " + await TextAsync(local, "SELECT task_order, task_type, status FROM dbo.business_flow_segment WHERE task_type NOT LIKE 'Elevator%' ORDER BY control_id, task_order"),
        "路径负载 " + await TextAsync(local, "SELECT ISNULL(SUM(ROUTE_LOAD), 0) FROM dbo.T_DEVICE_ROUTE") + " 设备占用 " + await TextAsync(local, "SELECT COUNT(*) FROM dbo.T_DEVICE_MAIN WHERE DEVICE_LOCK <> ''"),
        "库里有货 " + await TextAsync(local, "SELECT cell_code FROM dbo.WCS_CELL WHERE cell_status = 1 ORDER BY cell_code"));
}
