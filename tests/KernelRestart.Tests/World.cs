using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kean.Domain;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Infrastructure.Connection.Lifts;
using Kean.Infrastructure.Database.Repository;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Wms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>现场：车、提升机 PLC。后端进程没了它还在，所以能存成文件、下一个进程接着用</summary>
sealed class Plant
{
    public readonly object Gate = new();
    public Fleet Fleet = null!;
    public readonly List<PlcSim> Lifts = [];
    public HashSet<string> Notes = [];            // 人已经做过的操作、已经出过的故障
    public int Picks, Drops;                      // 真的顶起、放下了几次
    public Func<Fleet.Car, bool>? FailPickup;     // 这台车这次取货报失败

    private static readonly JsonSerializerOptions Fields = new() { IncludeFields = true };
    private sealed record Saved(List<Fleet.Car> Cars, List<int> Goods, List<Dictionary<string, JsonElement>> Lifts, HashSet<string> Notes, int Picks, int Drops, List<string> Bad);
    private static IEnumerable<FieldInfo> StateOf(PlcSim _) => typeof(PlcSim).GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Where(f => f.FieldType == typeof(int) || f.FieldType == typeof(byte) || f.FieldType == typeof(bool) || f.FieldType == typeof(byte[]));

    public void Save(string file)
    {
        lock (Gate)
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new Saved([.. Fleet.Cars.Values], [.. Fleet.Goods],
                [.. Lifts.Select(p => StateOf(p).ToDictionary(f => f.Name, f => JsonSerializer.SerializeToElement(f.GetValue(p), f.FieldType)))], Notes, Picks, Drops, Fleet.Violations), Fields));
            foreach (var c in Fleet.Cars.Values) c.Lost = true;   // 存完以后发出去的都不算，车收不到
        }
    }
    public void Load(string file)
    {
        var s = JsonSerializer.Deserialize<Saved>(File.ReadAllText(file), Fields)!;
        foreach (var c in s.Cars) Fleet.Cars[c.Id] = c;
        Fleet.Goods.UnionWith(s.Goods);
        for (int i = 0; i < Lifts.Count; i++) foreach (var f in StateOf(Lifts[i])) f.SetValue(Lifts[i], s.Lifts[i][f.Name].Deserialize(f.FieldType));
        (Notes, Picks, Drops) = (s.Notes, s.Picks, s.Drops);
        Fleet.Violations.AddRange(s.Bad);
    }
    /// <summary>现场过 0.5 秒</summary>
    public void Step()
    {
        lock (Gate)
        {
            foreach (var c in Fleet.Cars.Values.Where(c => c.Cmd is { Kind: VehicleCommandKind.PickUp } && FailPickup?.Invoke(c) == true)) { c.Cmd = null; c.Result = VehicleTaskResult.Error; }
            Fleet.Step();
            foreach (var p in Lifts) p.Step();
        }
    }
}

/// <summary>怎么断：n 次写到同一处时动手。Cut 提交前断连接；Lost 提交成功但回复丢了；KillBefore、KillAfter 提交前、后进程没了</summary>
enum Break { None, Cut, Lost, KillBefore, KillAfter }

/// <summary>每一次提交都从这里过：按“谁在做 + 写了哪些表”起名、计数，到指定的那一次就断</summary>
sealed class Commits
{
    public static readonly AsyncLocal<string?> Step = new();
    public static readonly AsyncLocal<HashSet<string>?> Writes = new();
    public readonly Dictionary<string, int> Seen = [];
    public string? Target; public int Nth; public Break How;
    public bool Hit;
    public volatile bool Dead;     // 已经动手杀进程：别的线程的提交、写 PLC 都不许再生效
    public Action Kill = () => { };
    public Func<short, Task> KillSession = _ => Task.CompletedTask;

