using Kean.Domain;
using Kean.Domain.Device.Checks;
using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.EventHandlers;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Network;
using Kean.Presentation.Rest;
using MediatR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Net.Sockets;
using System.Reflection;
using static FifthRound3Tests;
using Route = Kean.Domain.Device.Models.Route;
using TcpClient = System.Net.Sockets.TcpClient;

/// <summary>第五轮第 5 轮：第一批连接出错、输送机、穿梭车、拆单，第二批接口（FifthRound5PageTests.cs）。真实处理程序，仓储和 PLC 是假的</summary>
static partial class FifthRound5Tests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        int failed = 0;
        void Verify(bool ok, string what) { try { check(ok, what); } catch (InvalidOperationException ex) { failed++; Console.WriteLine(ex.Message); } }   // 一条没过不挡后面的，最后一起报
        foreach (var run in new Func<Action<bool, string>, Task>[] { OppositeAsync, SubscribeAsync, ShellAsync, BadDeviceAsync, ScannerOfflineAsync, ClearLogicAsync, NumberChangedAsync, EnableAsync, SameRouteAsync, CheckAsync, RouteHealthAsync, RefreshAsync, RgvAsync, FaultCodeAsync, SentButLostAsync, MenusAsync, LogsAsync, ForbiddenAsync, CellGoodsAsync, OperatorAsync, BarcodeAsync, AddressAsync, StopOrderAsync, AcceptAsync })
            try { await run(Verify); }
            catch (Exception ex) { failed++; Console.WriteLine($"未通过 {run.Method.Name} 出错：{ex.GetBaseException().Message}"); }
        check(failed == 0, $"第五轮第 5 轮（{failed} 条没过）");
    }

    // ---------- 假的 PLC、仓储 ----------

    private static T Fake<T>(Func<string, object[], object> call) where T : class => FifthRound3Tests.Fake<T>(call);

    private sealed class Plc : SiemensPlcConnection
    {
        public readonly Dictionary<string, byte[]> Frames = [];   // 没有的 = 读不到（抛错），null = 读到空值
        public readonly List<string> Written = [];
        public Action<string> OnWrite;
        public override Task Open() => Task.CompletedTask;
        public override Task Close() => Task.CompletedTask;
        public override Task<byte[]> Read(string device) => Frames.TryGetValue(device, out var f) ? Task.FromResult(f) : Task.FromException<byte[]>(new TimeoutException("测试：PLC 断线"));
        public override Task Write(string device, byte[] data) { Written.Add($"{device}:{data[0]}"); OnWrite?.Invoke(device); return Task.CompletedTask; }
    }

    private static Device Conveyor(string id, bool connected = true) => new()
    {
        Id = id, Enabled = true, Type = DeviceType.Conveyor, Driver = typeof(ConveyorStandardDriver), Locked = [], Routes = [], Data = [],
        Parameter = connected ? new JObject { ["connection"] = "SiemensPlcConnection", ["server"] = "S", ["loadSensor"] = 1 } : new JObject { ["loadSensor"] = 1 },
    };
    private static byte[] Belt(byte state = 0, bool goods = false, int number = 0) => [0, state, (byte)(number >> 8), (byte)number, (byte)(goods ? 1 : 0), 0, 0, 0, 0, 0];

    private static IServiceProvider Services(Plc plc, IDeviceRepository devices, IInstructionRepository instructions = null, ICellCommonRepository cells = null) => Fake<IServiceProvider>((_, a) => a[0] switch
    {
        Type t when t == typeof(SiemensPlcConnection) => plc,
        Type t when t == typeof(IDeviceRepository) => devices,
        Type t when t == typeof(IInstructionRepository) => instructions,
        Type t when t == typeof(ICellCommonRepository) => cells,
        _ => null,
    });

    private static Task Handle<T>(object handler, T command) where T : IRequest => ((IRequestHandler<T>)handler).Handle(command, default);
    private static ICommandBus Bus(List<string> notes) => Fake<ICommandBus>((m, a) => { if (m == "Notify" && a.Length > 2) notes.Add($"{a[1]} {a[2]}"); return Task.CompletedTask; });
    private static readonly Kean.Domain.INotification NoNotes = new Notification();

    // ---------- R9-02 ----------

    /// <summary>连上 OPC 后逐台订阅时出错：异常不逃出去（逃出去整个后端就退出），写明是哪台设备哪个点位，后面的照订</summary>
    private static async Task SubscribeAsync(Action<bool, string> check)
    {
        var log = new Log();
        var plc = new Kean.Infrastructure.Connection.SiemensPlcConnection(log.For<Kean.Infrastructure.Connection.SiemensPlcConnection>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Connections:OpcUa:S"] = "opc.tcp://127.0.0.1:1" }).Build())
        { Device = new Dictionary<string, JObject> { ["A"] = new() { ["server"] = "S", ["readTag"] = "DB2.1" }, ["B"] = new() { ["server"] = "S", ["readTag"] = "DB2.2" } } };
        await plc.Open();   // 连不上，后台一直重试
        var client = ((Dictionary<string, OpcUaClient>)Private(plc, "_opcUaClient"))["S"];
        var connected = (System.EventHandler<OpcUaEventArgs>)Private(client, "ConnectSuccess");
        var escaped = new Escaped();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(escaped);
        try { connected.Invoke(client, new OpcUaEventArgs()); }   // 当作刚连上又断了：会话是空的，订阅必出错
        finally { SynchronizationContext.SetSynchronizationContext(before); }
        await Task.Delay(100);
        check(escaped.Errors.IsEmpty, $"订阅出错：异常不逃到线程池（{string.Join("；", escaped.Errors)}）");
        check(log.Errors.Any(e => e.Contains("【A】") && e.Contains("DB2.1")) && log.Errors.Any(e => e.Contains("【B】") && e.Contains("DB2.2")), $"订阅出错：每台写明点位，一台没订上接着订下一台（{string.Join("；", log.Errors.Where(e => e.Contains('【')))}）");
        await plc.Close();
    }
    private static object Private(object o, string name) => o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o);
    private sealed class Escaped : SynchronizationContext
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Errors = new();
        public override void Post(SendOrPostCallback d, object state) { try { d(state); } catch (Exception ex) { Errors.Enqueue(ex.GetBaseException().Message); } }
    }

    // ---------- R9-03 ----------

    /// <summary>车接入那一刻出错：只丢这一个连接，后面的车照样连得上。旧版这里会让整个进程退出，所以放在最后</summary>
    private static async Task AcceptAsync(Action<bool, string> check)
    {
        using var probe = new TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start(); int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        using var server = new TcpServer("127.0.0.1", port);
        int accepted = 0;
        server.ClientConnected += (_, _) => { if (Interlocked.Increment(ref accepted) == 1) throw new SocketException((int)SocketError.ConnectionReset); };
        await server.Open();
        for (int i = 0; i < 100; i++)   // 连上马上断（发 RST），再混一些
        {
            using var c = new TcpClient { LingerState = new LingerOption(true, 0) };
            await c.ConnectAsync("127.0.0.1", port);
        }
        for (int i = 0; i < 100 && accepted < 2; i++) await Task.Delay(20);
        int before = accepted;
        using var last = new TcpClient();
        await last.ConnectAsync("127.0.0.1", port);
        for (int i = 0; i < 100 && accepted == before; i++) await Task.Delay(20);
        check(accepted > before, $"接入时出错、连上马上断 100 次：后端不退出，后面的车照样连得上（接入 {accepted} 次）");
    }

    // ---------- R9-10 ----------

    private sealed class Broken(bool atOnce) : Microsoft.Extensions.Hosting.BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken) { if (!atOnce) await Task.Yield(); throw new TimeoutException("测试：启动时库连不上"); }
    }

    /// <summary>后台服务里面的任务出错停了：要有错误日志，也不连累宿主</summary>
    private static async Task ShellAsync(Action<bool, string> check)
    {
        foreach (bool atOnce in new[] { false, true })
        {
            var log = new Log();
            var shell = new BackgroundService<Broken>(new ServiceCollection().AddScoped(_ => new Broken(atOnce)).BuildServiceProvider(), log.For<BackgroundService<Broken>>());
            bool started = true;
            try { await shell.StartAsync(default); } catch (TimeoutException) { started = false; }
            await Task.Delay(50);
            check(started && log.Errors.Count == 1 && log.Errors.Single() is var e && e.Contains("Broken") && e.Contains("库连不上"), $"后台服务{(atOnce ? "一启动就" : "启动后")}出错：写错误日志，别的服务照常启动（{string.Join("；", log.Errors)}）");
        }
        var idle = new Kean.Presentation.Rest.Backgrounds.SiemensPlcBackground(null);
        bool stopped = true;
        try { await idle.StopAsync(default); } catch (NullReferenceException) { stopped = false; }
        check(stopped, "PLC 连接没建起来时停机：不再报空引用");
    }

    /// <summary>某台设备配置坏：只跳过它</summary>
    private static async Task BadDeviceAsync(Action<bool, string> check)
    {
        var log = new Log();
        var bad = Conveyor("BAD"); bad.Driver = null;
        var devices = Fake<IDeviceRepository>((_, _) => Task.FromResult<IEnumerable<Device>>([bad, Conveyor("12004")]));
        var command = new AutoConnectCommand { ConnectionType = nameof(SiemensPlcConnection) };
        string error = "";
        try { await Handle(New(typeof(AutoConnectCommandHandler), log, Services(new Plc(), devices), devices, NoNotes, Bus([])), command); } catch (Exception ex) { error = ex.GetBaseException().Message; }
        check(error == "" && command.DeviceConnection?.Device.Keys.SequenceEqual(["12004"]) == true && log.Errors.Any(e => e.Contains("【BAD】")), $"驱动名写错的设备：跳过它并写明是哪台，别的照常连（{error}{string.Join("；", log.Errors)}）");

        var lost = new Kean.Infrastructure.Connection.SiemensPlcConnection(log.For<Kean.Infrastructure.Connection.SiemensPlcConnection>(), new ConfigurationBuilder().Build()) { Device = new Dictionary<string, JObject> { ["NOSERVER"] = [] } };
        try { await lost.Open(); } catch (Exception ex) { error = ex.GetBaseException().Message; }
        check(error == "" && log.Errors.Any(e => e.Contains("【NOSERVER】")), $"参数里漏了 server 的设备：跳过它并写明是哪台（{error}）");
        await lost.Close();
    }

    // ---------- R9-11 ----------

    /// <summary>扫码器刚扫完就掉线，来了空值：没有应答可写，不能空引用</summary>
    private static async Task ScannerOfflineAsync(Action<bool, string> check)
    {
        var scanner = new Device { Id = "17102", Type = DeviceType.Scanner, Driver = typeof(ScannerStandardDriver), Parameter = [], Data = new JObject { ["kind"] = 7, ["flag"] = 1 }, Routes = [], Locked = [] };
        var devices = Fake<IDeviceRepository>((m, _) => m == "GetDevice" ? Task.FromResult(scanner) : Task.CompletedTask);
        foreach (bool offline in new[] { true, false })
        {
            var frame = new byte[30]; frame[0] = 1;
            var command = new AutoReceiveCommand { Device = "17102", Data = offline ? null : frame };
            string error = "";
            try { await Handle(New(typeof(AutoReceiveCommandHandler), new Log(), Services(new Plc(), devices), devices, new Notification(), Bus([])), command); } catch (Exception ex) { error = ex.GetBaseException().Message; }
            check(error == "" && command.Acknowledgment is null == offline, offline ? $"扫码器刚扫完就掉线：照常记成离线，不堵住后面的扫码（{error}）" : "扫码器正常扫码：照常写应答");
        }
    }

    // ---------- R9-12、R9-31 ----------

    private static AutoReceiveSuccessEvent Report(string device, DeviceState was, DeviceState now, int number, int before = 0) =>
        new() { Device = new Device { Id = device, State = was, Instruction = before, Routes = [], Parameter = [], Locked = [] }, State = now, Instruction = number };

    /// <summary>漏掉了“运行”、直接收到“完成”：起点的逻辑有货也要清；收到过“运行”的不再清第二次</summary>
    private static async Task ClearLogicAsync(Action<bool, string> check)
    {
        async Task<string> Run(Instruction i, string reporter, DeviceState was, DeviceState now)
        {
            var done = new List<string>();
            i.Task = 88;
            var instructions = Fake<IInstructionRepository>((_, _) => Task.FromResult(i));
            var cells = Fake<ICellCommonRepository>((_, a) => { done.Add($"{((bool)a[1] ? "标" : "清")}{a[0]}"); return Task.FromResult(true); });
            await ((INotificationHandler<AutoReceiveSuccessEvent>)New(typeof(AutoReceiveSuccessEventHandler_ClearLogic), new Log(), instructions, cells)).Handle(Report(reporter, was, now, 3001), default);
            return string.Join("、", done);
        }
        Instruction Belt(string at = null) => new() { Type = InstructionType.ConveyorSend, OriginalDevice = "X2032", DestinationDevice = "12006", currentLocation = at };
        Instruction Pick(string at = null) => new() { Type = InstructionType.RgvPickup, OriginalDevice = "11001", DestinationDevice = "12004", currentLocation = at };
        var r = await Run(Belt(), "12006", DeviceState.Offline, DeviceState.Finished);
        check(r == "清X2032", $"货在路上时断过，恢复后直接收到完成：清起点站台的逻辑有货（{r}）");
        r = await Run(Pick(), "11001", DeviceState.Offline, DeviceState.Finished);
        check(r == "清12004", $"穿梭车取货时断过，直接收到完成：清取货站台（{r}）");
        r = await Run(Belt("12006"), "12006", DeviceState.Running, DeviceState.Finished) + await Run(Belt("12006"), "12006", DeviceState.Offline, DeviceState.Finished) + await Run(Pick("11001"), "11001", DeviceState.Running, DeviceState.Finished);
        check(r == "", $"运行时已经清过的，完成时不再清：站台上可能已经放了下一托（{r}）");
        r = await Run(Belt(), "X2032", DeviceState.Running, DeviceState.Finished);
        check(r == "", $"起点设备自己报完成：货还没被接走，不清（{r}）");
        r = await Run(Belt(), "12006", DeviceState.Idle, DeviceState.Running);
        check(r == "清X2032", $"正常收到运行：照旧清（{r}）");
        r = await Run(new Instruction { Type = InstructionType.RgvSend, OriginalDevice = "11001", DestinationDevice = "12006" }, "11001", DeviceState.Running, DeviceState.Finished);
        check(r == "标12006", $"穿梭车送完货：照旧标逻辑有货（{r}）");
    }

    /// <summary>状态没变、只换了指令号：新的这条也要记完成</summary>
    private static async Task NumberChangedAsync(Action<bool, string> check)
    {
        async Task<int> Run(int number, int before)
        {
            int completed = 0;
            var step = new Instruction { Id = 2, Task = 88, Type = InstructionType.ConveyorSend, OriginalDevice = "12004", State = InstructionState.Sent };
            var instructions = Fake<IInstructionRepository>((m, a) =>
            {
                if (m == "UpdateState" && (InstructionState)a[1] == InstructionState.Completed) completed++;
                return m switch { "GetInstruction" => Task.FromResult(step), "GetInstructions" => Task.FromResult<IEnumerable<Instruction>>([step]), "UpdateState" => Task.FromResult(true), _ => Task.CompletedTask };
            });
            var devices = Fake<IDeviceRepository>((_, _) => Task.CompletedTask);
            await ((INotificationHandler<AutoReceiveSuccessEvent>)New(typeof(AutoReceiveSuccessEventHandler_Instruction), new Log(), instructions, devices)).Handle(Report("12004", DeviceState.Finished, DeviceState.Finished, number, before), default);
            return completed;
        }
        check(await Run(3002, 3001) == 1, "从“上一条完成”直接到“下一条完成”：下一条也记完成");
        check(await Run(3001, 3001) == 0, "同一条完成重复报：不再处理");
    }

    // ---------- R9-13 ----------

    /// <summary>PLC 断线时启停设备：照样生效</summary>
    private static async Task EnableAsync(Action<bool, string> check)
    {
        foreach (var (what, connected, read) in new[] { ("PLC 断线", true, false), ("没配连接", false, false), ("报文长度不对", true, true) })
        {
            var (calls, notes, shown) = (new List<string>(), new List<string>(), new List<Data>());
            var device = Conveyor("12004", connected);
            var devices = Fake<IDeviceRepository>((m, _) => { calls.Add(m); return m == "GetDevice" ? Task.FromResult(device) : Task.CompletedTask; });
            var plc = new Plc();
            if (read) plc.Frames["12004"] = [0, 0];
            var pages = Fake<ISocketConnection>((_, a) => { shown.Add((Data)a[1]); return Task.CompletedTask; });
            string error = "";
            try { await Handle(New(typeof(ManualEnableCommandHandler), new Log(), Services(plc, devices), devices, Bus(notes), pages), new ManualEnableCommand { Device = "12004", Enabled = false }); } catch (Exception ex) { error = ex.GetBaseException().Message; }
            check(error == "" && notes.Count == 0 && calls.Contains("DisableDevice") && shown is [var d] && d.State == (connected ? DeviceState.Offline : DeviceState.Idle) && d.Value<bool>("enabled") == false,
                $"{what}时停用设备：照样停用，不撤销，页面刷新成{(connected ? "离线" : "库里的状态")}（{error}{string.Join("；", notes)}）");
        }
        // 停用、启用提升机：同时告诉内核；内核没做成的，点的人看到原因，页面不刷新；内核没运行、不是提升机的不告诉（第六轮 R13-01）
        foreach (var (what, type, active, done) in new[] { ("内核做成了", DeviceType.Elevator, true, true), ("内核没做成", DeviceType.Elevator, true, false), ("内核没运行", DeviceType.Elevator, false, true), ("输送机", DeviceType.Conveyor, true, true) })
            foreach (bool enabled in new[] { false, true })
            {
                var (calls, notes, shown, told) = (new List<string>(), new List<string>(), new List<Data>(), new List<string>());
                var device = Conveyor("15001", false);
                device.Type = type;
                var devices = Fake<IDeviceRepository>((m, _) => { calls.Add(m); return m == "GetDevice" ? Task.FromResult(device) : Task.CompletedTask; });
                var pages = Fake<ISocketConnection>((_, a) => { shown.Add((Data)a[1]); return Task.CompletedTask; });
                var kernel = Fake<Kean.Domain.Shared.IKernelManualPort>((m, a) => m == "get_IsActive" ? active : m == "Execute" ? Record(a) : null);
                object Record(object[] a) { told.Add($"{a[0]} {a[2]} {a[4]}"); return Task.FromResult((done, done ? "已执行" : "库慢")); }
                await Handle(New(typeof(ManualEnableCommandHandler), new Log(), Services(new Plc(), devices), devices, Bus(notes), pages, kernel), new ManualEnableCommand { Device = "15001", Enabled = enabled, Operator = "shk" });
                bool tell = type == DeviceType.Elevator && active;
                check(calls.Contains(enabled ? "EnableDevice" : "DisableDevice") && (tell ? told is [var t] && t == $"{(enabled ? "EnableLift" : "DisableLift")} 15001 shk" : told.Count == 0)
                    && (done ? notes.Count == 0 && shown.Count == 1 : notes is [var n] && n.Contains("库慢") && shown.Count == 0), $"{(enabled ? "启用" : "停用")}提升机，{what}：告诉内核 {told.Count} 次，{(notes.Count == 0 ? "没有提示" : notes[0])}");
            }
    }

    // ---------- R9-14 ----------

    private static Route Edge(int id, string a, string b, int weight = 10) => new() { Id = id, Start = a, End = b, Weight = weight, Enabled = true, Healthy = true };

    /// <summary>起终点相同的路线：算得出路，用权重小的；没有重复时选路不变</summary>
    private static async Task SameRouteAsync(Action<bool, string> check)
    {
        async Task<string> Find(Log log, params Route[] routes)
        {
            var devices = Fake<IDeviceRepository>((m, _) => m == "GetRoutes" ? Task.FromResult<IEnumerable<Route>>(routes) : Task.FromResult<IEnumerable<Device>>([]));
            try { return string.Join("→", (await ((RouteStrategy)New(typeof(RouteStrategy_Dijkstra), log, devices)).FindRoutes("1", "4")).Select(r => r.Id)); }
            catch (Exception ex) { return ex.GetBaseException().Message; }
        }
        var log = new Log();
        var path = await Find(log, Edge(1, "1", "2"), Edge(2, "2", "4", 20), Edge(3, "2", "4", 5), Edge(4, "1", "3"), Edge(5, "3", "4"));
        check(path == "1→3", $"有两条 2→4：算得出路，用权重小的那条（{path}）");
        var rnd = new Random(1);
        int same = 0;
        for (int n = 0; n < 200; n++)
        {
            // 没有重复：和逐条算最短的结果一样长
            var edges = Enumerable.Range(1, 6).SelectMany(a => Enumerable.Range(1, 6).Where(b => b != a && rnd.Next(3) > 0).Select(b => Edge(a * 10 + b, $"{a}", $"{b}", rnd.Next(1, 30)))).ToArray();
            var weights = edges.ToDictionary(e => e.Id, e => e.Weight);
            var best = Enumerable.Repeat(9999, 7).ToArray(); best[1] = 0;
            for (int k = 0; k < 6; k++) foreach (var e in edges) best[int.Parse(e.End)] = Math.Min(best[int.Parse(e.End)], best[int.Parse(e.Start)] + weights[e.Id]);
            var got = await Find(new Log(), edges);
            if (got == "" ? best[4] == 9999 : got.Split('→').Sum(i => weights[int.Parse(i)]) == best[4]) same++;
        }
        check(same == 200, $"没有重复路线：选出来的都是最短的（{same}/200）");
    }

    /// <summary>对向检查：读库出过一次错、路线后来才停用，都要照常查</summary>
    private static async Task OppositeAsync(Action<bool, string> check)
    {
        bool broken = true;
        Route[] routes = [Edge(1, "101", "102"), Edge(2, "102", "101"), Edge(3, "101", "103")];
        var a = new Instruction { Id = 1, Task = 11, Route = 1, Type = InstructionType.Customize, OriginalDevice = "101", DestinationDevice = "102", State = InstructionState.Ready };
        var c = new Instruction { Id = 3, Task = 13, Route = 3, Type = InstructionType.Customize, OriginalDevice = "101", DestinationDevice = "103", State = InstructionState.Ready };
        var b = new Instruction { Id = 2, Task = 12, Route = 2, Type = InstructionType.Customize, OriginalDevice = "102", DestinationDevice = "101", State = InstructionState.Running };
        List<Instruction> rows = [a, b, c];
        var plc = new Plc { Frames = { ["101"] = Belt() } };
        var devices = Fake<IDeviceRepository>((m, x) => m switch
        {
            "GetRoutes" or "GetAllRoutes" when broken => throw new TimeoutException("测试：读路线超时"),
            "GetRoutes" => Task.FromResult(routes.Where(r => r.Enabled)),
            "GetAllRoutes" => Task.FromResult<IEnumerable<Route>>(routes),
            "GetRoute" => Task.FromResult<Route>(null),
            "GetDevice" => Task.FromResult(Conveyor((string)x[0])),
            _ => Task.CompletedTask,
        });
        var notes = new List<string>();
        async Task<string> Send(Instruction i)
        {
            notes.Clear(); plc.Written.Clear();
            for (var cmd = new AutoSendCommand(); cmd != null; cmd = cmd.Next)
                if (cmd.Parameter is null || cmd.Parameter.Id == i.Id)
                    try { await Handle(New(typeof(AutoSendCommandHandler), new Log(), Services(plc, devices), Bus(notes), Fake<IEventBus>((_, _) => Task.CompletedTask), NoNotes, Fake<AutoMapper.IMapper>((_, _) => null), devices, Store(rows)), cmd); }
                    catch (TimeoutException) { return "读库出错"; }
            return plc.Written.Count > 0 ? "发了" : string.Join("；", notes);
        }
        await Send(a);   // 第一次读路线就出错
        broken = false;
        string conflict = Kean.Domain.Device.ErrorEnum.对向指令冲突;
        var r = await Send(a);
        check(r.Contains(conflict), $"读路线出过一次错，恢复后：对面有指令在走，不发（{r}）");
        routes[1].Enabled = false;
        r = await Send(a);
        check(r.Contains(conflict), $"对面那条路线停用了，上面还有指令在走：不发（{r}）");
        r = await Send(c);
        check(r == "发了", $"没有对向的路线：照常发（{r}）");
        rows.Remove(b);
        r = await Send(a);
        check(r == "发了", $"对面走完了：照常发（{r}）");
    }

    private static IInstructionRepository Store(List<Instruction> rows) => Fake<IInstructionRepository>((m, a) =>
    {
        IEnumerable<Instruction> Hit() => rows.Where(i => (((string, object)[])a[0]).All(f => Equals(typeof(Instruction).GetProperty(f.Item1)!.GetValue(i), f.Item2))).ToList();
        return m switch { "GetInstructions" => Task.FromResult(a.Length == 0 || a[0] is null ? rows.ToList() : Hit()), "GetInstruction" => Task.FromResult(Hit().FirstOrDefault()), "SendInstruction" => Task.FromResult(true), _ => Task.CompletedTask };
    });

    // ---------- R9-15 ----------

    /// <summary>设备读不到字节、字节不够长：不能当成没货</summary>
    private static async Task CheckAsync(Action<bool, string> check)
    {
        var plc = new Plc { Frames = { ["1"] = Belt(), ["2"] = Belt(goods: true), ["3"] = null, ["4"] = [0, 0, 0, 0], ["6"] = Belt(1) } };
        var devices = Fake<IDeviceRepository>((_, a) => Task.FromResult(Conveyor((string)a[0], (string)a[0] != "5")));
        var cells = Fake<ICellCommonRepository>((_, a) => (string)a[0] == "2" ? throw new TimeoutException("测试：查库超时") : Task.FromResult<WCSCELL>(null));
        async Task<bool> Ok(string rule) => (await new SendCheck(Services(plc, devices, cells: cells)).Evaluate(rule)).Count == 0;
        check(await Ok("D-1;I1;J1") && !await Ok("D-2") && await Ok("D2") && !await Ok("I6") && await Ok("I-6"), "读得到的：有货、没货、空闲照常判断");
        check(!await Ok("D-3") && !await Ok("I-3") && !await Ok("J-3"), "OPC 回空值：不当成没货，取反的也不满足");
        check(!await Ok("D-4") && !await Ok("I4"), "报文不够长：不当成没货");
        check(!await Ok("D-1.12.0") && !await Ok("T-1.12.0"), "要查的字节超出报文长度：不当成没货");
        check(!await Ok("D-5") && !await Ok("I5"), "设备没配连接：不当成没货");
        check(await Ok("L-3") && !await Ok("L-2") && !await Ok("L2"), "逻辑有货看库，读不到设备不影响；查库失败不满足");
    }

    // ---------- R9-30 ----------

    /// <summary>后端启动时停用着的路线，启用后故障过一次：设备都好了要恢复健康</summary>
    private static async Task RouteHealthAsync(Action<bool, string> check)
    {
        Route[] routes = [Edge(8, "A", "B"), Edge(9, "A", "C"), Edge(10, "A", "D")];
        foreach (var r in routes[1..]) r.Healthy = false;
        routes[1].Enabled = false;
        var bad = Conveyor("D"); bad.State = DeviceState.Error; bad.Routes = [10];
        var healthy = new List<int>();
        var devices = Fake<IDeviceRepository>((m, a) =>
        {
            if (m == "UpdateRoute" && (bool)a[1]) healthy.Add((int)a[0]);
            return m switch
            {
                "GetRoutes" => Task.FromResult(routes.Where(r => r.Enabled)),
                "GetRoute" => Task.FromResult(routes.Single(r => r.Id == (int)a[0])),
                "GetDevices" => Task.FromResult<IEnumerable<Device>>(a.Length > 0 ? [bad] : [bad, new Device { Id = "A", Routes = [8, 9, 10] }, new Device { Id = "C", Routes = [9] }]),
                _ => Task.CompletedTask,
            };
        });
        async Task Recover()
        {
            var e = Report("A", DeviceState.Error, DeviceState.Idle, 0);
            e.Device.Routes = [8, 9, 10];
            await ((INotificationHandler<AutoReceiveSuccessEvent>)New(typeof(AutoReceiveSuccessEventHandler_Route), new Log(), devices)).Handle(e, default);
        }
        await Recover();
        routes[1].Enabled = true;   // 后来启用
        healthy.Clear();
        await Recover();
        check(healthy.SequenceEqual([9]), $"后来启用的路线：设备都好了就恢复健康；还有设备在故障的不恢复（恢复了 {string.Join("、", healthy)}）");
    }

    // ---------- R9-32 ----------

    /// <summary>页面刷新补上了完成：提交以后把应答写给 PLC</summary>
    private static async Task RefreshAsync(Action<bool, string> check)
    {
        foreach (byte state in new byte[] { 2, 0 })
        {
            bool committed = false, early = false;
            var plc = new Plc { Frames = { ["12004"] = Belt(state, number: 3001) } };
            plc.OnWrite = _ => early |= !committed;
            var devices = Fake<IDeviceRepository>((m, _) => m == "GetDevice" ? Task.FromResult(Conveyor("12004")) : Task.CompletedTask);
            var (service, _) = Service(new Log(), c => c is ManualRefreshCommand ? typeof(ManualRefreshCommandHandler) : typeof(AutoReceiveCommandHandler), () => committed = true, () => false,
                devices, Services(plc, devices), Fake<ISocketConnection>((_, _) => Task.CompletedTask));
            var failure = await service.RefreshDevice("12004");
            check(failure is null && !early && (state == 2 ? plc.Written.SequenceEqual(["12004:2"]) : plc.Written.Count == 0), $"页面刷新，设备报{(state == 2 ? "完成：提交以后写应答" : "空闲：不写应答")}（写了 {string.Join("、", plc.Written)}{(early ? "，提交前就写了" : "")}）");
        }
    }

    // ---------- R9-33 ----------

    /// <summary>穿梭车发指令：载货、急停用刚读到的，不用库里的旧值；送货前车上要有货</summary>
    private static async Task RgvAsync(Action<bool, string> check)
    {
        async Task<string> Send(InstructionType type, bool loaded, bool stop)
        {
            var row = new Instruction { Id = 1, Task = 11, Type = type, OriginalDevice = "11001", DestinationDevice = "12004", State = InstructionState.Ready };
            // 库里：车上状态和现读的正好相反，没有急停
            var car = new Device { Id = "11001", Enabled = true, Type = DeviceType.Rgv, Driver = typeof(RgvStandardDriver), Locked = [], Routes = [], Loaded = loaded ? 0 : 1, Data = new JObject { ["onlineStop"] = false }, Parameter = new JObject { ["connection"] = "SiemensPlcConnection" } };
            var plc = new Plc { Frames = { ["11001"] = [0, 0, 0, 0, 0, 0, 0, 9, (byte)((loaded ? 1 : 0) | (stop ? 0 : 0x40)), 0, 0, 0, 0, 0, 0, 0], ["12004"] = Belt(goods: type == InstructionType.RgvPickup) } };
            var devices = Fake<IDeviceRepository>((m, a) => m switch { "GetDevice" => Task.FromResult((string)a[0] == "11001" ? car : Conveyor((string)a[0])), "GetRoute" => Task.FromResult<Route>(null), _ when m.StartsWith("Get") => Task.FromResult<IEnumerable<Route>>([]), _ => Task.CompletedTask });
            var (notes, store) = (new List<string>(), Store([row]));
            for (var cmd = new AutoSendCommand(); cmd != null; cmd = cmd.Next)
                await Handle(New(typeof(AutoSendCommandHandler), new Log(), Services(plc, devices, store), Bus(notes), Fake<IEventBus>((_, _) => Task.CompletedTask), NoNotes, Fake<AutoMapper.IMapper>((_, _) => null), devices, store), cmd);
            return plc.Written.Count > 0 ? "发了" : string.Join("；", notes);
        }
        var r = await Send(InstructionType.RgvPickup, loaded: true, stop: false);
        check(r.Contains("车上有货"), $"现读到车上有货、库里还是没货：不让去取货（{r}）");
        r = await Send(InstructionType.RgvPickup, loaded: false, stop: true);
        check(r.Contains("联机停车"), $"现读到急停、库里没有：不发（{r}）");
        r = await Send(InstructionType.RgvSend, loaded: false, stop: false);
        check(r.Contains("没有货"), $"车上没货：不让去送货（{r}）");
        r = await Send(InstructionType.RgvPickup, loaded: false, stop: false) + await Send(InstructionType.RgvSend, loaded: true, stop: false);
        check(r == "发了发了", $"条件都满足：取货、送货照常发（{r}）");
    }

    // ---------- R9-34 ----------

    private static async Task FaultCodeAsync(Action<bool, string> check)
    {
        var codes = new List<string>();
        foreach (byte b in new byte[] { 0, 1, 2, 3, 29, 30, 200 }) { var d = await new ConveyorStandardDriver().DecodeInput(Conveyor("12004"), Belt(b)); codes.Add($"{d.State}:{d.Error}"); }
        check(string.Join(" ", codes) == "Idle:0 Running:0 Finished:0 Error:3 Error:29 Error:30 Error:200", $"输送机故障码按电气报的原值记（{string.Join(" ", codes)}）");
    }

    // ---------- R9-35 ----------

    /// <summary>写给 PLC 以后提交失败：日志写明 PLC 可能已经收到、是哪条指令哪台设备</summary>
    private static async Task SentButLostAsync(Action<bool, string> check)
    {
        var log = new Log();
        var plc = new Plc { Frames = { ["12004"] = Belt() } };
        var row = new Instruction { Id = 7, Type = InstructionType.Customize, OriginalDevice = "12004", DestinationDevice = "12006", State = InstructionState.Ready };
        var devices = Fake<IDeviceRepository>((m, a) => m switch { "GetDevice" => Task.FromResult(Conveyor((string)a[0])), "GetRoute" => Task.FromResult<Route>(null), _ when m.StartsWith("Get") => Task.FromResult<IEnumerable<Route>>([]), _ => Task.CompletedTask });
        var (service, _) = Service(log, _ => typeof(AutoSendCommandHandler), () => { if (plc.Written.Count > 0) throw new TimeoutException("测试：提交时断库"); }, () => false,
            devices, Services(plc, devices), Store([row]), Fake<IEventBus>((_, _) => Task.CompletedTask), Fake<AutoMapper.IMapper>((_, _) => null));
        await service.SendInstruction();
        check(plc.Written.Count == 1 && log.Errors.Any(e => e.Contains("PLC 可能已经收到") && e.Contains("12004") && e.Contains(row.Number.ToString())), $"写给 PLC 后提交失败：日志写明可能已经收到（{string.Join("；", log.Errors)}）");
    }
}
