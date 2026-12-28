// dotnet run --project tests/TwoDatabase.Tests
// 本地库和 WMS 库一起提交：真 SQL Server、真实仓储和处理程序。在 appsettings.json 里 Database:Default 那台本机服务器上新建两个临时库
//（TMP_R5_LOCAL_时间、TMP_R5_WMS_时间），表结构从 Default 那个库只读照抄，跑完删掉这两个库；原来的库只 SELECT。不连设备。
// 整套跑两遍：WMS 单独一个库；WMS 和本地是同一个库（现在的测试配置）。
using Kean.Application.Query.Interfaces;
using Kean.Domain;
using Kean.Domain.Device.Commands;
using Kean.Domain.Interface.RemoteClients;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Shared;
using IInterfaceService = Kean.Domain.Shared.IInterfaceService;
using Kean.Infrastructure.Database.Repository;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Text.Json;

const string Prefix = "TMP_R5_";
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var settings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");   // 输出目录里的那份，不是项目里的；跑的时候换成临时库，跑完放回去
if (args is not ["run", ..])
{
    // 库名只在进程启动时读一次配置，所以两种配置各开一个进程
    var self = Environment.ProcessPath!;
    var host = Path.GetFileNameWithoutExtension(self) == "dotnet" ? $"\"{Assembly.GetExecutingAssembly().Location}\" " : "";
    int bad = 0;
    var before = File.ReadAllText(settings);
    Environment.SetEnvironmentVariable("TMP_R5_SOURCE", new ConfigurationBuilder().AddJsonFile(settings).Build()["Database:Default:ConnectionString"]);
    try
    {
        foreach (var mode in new[] { "two", "one", "far", "env" })
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(self, host + "run " + mode) { UseShellExecute = false })!;
            await p.WaitForExitAsync();
            bad += p.ExitCode;
        }
    }
    finally { File.WriteAllText(settings, before); }
    if (bad > 0) throw new InvalidOperationException("有没通过的");
    Console.WriteLine("两个库一起提交检查通过。");
    return 0;
}

int failed = 0;
void Check(bool ok, string what) { if (!ok) failed++; Console.WriteLine((ok ? "通过 " : "未通过 ") + what); }

string source = Environment.GetEnvironmentVariable("TMP_R5_SOURCE")!;
var origin = new SqlConnectionStringBuilder(source);
string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss"), localDb = $"{Prefix}LOCAL_{stamp}", wmsDb = args[1] == "one" ? localDb : $"{Prefix}WMS_{stamp}";
string To(string db, string server = null) => new SqlConnectionStringBuilder(source) { InitialCatalog = db, DataSource = server ?? origin.DataSource }.ConnectionString;
void Configure(string wms) => File.WriteAllText(settings, JsonSerializer.Serialize(new { Database = new
{
    Default = new { DriverClass = "Kean.Infrastructure.Database.MssqlDapperDriver", ConnectionString = To(localDb) },
    Wms = new { DriverClass = "Kean.Infrastructure.Database.MssqlDapperDriver", ConnectionString = wms },
} }));

if (args[1] == "far")
{
    Configure(To("WMS", "192.0.2.1"));
    string error = null;
    try { _ = new Kean.Infrastructure.Database.DependencyInjection(new ServiceCollection()); } catch (InvalidOperationException ex) { error = ex.Message; }
    Check(error?.Contains("同一个 SQL Server 实例") == true, $"WMS 配在另一台服务器上：启动就报错，不退回两次提交（{error}）");
    return failed;
}

if (args[1] == "env")
{
    Configure(To("FILE_DB"));
    Environment.SetEnvironmentVariable("Database__Wms__ConnectionString", To("ENV_DB"));
    Check(Kean.Infrastructure.Database.Configuration.WmsDatabase == "ENV_DB", $"用环境变量配数据库：程序连的和迁移的是同一个库（{Kean.Infrastructure.Database.Configuration.WmsDatabase}）");
    return failed;
}