    private static readonly Regex Sql = new(@"\b(INSERT(?:\s+INTO)?|UPDATE|DELETE(?:\s+FROM)?|MERGE(?:\s+INTO)?)\s+(?:TOP\s*\(.*?\)\s*)?(?:\[?\w+\]?\.)*\[?(\w+)\]?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> Statuses = [.. Enum.GetNames<JobStatus>()];

    public sealed class Listener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener l) { if (l.Name == "SqlClientDiagnosticListener") l.Subscribe(this); }
        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (!e.Key.EndsWith("WriteCommandBefore") || Writes.Value is not { } to) return;
            if (e.Value!.GetType().GetProperty("Command")!.GetValue(e.Value) is not Microsoft.Data.SqlClient.SqlCommand c) return;
            foreach (Match m in Sql.Matches(c.CommandText))
            {
                string t = m.Groups[2].Value;
                if (t.StartsWith(TempDb.Prefix)) t = "WMS.IO_CONTROL";   // [库].dbo.表 的写法，WMS 库里只写这一张
                if (t.Length < 4 || t.Equals("SET", StringComparison.OrdinalIgnoreCase)) continue;
                string what = $"{char.ToUpper(m.Groups[1].Value[0])}:{t}";
                if (t == "kernel_job") foreach (Microsoft.Data.SqlClient.SqlParameter p in c.Parameters) if (p.Value is string s && Statuses.Contains(s)) { what += "=" + s; break; }
                lock (to) to.Add(what);
            }
        }
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    public Break Check(string label)
    {
        lock (Seen)
        {
            int n = Seen[label] = Seen.GetValueOrDefault(label) + 1;
            if (Hit || label != Target || n != Nth) return Break.None;
            Hit = true;
            return How;
        }
    }
}

sealed class CutUnit(Kean.Infrastructure.Repository.UnitOfWork inner, IDefaultDb db, Commits commits) : IUnitOfWork
{
    public int Number => inner.Number;
    public bool IsEntered => inner.IsEntered;
    public bool IsDeadlock => inner.IsDeadlock;
    public IUnitOfWork Enter() { Commits.Writes.Value = []; inner.Enter(); return this; }
    public IUnitOfWork Catch(Exception exception) { inner.Catch(exception); return this; }
    public void Dispose() => inner.Dispose();
    public IUnitOfWork Exit()
    {
        var w = Commits.Writes.Value;
        string tables; lock (w ??= []) tables = string.Join(",", w.Order());
        var how = tables.Length == 0 ? Break.None : commits.Check($"{Commits.Step.Value ?? "内核"}|{tables}");
        if (how == Break.KillBefore) commits.Kill();
        if (commits.Dead) Thread.Sleep(Timeout.Infinite);
        if (how == Break.Cut)
        {
            short spid = db.Context.QueryAsync<short>("SELECT @@SPID").GetAwaiter().GetResult().Single();
            commits.KillSession(spid).GetAwaiter().GetResult();
            Thread.Sleep(50);
        }
        inner.Exit();
        if (how == Break.KillAfter) commits.Kill();
        if (how == Break.Lost) throw new TimeoutException("测试：已经提交，回复丢了");
        return this;
    }
}

/// <summary>一次后端进程：依赖注入、内核会话、各条后台循环都同正式的，只换掉车辆链路、报文编码、提升机 PLC、站台检测</summary>
sealed class World : IAsyncDisposable
{
    public readonly Plant Plant = new();
    public readonly Commits Commits = new();
    public ServiceProvider Services = null!;
    public KernelSession Session => Services.GetRequiredService<KernelHost>().Session!;
    public SiteMap Map = null!;
    public CellCodeIndex Codes = null!;
    public readonly KernelOptions Options;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _loops = [];
    private readonly int _stepMs;
    public readonly System.Collections.Concurrent.ConcurrentQueue<string> Said = new();
    private readonly string _log;

    public World(string log, int stepMs, params (string, string)[] options)
    {
        (_log, _stepMs) = (log, stepMs);
        double tick = stepMs * 2;   // 现场一步算 0.5 秒，内核一拍算 1 秒
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).AddEnvironmentVariables().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kernel:TickMs"] = $"{tick}", ["Kernel:Map:TickMs"] = $"{tick}", ["Kernel:Bridge:ScanMs"] = "100", ["Kernel:Bridge:TickMs"] = "20", ["Kernel:Bridge:ServiceRetryMs"] = "200",
            ["Kernel:Gateway:TimerMs"] = "5", ["Kernel:Gateway:PermitRetryMs"] = "100", ["Kernel:Gateway:AckTimeoutMs"] = "2000", ["Kernel:Gateway:OfflineMs"] = "8000", ["Kernel:Gateway:MailboxWarnDepth"] = "0",
            ["Kernel:Charging:Enabled"] = "false",
        }).AddInMemoryCollection(options.Select(o => new KeyValuePair<string, string?>("Kernel:" + o.Item1, o.Item2))).Build();
        Options = config.GetSection("Kernel").Get<KernelOptions>()!.KeepEmptyList(config.GetSection("Kernel"));
        var services = new ServiceCollection().AddSingleton<IConfiguration>(config).AddSingleton(Options).AddLogging(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(new FileLog(this)));
        _ = new Kean.Infrastructure.Connection.DependencyInjection(services);
        services.AddScoped<IDatabaseCollection, DatabaseCollection>().AddScoped<IDefaultDb, DefaultDb>().AddScoped<IWmsDb, WmsDb>();   // 同正式的，迁移另外跑过
        _ = new Kean.Infrastructure.Interface.DependencyInjection(services);
        _ = new Kean.Infrastructure.Repository.DependencyInjection(services);
        _ = new Kean.Domain.Seedwork.DependencyInjection(services);
        _ = new Kean.Domain.Device.DependencyInjection(services);
        _ = new Kean.Domain.Kernel.DependencyInjection(services);
        _ = new Kean.Domain.Interface.DependencyInjection(services);
        _ = new Kean.Application.Command.DependencyInjection(services);
        _ = new Kean.Application.Query.DependencyInjection(services);
        services.AddSingleton(Commits).AddScoped<Kean.Infrastructure.Repository.UnitOfWork>();
        services.Replace(ServiceDescriptor.Scoped<IUnitOfWork, CutUnit>());
        services.Replace(ServiceDescriptor.Singleton<IVehicleLinkProvider>(new Links(this)));
        services.Replace(ServiceDescriptor.Singleton<IVehicleModelProvider>(new Models(tick / 1000)));
        services.Replace(ServiceDescriptor.Singleton<IKernelFrontendNotifier>(DispatchProxy.Create<IKernelFrontendNotifier, Silent>()));
        services.Replace(ServiceDescriptor.Singleton<IStationCheckPort>(new Ready()));
        services.Replace(ServiceDescriptor.Singleton(_ => _lifts!));
        services.AddSingleton<BusinessTaskService>();
        services.Replace(ServiceDescriptor.Singleton<IBusinessTaskPort>(sp => Named.Of(sp.GetRequiredService<BusinessTaskService>())));   // 只为给提交起名
        Services = services.BuildServiceProvider();
        DiagnosticListener.AllListeners.Subscribe(new Commits.Listener());
    }
    private LiftService? _lifts;

    /// <summary>发布地图、按地图摆出现场。cars = 车号 → 格码</summary>
    public async Task PrepareAsync(IReadOnlyDictionary<int, string> cars, string? resume)
    {
        using var scope = Services.CreateScope();
        var mapOptions = await scope.ServiceProvider.GetRequiredService<ILegacyDictConfigAdapter>().BuildSiteMapOptionsAsync(Options.Map);
        var pub = await scope.ServiceProvider.GetRequiredService<ISiteMapService>().PublishAsync(mapOptions, "test");
        (Map, Codes) = (pub.Map, pub.Codes);
        Plant.Fleet = new Fleet(Map);
        foreach (var c in Map.Cells.Where(c => c.Type == CellType.Charger)) Plant.Fleet.Chargers.Add(c.CellIdx);
        var at = new Dictionary<int, PlcSim>();
        var units = new Dictionary<string, LiftService.Unit>();
        foreach (var l in mapOptions.Lifts)
        {
            var cells = l.Layers!.Select(z => Cell($"{z:D2}-{l.X:D2}-{l.Y:D2}")).ToHashSet();
            var plc = new PlcSim(() => Plant.Fleet.AnyIn(cells.Contains));
            Plant.Lifts.Add(plc);
            foreach (int c in cells) at[c] = plc;
            units[l.DeviceId.ToString()] = new LiftService.Unit(l.DeviceId.ToString(), new S7LiftChannel(new Wire(plc, Commits), "s", "DB1.1000,b,16", "DB2.1000,b,16"), l.Layers!.ToDictionary(z => z, z => (uint)(z * 10000 + 2031)));
        }
        Plant.Fleet.LiftAt = c => at.GetValueOrDefault(c);
        Plant.Fleet.Trace = (id, t) => { if (t.StartsWith("做完 PickUp")) Plant.Picks++; else if (t.StartsWith("做完 DropOff")) Plant.Drops++; Write($"车{id} {Code(t)}"); };
        Plant.Fleet.OnBad = (_, t) => Write("!!! " + Code(t));
        _lifts = new LiftService(NullLogger.Instance, units, pollMs: 5, resetGapMs: 0);
        if (resume != null) Plant.Load(resume);
        else
        {
            foreach (var (id, code) in cars) Plant.Fleet.Cars[id] = new Fleet.Car { Id = id, Battery = 90, Axis = TravelAxis.Main, Cell = Cell(code) };
            foreach (var code in await scope.ServiceProvider.GetRequiredService<ISiteMapService>().LoadLoadedCellsAsync()) if (Codes.TryGetCell(code, out int c)) Plant.Fleet.Goods.Add(c);
        }
    }

    public int Cell(string code) => Codes.TryGetCell(code, out int c) ? c : throw new InvalidOperationException("没有格 " + code);
    private string Code(string t) => Regex.Replace(t, @"(?<=\s|→|（在 )\d+(?=→|\s*$|）)", m => int.TryParse(m.Value, out int c) && Codes.CodeOf(c) is { } s ? s : m.Value);

    public async Task StartAsync()
    {
        foreach (var h in Services.GetServices<IHostedService>()) await h.StartAsync(default);
        foreach (bool again in new[] { false, true })
        {
            using var scope = Services.CreateScope();
            var (ok, reason, failure) = await scope.ServiceProvider.GetRequiredService<Kean.Application.Command.Interfaces.IKernelService>().Start();
            if (!ok && again) throw new InvalidOperationException($"内核没起来：{reason}{failure?.AttemptedValue}");
            if (ok) break;
            Write($"内核没起来，过一会儿再启动：{reason}{failure?.AttemptedValue}");   // 同正式宿主
        }
        var s = Session;
        _loops.Add(Task.Run(async () =>
        {
            var clock = Stopwatch.StartNew();
            for (long n = 1; !_stop.IsCancellationRequested; n++)
            {
                Plant.Step();
                foreach (var (id, st) in Plant.Fleet.Statuses()) s.Gateway.PostStatus(id, st);
                if (n * _stepMs - clock.ElapsedMilliseconds is > 0 and var wait) await Task.Delay((int)wait);
            }
        }));
        Loop(_stepMs * 2, "内核", s.PumpAsync);
        Loop(20, "执行器", s.PumpExecutorAsync);
        Loop(20, "桥接", s.PumpBridgeAsync);
        // 同正式的几个定时作业：各走各的循环，同一个作业不重叠
        Loop(60, "拆单", () => DeviceAsync(d => d.GenerateInstruction()));
        Loop(60, "发送", () => DeviceAsync(d => d.SendInstruction()));
        Loop(60, "取单", () => DeviceAsync(d => d.AutoGetManageTask()));
        Loop(60, "自动完成", () => DeviceAsync(d => d.CompleteInstruction()));
        Loop(60, "输送机", () => Belts.StepAsync(this));
    }

    public async Task DeviceAsync(Func<Kean.Application.Command.Interfaces.IDeviceService, Task> work) { using var scope = Services.CreateScope(); await work(scope.ServiceProvider.GetRequiredService<Kean.Application.Command.Interfaces.IDeviceService>()); }

    public void Loop(int ms, string name, Func<Task> body) => _loops.Add(Task.Run(async () =>
    {
        Commits.Step.Value = name;
        while (!_stop.IsCancellationRequested)
        {
            try { await body(); } catch (Exception ex) { Write($"{name} 出错：{ex.GetBaseException().Message}"); }
            await Task.Delay(ms);
        }
    }));

    /// <summary>人在页面上点一下，返回被拒的原因；抛错的返回错误</summary>
    public async Task<string?> ManualAsync(KernelManualCommand command)
    {
        command.Operator = "wang"; command.Reason = "测试";
        using var scope = Services.CreateScope();
        try { await scope.ServiceProvider.GetRequiredService<ICommandBus>().Execute(command); } catch (Exception ex) { return "抛错：" + ex.GetBaseException().Message; }
        return command.Done ? null : command.Message ?? scope.ServiceProvider.GetRequiredService<Kean.Domain.INotification>().FirstOrDefault()?.ErrorMessage ?? "没做成";
    }
    public async Task<string?> OrderAsync(bool complete, int control)
    {
        using var scope = Services.CreateScope();
        var sp = scope.ServiceProvider;
        try
        {
            var leg = await sp.GetRequiredService<Kean.Domain.Device.Repositories.IInstructionRepository>().GetInstruction((nameof(Kean.Domain.Device.Models.Instruction.Task), control));
            if (leg == null) return "没有指令";
            var d = sp.GetRequiredService<Kean.Application.Command.Interfaces.IDeviceService>();
            return (complete ? (await d.CompleteInstruction(-leg.Id, "wang")).Failure : (await d.DeleteInstruction(-leg.Id, "wang")).Failure)?.ErrorMessage;
        }
        catch (Exception ex) { return "抛错：" + ex.GetBaseException().Message; }
    }

    public void Write(string s) { lock (_stop) File.AppendAllText(_log, $"{DateTime.Now:HH:mm:ss.fff} {s}\n"); }

    /// <summary>按正式的次序停机</summary>
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await Task.WhenAll(_loops);
        if (Services.GetRequiredService<KernelHost>().Detach() is { } s) await s.DisposeAsync();
        await Services.DisposeAsync();
    }

    // ---------- 替身 ----------

    /// <summary>后端到提升机 PLC 的线：进程死了就写不出去</summary>
    private sealed class Wire(PlcSim plc, Commits commits) : IOpcTagIo
    {
        public Task WriteTagsAsync(string server, IReadOnlyList<KeyValuePair<string, byte[]>> tags, CancellationToken ct = default)
        {
            if (commits.Dead) Thread.Sleep(Timeout.Infinite);
            return plc.WriteTagsAsync(server, tags, ct);
        }
        public Task<byte[]> ReadTagAsync(string server, string tag, CancellationToken ct = default) => plc.ReadTagAsync(server, tag, ct);
    }

    private sealed class Links(World w) : IVehicleLinkProvider
    {
        public Task<VehicleLinkSession> CreateAsync(CancellationToken ct = default) => Task.FromResult(new VehicleLinkSession
        {
            Link = w.Plant.Fleet, DeviceNos = w.Plant.Fleet.Cars.Keys.ToDictionary(k => k, k => k - 1000), OpenAsync = () => Task.CompletedTask, CloseAsync = () => Task.CompletedTask, IsListening = () => true,
        });
    }
    /// <summary>车型耗时：现场走得比真的快多少倍，估时就缩小多少倍，不然规划只往前看 600 拍，坐一趟提升机都不够</summary>
    public class Faster : DispatchProxy
    {
        private IVehicleAdapter _inner = null!; private double _scale;
        public static IVehicleAdapter Of(IVehicleAdapter inner, double scale) { var p = Create<IVehicleAdapter, Faster>(); (((Faster)(object)p)._inner, ((Faster)(object)p)._scale) = (inner, scale); return p; }
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name == nameof(IVehicleAdapter.GetDuration) ? _inner.GetDuration((MoveAction)a![0]!, (MotionContext)a[1]!) * _scale : m.Invoke(_inner, a);
    }
    private sealed class Models(double scale) : IVehicleModelProvider
    {
        public IVehicleAdapter CreateAdapter() => Faster.Of(new FourWayModelAdapter(reportPeriodMs: (int)(1000 * scale)), scale);
        public IVehicleCodec CreateCodec(SiteMap map, IReadOnlyDictionary<int, int> deviceNos, IReadOnlyDictionary<int, CellSeer> seerByCell) => new Codec();
    }
    private sealed class Ready : IStationCheckPort
    {
        public Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items) =>
            Task.FromResult<IReadOnlyDictionary<StationCheckRequest, StationResult>>(items.Distinct().ToDictionary(x => x, _ => new StationResult(StationState.Ready)));
    }
    public class Silent : DispatchProxy { protected override object? Invoke(MethodInfo? m, object?[]? a) => Task.CompletedTask; }
    public class Named : DispatchProxy
    {
        private IBusinessTaskPort _inner = null!;
        public static IBusinessTaskPort Of(IBusinessTaskPort inner) { var p = Create<IBusinessTaskPort, Named>(); ((Named)(object)p)._inner = inner; return p; }
        protected override object? Invoke(MethodInfo? m, object?[]? a)
        {
            var old = Commits.Step.Value;
            Commits.Step.Value = "桥接." + m!.Name + (m.Name == nameof(IBusinessTaskPort.UpdateProgressAsync) ? $"({a![1]})" : "");
            try { return m.Invoke(_inner, a); }
            catch (TargetInvocationException ex) { throw ex.InnerException!; }
            finally { Commits.Step.Value = old; }
        }
    }
    private sealed class FileLog(World w) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> text)
        {
            string s = text(state, ex);
            if (Environment.GetEnvironmentVariable("VERBOSE") == null && level < LogLevel.Warning && !s.Contains("业务桥接") && !s.Contains("恢复") && !s.Contains("换层")) return;
            w.Write($"[{level}] {s} {ex?.GetBaseException().Message}");
            if (level >= LogLevel.Warning) w.Said.Enqueue(s);
        }
        public void Dispose() { }
    }
}