string server = origin.DataSource.Split('\\', ',')[0];
if (server is not ("." or "(local)" or "localhost" or "127.0.0.1")) throw new InvalidOperationException($"只在本机的 SQL Server 上跑，配置里是 {server}");
await using var admin = new SqlConnection(To("master"));
await admin.OpenAsync();
async Task<object> SqlAsync(string sql) { await using var c = new SqlCommand(sql, admin) { CommandTimeout = 60 }; return await c.ExecuteScalarAsync(); }
var made = new List<string>();
try
{
    Console.WriteLine($"== 本地库 {localDb}，WMS 库 {wmsDb}");
    foreach (var db in new[] { localDb, wmsDb }.Distinct())
    {
        if (await SqlAsync($"SELECT DB_ID('{db}')") is not DBNull) throw new InvalidOperationException($"库 {db} 已经存在");
        await SqlAsync($"CREATE DATABASE [{db}]");
        made.Add(db);
        await SqlAsync($"ALTER DATABASE [{db}] SET RECOVERY SIMPLE");
    }
    async Task CopyAsync(string db, string table, string key)
    {
        await SqlAsync($"SELECT TOP 0 * INTO [{db}].dbo.[{table}] FROM [{origin.InitialCatalog}].dbo.[{table}]");
        if (key != null) await SqlAsync($"ALTER TABLE [{db}].dbo.[{table}] ADD PRIMARY KEY ({key})");
    }
    foreach (var (table, key) in new[] { ("IO_CONTROL_HIS", "CONTROL_ID"), ("IO_CONTROL_APPLY_HIS", null), ("business_flow_trace", "control_id"), ("business_flow_segment", "control_id, task_id"), ("T_DEVICE_TASK", "TASK_ID"),
        ("T_DEVICE_MAIN", "DEVICE_ID"), ("T_DEVICE_ROUTE", "ROUTE_ID"), ("rms_tasks", "Task_id"), ("rms_tasks_his", "Task_id"), ("rms_instructions", null), ("WCS_CELL", "cell_Id"), ("device_task", null), ("device_task_his", null),
        ("kernel_job", null), ("kernel_job_his", null), ("move_request", null), ("route", null), ("route_step", null),
        ("move_request_his", null), ("claim_fence", null), ("lease", null), ("vehicle_intent", null), ("vehicle_occupancy", null), ("vehicle_runtime", null), ("evasion_stat", null), ("vehicle_charge", null), ("vehicle_alarm", null),
        ("wcs_user_op", null), ("tick_epoch", null), ("T_SYS_LOG", null), ("T_INF_HIS", null), ("T_DEVICE_ERROR", null), ("T_SYS_SECURITY_LOG", null), ("kernel_audit", null), ("kernel_audit_his", null), ("outbox_msg", null), ("outbox_msg_his", null),
        ("T_SYS_PARAM", "PARAM_KEY"), ("T_SYS_MENU", "MENU_ID"), ("T_SYS_ROLE_MENU", null), ("T_SYS_USER_ROLE", null) })
        await CopyAsync(localDb, table, key);
    await SqlAsync($"CREATE UNIQUE INDEX IX_no ON [{localDb}].dbo.rms_tasks (Task_no)");
    await SqlAsync($"CREATE INDEX IX_rms_tasks_his_order ON [{localDb}].dbo.rms_tasks_his (Relative_task_no, Task_no) INCLUDE (job_id)");   // 同 Version_027
    await SqlAsync($"EXEC [{localDb}].sys.sp_executesql N'{((string)await SqlAsync($"SELECT definition FROM [{origin.InitialCatalog}].sys.sql_modules WHERE object_id = OBJECT_ID('[{origin.InitialCatalog}].dbo.V_IO_CONTROL_HIS')")).Replace("'", "''")}'");
    foreach (var table in new[] { "IO_CONTROL", "IO_CONTROL_APPLY" }) await CopyAsync(wmsDb, table, table == "IO_CONTROL" ? "CONTROL_ID" : null);
    Configure(To(wmsDb));

    var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(new ConfigurationBuilder().AddJsonFile(settings).Build());
    _ = new Kean.Domain.Seedwork.DependencyInjection(services);
    services.AddScoped<IDatabaseCollection, DatabaseCollection>().AddScoped<IDefaultDb, DefaultDb>().AddScoped<IWmsDb, WmsDb>();   // 同正式的，只是不跑迁移
    _ = new Kean.Infrastructure.Repository.DependencyInjection(services);
    _ = new Kean.Infrastructure.Interface.DependencyInjection(services);
    _ = new Kean.Domain.Interface.DependencyInjection(services);
    _ = new Kean.Domain.Device.DependencyInjection(services);
    _ = new Kean.Domain.Kernel.DependencyInjection(services);
    _ = new Kean.Application.Query.DependencyInjection(services);
    services.AddSingleton(DispatchProxy.Create<IKernelManualPort, Stopped>());
    await using var sp = services.BuildServiceProvider();
    var kernel = new BusinessTaskService(sp.GetRequiredService<IBackgroundWorkUnit<IBusinessTaskRepository, IInterfaceService>>(), DispatchProxy.Create<Kean.Domain.Kernel.Connections.IKernelFrontendNotifier, Stopped>());

    // ---------- 工具 ----------
    async Task<T> InAsync<T>(Func<IServiceProvider, Task<T>> read) { await using var scope = sp.CreateAsyncScope(); return await read(scope.ServiceProvider); }
    Task<T> WriteAsync<T>(Func<IServiceProvider, Task<T>> work) => sp.GetRequiredService<IBackgroundWorkUnit>().Execute(work);
    // 执行一个命令（带 Next 的一直做到完），返回被拒的原因；抛错的返回错误
    async Task<string> RunAsync<T>(T command, Func<T, T> next = null) where T : class, ICommand
    {
        await using var scope = sp.CreateAsyncScope();
        try { for (var c = command; c != null; c = next?.Invoke(c)) await scope.ServiceProvider.GetRequiredService<ICommandBus>().Execute(c); }
        catch (Exception ex) { return "抛错：" + ex.GetBaseException().Message; }
        return scope.ServiceProvider.GetRequiredService<Kean.Domain.INotification>().FirstOrDefault() is { } n ? $"{n.ErrorCode} {n.AttemptedValue}" : null;
    }
    Task<string> Generate() => RunAsync(new AutoGenerateCommand(), c => c.Next);
    Task<string> Send() => RunAsync(new AutoSendCommand(), c => c.Next);
    Task<string> Take() => RunAsync(new AutoGetManageTaskCommand(), c => c.Next);
    Task<string> Finish() => RunAsync(new AutoCompleteCommand(), c => c.Next);
    Task<int> AddOrder(string barcode, int status = 0) => WriteAsync(async s =>
    {
        var row = new IO_CONTROL { STOCK_BARCODE = barcode, MANAGE_ID = barcode, RELATIVE_CONTROL_ID = -1, CONTROL_TASK_TYPE = 3, CONTROL_TASK_LEVEL = "1", START_WAREHOUSE_CODE = "1", END_WAREHOUSE_CODE = "1",
            START_DEVICE_CODE = "01-08-03", END_DEVICE_CODE = "01-08-05", PRE_CONTROL_STATUS = 0, CONTROL_STATUS = status, CONTROL_BEGIN_TIME = DateTime.Now, CONTROL_REMARK = "-", INTERFACE1 = "0" };
        return Convert.ToInt32(await s.GetRequiredService<IWmsDb>().From<IO_CONTROL>().Add(row));
    });
    Task<IO_CONTROL> Order(int id) => InAsync(s => s.GetRequiredService<IWmsDb>().From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Single());
    Task<IO_CONTROL_HIS> History(int id) => InAsync(s => s.GetRequiredService<IDefaultDb>().From<IO_CONTROL_HIS>().Where(c => c.CONTROL_ID == id).Single());
    Task<List<T_DEVICE_TASK>> Legs(int id) => InAsync(async s => (await s.GetRequiredService<IDefaultDb>().From<T_DEVICE_TASK>().Where(t => t.TASK_GROUP == id).Select()).OrderBy(t => t.TASK_ORDER).ToList());
    Task<List<rms_tasks>> Cars(int id) => InAsync(async s => (await s.GetRequiredService<IDefaultDb>().From<rms_tasks>().Where(t => t.Relative_task_no == id).Select()).ToList());
    async Task<string> State(int id) => $"控制单 {(await Order(id))?.CONTROL_STATUS}，指令 {string.Join("/", (await Legs(id)).Select(l => l.TASK_STATUS))}，历史 {(await History(id))?.CONTROL_STATUS}，四向车单 {string.Join("/", (await Cars(id)).Select(c => c.status))}";
    BusinessTask Car(rms_tasks r) => new(r.Task_no, r.Relative_task_no, r.task_kind, r.status, r.Start_cell, r.End_Cell, r.pallet_barcode, r.task_level, r.create_time, 7, $"RMS-{r.Task_no}-{r.Task_id}", r.remark) { RowId = r.Task_id };
    // 写到某一步就抛错：在临时库的表上临时加一个触发器
    async Task<IAsyncDisposable> BreakAsync(string db, string table, string when)
    {
        await SqlAsync($"EXEC [{db}].sys.sp_executesql N'CREATE TRIGGER dbo.TR_break ON dbo.[{table}] AFTER INSERT, UPDATE, DELETE AS IF {when} THROW 51000, N''测试：写到一半出错'', 1'");
        return new Undo(() => SqlAsync($"EXEC [{db}].sys.sp_executesql N'DROP TRIGGER dbo.TR_break'"));
    }
    await WriteAsync(async s =>
    {
        var db = s.GetRequiredService<IDefaultDb>();
        foreach (var (id, type, driver) in new[] { ("1801", "Laneway", "LanewayStandardDriver"), ("12006", "Conveyor", "ConveyorStandardDriver") })
            await db.From<T_DEVICE_MAIN>().Add(new() { DEVICE_ID = id, DEVICE_TYPE = type, DEVICE_DRIVER = driver, DEVICE_PARAMS = "{}", DEVICE_FLAG = true, DEVICE_LOCK = "", DEVICE_ROUTES = "", DEVICE_STATUS = "Idle", DEVICE_STATUS_TIME = DateTime.Now, DEVICE_DATA = "{}", CREATE_TIME = DateTime.Now, UPDATE_TIME = DateTime.Now });
        return 0;
    });

    await SqlAsync($"INSERT INTO [{localDb}].dbo.WCS_CELL (cell_Id, cell_code, cell_type, lane_way, f_z, f_x, f_y) VALUES (1, '01-08-03', 1, 1801, 1, 8, 3), (2, '01-08-05', 1, 1801, 1, 8, 5), (3, '01-08-09', 1, 1801, 1, 8, 9)");

    // ---------- 一张单从接单到完成 ----------
    int a = await AddOrder("A");
    string no = await Generate();
    Check(no == null && await State(a) == "控制单 7，指令 Ready，历史 ，四向车单 ", $"拆单：接单和指令一起写好（{no}{await State(a)}）");
    no = await Send() + await Take();
    var car = (await Cars(a)).SingleOrDefault();
    Check(no == "" && car != null && await State(a) == "控制单 7，指令 Running，历史 ，四向车单 0", $"发送、取单：指令执行中，建一张四向车单（{no}{await State(a)}）");
    if (car == null) throw new InvalidOperationException("没有四向车单，后面的没法测");
    await kernel.StartedAsync(Car(car)); await kernel.StartedAsync(Car(car));
    Check((await Order(a)).CONTROL_STATUS == 11 && (await Cars(a))[0].start_time != null, "回告开始：控制单 11，开始时间一起写");
    Check(await kernel.UpdateProgressAsync(car.Task_no, 3, 7) && !await kernel.UpdateProgressAsync(999999, 3, 7), "写进度：返回写没写成，行没了的说没写成");
    await kernel.ChangeEndAsync(Car(car), "01-08-09");
    var leg = (await Legs(a))[0];
    Check((await Order(a)).END_DEVICE_CODE == "01-08-09" && (await Cars(a))[0].End_Cell == "01-08-09" && (leg.TASK_END, leg.TASK_END_COORD, leg.TASK_END_DEVICE) == ("01-08-09", "01-08-09", "1801"), $"改终点：控制单、四向车单、设备指令一起改（指令 {leg.TASK_END_COORD}）");
    car = (await Cars(a))[0];
    await using (await BreakAsync(localDb, "rms_tasks", "EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)"))
        Check(await Fails(() => kernel.FinishAsync(Car(car), 7)) && (await Order(a)).CONTROL_REMARK == "-" && (await Legs(a))[0].TASK_STATUS == "Running" && (await Cars(a)).Count == 1, "放货收尾写到一半出错：WMS 的车号、本地都没留下");
    await kernel.DroppedAsync(Car(car)); await kernel.DroppedAsync(Car(car));
    await kernel.FinishAsync(Car(car), 7); await kernel.FinishAsync(Car(car), 7);
    Check((await Order(a)).CONTROL_REMARK == "7" && await State(a) == "控制单 12，指令 Completed，历史 ，四向车单 ", $"放货、收尾，各做两遍结果一样（{await State(a)}）");
    await using (await BreakAsync(wmsDb, "IO_CONTROL", "EXISTS (SELECT 1 FROM inserted WHERE CONTROL_STATUS = 999)"))
        Check(await Finish() != null && await State(a) == "控制单 12，指令 Completed，历史 ，四向车单 ", $"自动完成写到一半出错：指令没删，控制单没动（{await State(a)}）");
    if (args[1] == "two")
        await using (await BreakAsync(localDb, "IO_CONTROL_HIS", "EXISTS (SELECT 1 FROM inserted)"))
            Check(await Finish() != null && await State(a) == "控制单 12，指令 Completed，历史 ，四向车单 ", $"自动完成写历史出错：控制单也不改成 999（{await State(a)}）");
    Check(await Finish() == null && await State(a) == "控制单 999，指令 ，历史 999，四向车单 ", $"自动完成：指令删掉，控制单 999，历史在本地库（{await State(a)}）");

    // ---------- 控制单只能往前走 ----------
    async Task<bool> Tell(Func<IWmsClient, Task<bool>> tell) => await WriteAsync(s => tell(s.GetRequiredService<IWmsClient>()));
    var ended = (await History(a)).CONTROL_END_TIME;
    await Task.Delay(1100);
    Check(!await Tell(w => w.CancelTask(a, "zhang")) && !await Tell(w => w.CompleteTask(a, null)) && !await Tell(w => w.VehicleCompleteTask(a)) && !await Tell(w => w.VehicleExecuteTask(a)) && !await Tell(w => w.ExecuteTask(a)) && !await Tell(w => w.AcceptTask(a))
        && (await Order(a)).CONTROL_STATUS == 999 && await History(a) is { CONTROL_STATUS: 999 } h && h.CONTROL_END_TIME == ended && !h.CONTROL_REMARK.Contains("zhang"), "已经完成的控制单：再写什么状态都不动，历史也不重写");
    int f = await AddOrder("F", 7);
    Check(await Tell(w => w.VehicleExecuteTask(f)) && !await Tell(w => w.ExecuteTask(f)) && await Tell(w => w.VehicleCompleteTask(f)) && !await Tell(w => w.VehicleExecuteTask(f)) && await Tell(w => w.CancelTask(f, "li")) && !await Tell(w => w.CancelTask(f, null))
        && await History(f) is { CONTROL_STATUS: 900 } hf && hf.CONTROL_REMARK.Contains("li"), "11 → 10、12 → 11 不往回改；取消两次，取消人不被盖掉");

    // ---------- 拆单写到一半出错 ----------
    int b = await AddOrder("B");
    await using (await BreakAsync(localDb, "T_DEVICE_TASK", "1 = 1"))
        Check(await Generate() != null && await State(b) == "控制单 0，指令 ，历史 ，四向车单 ", $"拆单写到一半出错：控制单还是 0，指令没留下（{await State(b)}）");
    await Generate();
    Check(await State(b) == "控制单 7，指令 Ready，历史 ，四向车单 ", $"下一轮自动再拆（{await State(b)}）");

    // ---------- 取消整单、完成整单 ----------
    int bLeg = (await Legs(b))[0].TASK_ID;
    await using (await BreakAsync(wmsDb, "IO_CONTROL", "EXISTS (SELECT 1 FROM inserted WHERE CONTROL_STATUS = 900)"))
        Check(await RunAsync(new ManualDeleteCommand { Id = -bLeg, Operator = "wang" }) != null && await State(b) == "控制单 7，指令 Ready，历史 ，四向车单 ", $"取消整单写到一半出错：指令还在，控制单没动（{await State(b)}）");
    await Send(); await Take();
    Check(await RunAsync(new ManualDeleteCommand { Id = -bLeg, Operator = "wang" }) == null && await State(b) == "控制单 900，指令 ，历史 900，四向车单 900" && (await History(b)).CONTROL_REMARK.Contains("wang"), $"取消整单：指令、控制单、四向车单一起（{await State(b)}）");
    var bCar = Car((await Cars(b))[0]);
    await kernel.CancelledAsync(bCar); await kernel.CancelledAsync(bCar);
    Check(await State(b) == "控制单 900，指令 ，历史 900，四向车单 " && (await History(b)).CONTROL_REMARK.Contains("wang"), "内核随后收尾：删掉四向车单，不再动控制单和历史");

    int c1 = await AddOrder("C");
    await Generate(); await Send(); await Take();
    var cCar = Car((await Cars(c1))[0]);
    await using (await BreakAsync(localDb, "rms_tasks", "EXISTS (SELECT 1 FROM deleted) AND NOT EXISTS (SELECT 1 FROM inserted)"))
        Check(await Fails(() => kernel.CancelledAsync(cCar with { Remark = "取消人：zhao" })) && await State(c1) == "控制单 7，指令 Running，历史 ，四向车单 0", $"内核取消写到一半出错：两边都没留下（{await State(c1)}）");
    await kernel.CancelledAsync(cCar with { Remark = "取消人：zhao" });
    Check(await State(c1) == "控制单 900，指令 ，历史 900，四向车单 " && (await History(c1)).CONTROL_REMARK.Contains("zhao"), $"内核取消重做：一次收完（{await State(c1)}）");

    int d = await AddOrder("D");
    await Generate(); await Send(); await Take();
    int dLeg = (await Legs(d))[0].TASK_ID;
    await using (await BreakAsync(wmsDb, "IO_CONTROL", "EXISTS (SELECT 1 FROM inserted WHERE CONTROL_STATUS = 999)"))
        Check(await RunAsync(new ManualCompleteCommand { Id = -dLeg, Operator = "wu" }) != null && await State(d) == "控制单 7，指令 Running，历史 ，四向车单 0", $"人工完成写到一半出错：两边都没留下（{await State(d)}）");
    Check(await RunAsync(new ManualCompleteCommand { Id = -dLeg, Operator = "wu" }) == null && await State(d) == "控制单 999，指令 ，历史 999，四向车单 901", $"人工完成整单（{await State(d)}）");
    long dNo = (await Cars(d))[0].Task_no;
    Check(!await WriteAsync(s => s.GetRequiredService<Kean.Domain.Device.Repositories.IRMSTaskRepository>().updateRmsStatusBayHand(dNo, 900)) && (await Cars(d))[0].status == 901, "已经人工完成的四向车单：再点取消盖不掉");

    // ---------- 写完两边、提交之前断库 ----------
    int e = await AddOrder("E");
    await Generate();
    var cut = await Fails(() => WriteAsync(async s =>
    {
        await s.GetRequiredService<IWmsClient>().CompleteTask(e, null);
        await s.GetRequiredService<Kean.Domain.Device.Repositories.IInstructionRepository>().DeleteInstruction((await Legs2(s, e)).Select(l => l.TASK_ID).ToArray());
        short spid = (short)(await s.GetRequiredService<IDefaultDb>().Context.QueryAsync<short>("SELECT @@SPID")).Single();
        await SqlAsync($"KILL {spid}");
        return 0;
    }));
    static async Task<IEnumerable<T_DEVICE_TASK>> Legs2(IServiceProvider s, int id) => await s.GetRequiredService<IDefaultDb>().From<T_DEVICE_TASK>().Where(t => t.TASK_GROUP == id).Select();
    Check(cut && await State(e) == "控制单 7，指令 Ready，历史 ，四向车单 ", $"两边都写了、提交前连接断开：两边都没留下（{await State(e)}）");

    // ---------- 并发：同一张单几边同时动手，只有一边算数，不会互相等死 ----------
    var clock = System.Diagnostics.Stopwatch.StartNew();
    const int Rounds = 15;
    var ids = new List<int>();
    for (int i = 0; i < Rounds; i++) ids.Add(await AddOrder("P" + i));
    await Task.WhenAll(Generate(), Generate(), Generate());
    await Generate();
    await Task.WhenAll(Send(), Send(), Take(), Take());
    await Send(); await Take();
    int doubled = 0;
    foreach (int id in ids) if ((await Legs(id)).Count != 1 || (await Cars(id)).Count != 1) doubled++;
    Check(doubled == 0, $"并发拆单、发送、取单 {Rounds} 张：每张单只有一条指令、一张四向车单（不对的 {doubled} 张）");

    // 人工完成、取消、内核收尾、回告开始、自动完成同时来；抢输的报错或被拒，不算数
    var said = new System.Collections.Concurrent.ConcurrentDictionary<int, List<string>>();
    var works = new List<Func<Task>>();
    foreach (var (id, i) in ids.Select((id, i) => (id, i)))
    {
        int legId = (await Legs(id))[0].TASK_ID;
        var row = Car((await Cars(id))[0]);
        var list = said[id] = [];
        async Task Do(string who, Func<Task<string>> run) { string r = await run(); lock (list) list.Add($"{who}：{r ?? "成"}"); }
        works.Add(() => Do("人工完成", () => RunAsync(new ManualCompleteCommand { Id = -legId, Operator = "x" })));
        works.Add(() => Do("取消整单", () => RunAsync(new ManualDeleteCommand { Id = -legId, Operator = "y" })));
        works.Add(() => Do("回告开始", () => Try(() => kernel.StartedAsync(row))));
        works.Add(() => Do(i % 2 == 0 ? "放货收尾" : "内核取消", () => Try(() => i % 2 == 0 ? kernel.FinishAsync(row, 7) : kernel.CancelledAsync(row))));
    }
    works.Add(() => Finish()); works.Add(() => Finish());
    await Task.WhenAll(works.Select(w => Task.Run(w)));
    var ends = new List<string>();
    int mixed = 0;
    await Finish();
    foreach (int id in ids)
    {
        var (order, his, legs, cars) = (await Order(id), await History(id), await Legs(id), await Cars(id));
        ends.Add(order.CONTROL_STATUS >= 900 ? $"{order.CONTROL_STATUS}" : "没收完");
        // 结束了的：历史一致、没有指令；没结束的（几边都没抢到）：指令和四向车单都还在，能接着点
        if (order.CONTROL_STATUS >= 900 ? his?.CONTROL_STATUS == order.CONTROL_STATUS && legs.Count == 0 : his == null && legs.Count == 1 && cars.Count == 1) continue;
        mixed++;
        Console.WriteLine($"  单 {id}：{await State(id)}；{string.Join("；", said[id])}");
    }
    Check(mixed == 0, $"并发完成、取消、收尾 {Rounds} 张：控制单、历史、指令都对得上（{string.Join("，", ends.GroupBy(x => x).Select(g => $"{g.Key} {g.Count()} 张"))}；用时 {clock.Elapsed.TotalSeconds:F1} 秒）");

    // WMS 那边别的程序锁着这一行：等它放开再写，两边一起成
    int g = await AddOrder("G");
    await using (var other = new SqlConnection(To(wmsDb)))
    {
        await other.OpenAsync();
        await using var tx = (SqlTransaction)await other.BeginTransactionAsync();
        await using (var hold = new SqlCommand($"UPDATE dbo.IO_CONTROL SET CONTROL_BATCH = 'x' WHERE CONTROL_ID = {g}", other, tx)) await hold.ExecuteNonQueryAsync();
        var waiting = Generate();
        await Task.Delay(500);
        bool waits = !waiting.IsCompleted;
        await tx.CommitAsync();
        Check(waits && await waiting == null && await State(g) == "控制单 7，指令 Ready，历史 ，四向车单 ", $"WMS 锁着这一行：等它放开，两边一起写成（{await State(g)}）");
    }

    // ---------- 断连接、列宽、同时收尾（第五轮第 3 轮） ----------
    if (await Try(() => ConnectionChecks.CutAsync(sp, Check, SqlAsync)) is { } stuck) Check(false, $"写到一半断连接：这条通道后面都坏了（{stuck}）");
    await ConnectionChecks.WidthAsync(sp, Check, To(localDb), AddOrder, Generate, Legs);
    int r1 = await AddOrder("R1"), r2 = await AddOrder("R2");
    await Generate(); await Send(); await Take();
    await ConnectionChecks.RowsAsync(sp, Check, To(localDb), (await Cars(r1))[0], (await Legs(r1))[0].TASK_ID, (await Cars(r2))[0]);
    await ConnectionChecks.LoadsAsync(sp, Check);
    await ConnectionChecks.DevicesAsync(sp, Check, SqlAsync, $"[{localDb}].dbo.");
    await ConnectionChecks.RecentAsync(sp, Check, AddOrder);
    await AccessChecks.RunAsync(sp, Check);

    // ---------- 写到一半撞上死锁：整件事都不留下，不会只留后半截（R6-01） ----------
    int dl = await AddOrder("DL");
    await Generate(); await Send(); await Take();
    var dlCar = Car((await Cars(dl))[0]);
    await using (var other = new SqlConnection(To(localDb)))
    {
        await other.OpenAsync();
        async Task Run(string sql, SqlTransaction t) { await using var c = new SqlCommand(sql, other, t); await c.ExecuteNonQueryAsync(); }
        await Run("SET DEADLOCK_PRIORITY HIGH", null);
        await using var tx = (SqlTransaction)await other.BeginTransactionAsync();
        await Run("SELECT TOP 1 1 FROM dbo.IO_CONTROL_HIS WITH (TABLOCKX, HOLDLOCK)", tx);
        var cancelling = Task.Run(() => Fails(() => kernel.CancelledAsync(dlCar)));
        await Task.Delay(700);   // 它已经改了控制单，在等历史表
        await Run($"UPDATE [{wmsDb}].dbo.IO_CONTROL SET CONTROL_BATCH = 'x' WHERE CONTROL_ID = {dl}", tx);
        await tx.RollbackAsync();
        Check(await cancelling && await State(dl) == "控制单 7，指令 Running，历史 ，四向车单 0", $"内核取消写到一半被选为死锁牺牲者：两边都没留下（{await State(dl)}）");
    }
    await kernel.CancelledAsync(dlCar);
    Check(await State(dl) == "控制单 900，指令 ，历史 900，四向车单 ", $"再做一遍就收完（{await State(dl)}）");
    int sg = await AddOrder("SG");
    await Generate();
    int sgLeg = (await Legs(sg))[0].TASK_ID;
    await using (await BreakAsync(localDb, "business_flow_segment", "1 = 1"))
        Check(await RunAsync(new ManualDeleteCommand { Id = -sgLeg, Operator = "w" }) != null && await State(sg) == "控制单 7，指令 Ready，历史 ，四向车单 ", $"留痕写不进：整件事不做，说明原因，不吞掉（{await State(sg)}）");

    await HistoryChecks.MapAsync(sp, Check, AddOrder, async () => { await Generate(); await Send(); await Take(); }, async id => (await Cars(id))[0], async id => (await Legs(id))[0].TASK_ID, id => RunAsync(new ManualDeleteCommand { Id = -id, Operator = "map" }));

    int mc = await AddOrder("MC");
    await Generate(); await Send(); await Take();
    await RunAsync(new ManualCompleteCommand { Id = -(await Legs(mc))[0].TASK_ID, Operator = "sun" });
    Check((await History(mc)).CONTROL_REMARK == "完成人：sun", $"人工完成整单：控制单历史里有完成人（{(await History(mc)).CONTROL_REMARK}）");
    int mx = await AddOrder("MX");
    await Generate(); await Send(); await Take();
    await RunAsync(new ManualDeleteCommand { Id = -(await Legs(mx))[0].TASK_ID, Operator = "li" });
    var mxCar = Car((await Cars(mx))[0]);
    await kernel.CancelledAsync(mxCar);
    var vehicleHis = await InAsync(async s => (await s.GetRequiredService<IDefaultDb>().From<rms_tasks_his>().Select()).ToList());
    Check(vehicleHis.Single(h => h.Relative_task_no == mx) is { status: 900, remark: "取消人：li" }, "取消整单：四向车任务历史里也有取消人");
    // 同一个任务号用两次：第二张单的开始时间、留痕里的作业号都是自己的
    var again = new List<(DateTime? Start, string Job, string Kept)>();
    for (int turn = 0; turn < 2; turn++)
    {
        int id = await AddOrder("RE" + turn);
        await Generate(); await Send(); await Take();
        var one = (await Cars(id))[0];
        long rowId = one.Task_id; int legId = (await Legs(id))[0].TASK_ID; string job = Kean.Domain.Kernel.Legacy.BusinessBridge.JobIdOf(Car(one) with { TaskNo = 7777 });
        await WriteAsync(async s =>
        {
            var db = s.GetRequiredService<IDefaultDb>();
            await db.From<rms_tasks>().Where(t => t.Task_id == rowId).Update(new { Task_no = 7777L, job_id = job, Rms_Id = 7, remark = "{\"code\":\"lane.blocked\"}" });
            await db.From<T_DEVICE_TASK>().Where(t => t.TASK_ID == legId).Update(new { TASK_NUMBER = 7777 });
            var at = DateTime.UtcNow.AddHours(turn - 5);
            await db.From<device_task_his>().Add(new() { task_id = 7000 + turn, site_id = "SXC", rms_id = 7, route_id = "R", kind = "Straight", state = "Completed", wire_command_id = "W", command_payload_json = "{}", payload_hash = [1], job_id = job, created_at_utc = at, updated_at_utc = at });
            return 0;
        });
        await kernel.FinishAsync(Car((await Cars(id))[0]), 7);
        await Finish();
        var h2 = (await InAsync(async s => (await s.GetRequiredService<IDefaultDb>().From<rms_tasks_his>().Select()).ToList())).Single(h => h.Task_id == rowId);
        var kept = (await InAsync(async s => (await s.GetRequiredService<IDefaultDb>().From<business_flow_segment>().Select()).ToList())).Single(x => x.control_id == id);
        again.Add((h2.start_time, h2.job_id == job && h2.remark == "-" ? "对" : "错", kept.job_id == job ? "对" : "错"));
    }
    Check(again.All(x => x is { Job: "对", Kept: "对" }) && (again[1].Start - again[0].Start)?.TotalHours is > 0.9 and < 1.1, $"任务号用两次：开始时间、留痕的作业号都是自己的，不带走上一张的（{string.Join("、", again)}）");


    // ---------- 申请、建单留痕、页面查询 ----------
    await WriteAsync(async s =>
    {
        var w = s.GetRequiredService<IWmsClient>();
        await w.ApplyTask(1, 1, "12006", new() { ["barcode"] = "TP9" }, DateTime.Now);
        await w.InsertAMTask(1, 1, "", new() { ["taskId"] = "M9", ["containerCode"] = "TP9", ["priority"] = "1", ["startNode"] = "12006", ["endNode"] = "01-08-05" }, DateTime.Now);
        return 0;
    });
    var seen = await InAsync(async s => (Apply: (await s.GetRequiredService<IWmsDb>().From<IO_CONTROL_APPLY>().Select()).Count(), His: (await s.GetRequiredService<IDefaultDb>().From<IO_CONTROL_APPLY_HIS>().Select()).Count(), Trace: (await s.GetRequiredService<IDefaultDb>().From<business_flow_trace>().Select()).Count()));
    Check(seen == (1, 1, 1), $"申请写 WMS 库，申请历史和业务留痕写本地库（{seen}）");
    await InAsync(async s =>
    {
        var q = s.GetRequiredService<Kean.Application.Query.Interfaces.IDeviceService>();
        var open = (await q.GetControlList(null, null, null, null, null, null, true, null, null, null, null, null, null, "~controlID", 0, 50)).ToList();
        int count = await q.GetControlCount(null, null, null, null, null, null, true, null, null, null, null, null, null, null, null, null);
        Check(open.Count == count && open.Any(o => o.controlID == g && o.beginTime != null) && open.All(o => o.controlID != a), $"业务任务页：直接读 WMS 的 IO_CONTROL，只列没完结的（{count} 张）");
        await q.GetControlHisList(null, null, null, null, null, null, null, null, null, null, null, null, null, 0, 10);
        Check((await q.GetApplyHisList(null, null, null, null, 0, 10)).Count() == 1, "扫码申请历史：读本地库");
        var today = DateOnly.FromDateTime(DateTime.Now);
        var orders = await s.GetRequiredService<IHistoryQuery>().GetOrdersAsync(today, today, default);
        Check(orders.Items.Any(o => o.ControlId == a), $"业务单据历史：读本地库（{orders.Items.Count} 张）");
        var counts = await s.GetRequiredService<IDailyTaskReadModel>().CountCompletedAsync("SXC", DateTime.Today, DateTime.Today.AddDays(1), default);
        Check(counts.Relocation == orders.Items.Count(o => o.Status == 999), $"日报：实时表在 WMS 库，历史在本地库，不重复算（移库 {counts.Relocation}）");
        var flow = await s.GetRequiredService<IBusinessFlowQuery>().GetRecentAsync("SXC", TimeZoneInfo.Local, 100, default);
        Check(flow.Items.Count > 0, $"业务任务流：两个库拼起来（{flow.Items.Count} 张）");
        return 0;
    });

    // ---------- 按保留天数清理 ----------
    await HistoryChecks.CleanAsync(sp, Check, AddOrder, table => BreakAsync(localDb, table, "EXISTS (SELECT 1 FROM deleted)"));
}
catch (Exception ex) { failed++; Console.WriteLine($"未通过，中途出错：{ex.GetBaseException().Message}\n{string.Join("\n", ex.StackTrace!.Split((char)10).Where(l => l.Contains("Program.cs")).Take(3))}"); }
finally
{
    SqlConnection.ClearAllPools();
    foreach (var db in made)
    {
        if (!db.StartsWith(Prefix) || db.Equals(origin.InitialCatalog, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException($"不是临时库，不删：{db}");
        await SqlAsync($"ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]");
    }
    Console.WriteLine($"临时库已删除：{string.Join("、", made)}");
}
return failed;

static async Task<bool> Fails(Func<Task> run) { try { await run(); return false; } catch { return true; } }
static async Task<string> Try(Func<Task> run) { try { await run(); return null; } catch (Exception ex) { return "抛错：" + ex.GetBaseException().Message; } }

/// <summary>内核停着：没有车归它管</summary>
public class Stopped : DispatchProxy
{
    protected override object Invoke(MethodInfo m, object[] a) => m!.ReturnType == typeof(Task) ? Task.CompletedTask : m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
}
sealed class Undo(Func<Task> undo) : IAsyncDisposable { public async ValueTask DisposeAsync() => await undo(); }