/// <summary>输送机、穿梭车：不连 PLC，按库里的指令一步一步往下做，状态变化走真实的仓储和事件处理程序</summary>
static class Belts
{
    public static async Task StepAsync(World w)
    {
        var uow = w.Services.GetRequiredService<IBackgroundWorkUnit>();
        List<Kean.Domain.Device.Models.Instruction> legs;
        using (var scope = w.Services.CreateScope()) legs = [.. (await scope.ServiceProvider.GetRequiredService<Kean.Domain.Device.Repositories.IInstructionRepository>().GetInstructions())
            .Where(i => !Kean.Domain.Device.Lifts.LiftChangeRows.Is(i))];
        var waiting = (await TempLedger.FromEnv().LocalAsync("SELECT Start_cell FROM dbo.rms_tasks WHERE status < 3")).Select(r => (string)r[0]).ToHashSet();
        bool Car(Kean.Domain.Device.Models.Instruction i) => i.Type == Kean.Domain.Device.Enums.InstructionType.LanewayVirtual;
        foreach (var i in legs.Where(i => !Car(i)))
            try
            {
                // 站台上前一托还没被四向车取走，后一托先不到站：同现场，一个站台一次只有一托
                if (i.State == Kean.Domain.Device.Enums.InstructionState.Running && legs.FirstOrDefault(n => n.Task == i.Task && n.Index == i.Index + 1) is { } next && Car(next)
                    && (legs.Any(n => Car(n) && n.OriginalCoordinate == next.OriginalCoordinate && n.State is Kean.Domain.Device.Enums.InstructionState.Ready or Kean.Domain.Device.Enums.InstructionState.Sent) || !waiting.Add(next.OriginalCoordinate))) continue;
                if (i.State == Kean.Domain.Device.Enums.InstructionState.Ready)
                    await uow.Execute(sp => sp.GetRequiredService<Kean.Domain.Device.Repositories.IInstructionRepository>().SendInstruction(i.Id, 3000 + i.Id % 26000));
                else if (i.State is Kean.Domain.Device.Enums.InstructionState.Sent or Kean.Domain.Device.Enums.InstructionState.Running)
                    await uow.Execute(async sp =>
                    {
                        bool run = i.State == Kean.Domain.Device.Enums.InstructionState.Sent;
                        var device = await sp.GetRequiredService<Kean.Domain.Device.Repositories.IDeviceRepository>().GetDevice(i.OriginalDevice);
                        device.State = run ? Kean.Domain.Device.Enums.DeviceState.Idle : Kean.Domain.Device.Enums.DeviceState.Running;
                        var e = new Kean.Domain.Device.Events.AutoReceiveSuccessEvent { Device = device, State = run ? Kean.Domain.Device.Enums.DeviceState.Running : Kean.Domain.Device.Enums.DeviceState.Finished, Instruction = i.Number };
                        await ((MediatR.INotificationHandler<Kean.Domain.Device.Events.AutoReceiveSuccessEvent>)ActivatorUtilities.CreateInstance<Kean.Domain.Device.EventHandlers.AutoReceiveSuccessEventHandler_Instruction>(sp)).Handle(e, default);
                    });
            }
            catch (Exception ex) { w.Write($"输送机 {i.Id} 出错：{ex.GetBaseException().Message}"); }
    }
}
