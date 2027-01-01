using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Infrastructure.Connection.Lifts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// 大任务量换层压测。装配与 KernelSessionFactory 相同；时钟是假的，每步 0.5 秒，内核每秒一拍，执行器和桥接每 0.5 秒一拍。
/// </summary>
sealed class Stress(string scenario, double hours, int perLayer, int seed, Dictionary<string, string?> extra)
{
    private const int StepsPerHour = 7200;

    public sealed record SiteJson(List<KernelWcsCellModel> Cells, List<KernelDictModel> Dicts, List<DeviceRow> Devices);
    public sealed record DeviceRow(string DeviceId, string? Params, bool Enabled, string Type);

    [DllImport("winmm.dll")] private static extern int timeBeginPeriod(int ms);

    /// <summary>用 site.json 顶替读库的地图服务</summary>
    public class FakeMaps : DispatchProxy
    {
        internal SiteJson Site = null!;
        private static IReadOnlyList<KernelLiftDeviceModel> Rows(IEnumerable<DeviceRow> d) =>
            d.Select(x => new KernelLiftDeviceModel { DeviceId = x.DeviceId, Params = x.Params, Enabled = x.Enabled }).ToList();
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name switch
        {
            nameof(ISiteMapService.LoadDictAsync) => Task.FromResult<IReadOnlyDictionary<string, string>>(
                Site.Dicts.Where(d => ((IEnumerable<string>)a![0]!).Contains(d.Code)).GroupBy(d => d.Code!).ToDictionary(g => g.Key, g => g.First().Value ?? "")),
            nameof(ISiteMapService.LoadLiftDevicesAsync) => Task.FromResult(Rows(Site.Devices.Where(d => d.Type == "Elevator"))),
            nameof(ISiteMapService.LoadDevicesAsync) => Task.FromResult(Rows(Site.Devices.Where(d => ((IEnumerable<string>)a![0]!).Contains(d.DeviceId)))),
            _ => throw new NotSupportedException(m.Name),
        };
    }

    private readonly FakeClock _clock = new();
    private readonly Dictionary<string, (int Count, string Sample)> _logs = [];
    private readonly Random _rnd = new(seed);
    private readonly TaskTable _table = new();
    private readonly List<(DateTime At, BusinessTask Row)> _future = [];
    private readonly List<PlcSim> _plcs = [];
    private readonly Dictionary<int, int> _faultUntil = [];
    private SiteMap _map = null!;
    private CellCodeIndex _codes = null!;
    private Fleet _fleet = null!;
    private readonly double _stationSeconds = extra.TryGetValue("stations", out var sec) ? double.Parse(sec!) : 0;   // 出口的货平均多少秒被取走；0 = 不模拟站台
    private readonly double _flip = extra.TryGetValue("flip", out var fl) ? double.Parse(fl!) : 0;   // 站台中途变得不能取放的概率

    private readonly int _batch = extra.TryGetValue("batch", out var b) ? int.Parse(b!) : 0;   // 同一条通道连着下几单（最多）；0 = 同一条通道隔若干单才再用

    private readonly bool _dup = extra.ContainsKey("dup");
    private readonly double _dbFail = extra.TryGetValue("dbfail", out var df) ? double.Parse(df!) : 0;   // 作业库每次写失败、指令记录每次读不出来的概率
    private readonly int _soc = extra.TryGetValue("soc", out var so) ? int.Parse(so!) : 0;           // 开局最低电量，0 = 默认
    private readonly int _offline = extra.TryGetValue("offline", out var of) ? int.Parse(of!) : 0;   // 每多少分钟断线一台
    private readonly int _manual = extra.TryGetValue("manual", out var mn) ? int.Parse(mn!) : 0;     // 每多少秒人工操作一次
    private readonly Random _hand = new(seed + 1000);
    private readonly double _loss = extra.TryGetValue("loss", out var ls) ? double.Parse(ls!) : 0;   // 下行指令丢失、上行状态丢失、上行状态重复的概率
    private readonly double _kfail = extra.TryGetValue("kfail", out var kf) ? double.Parse(kf!) : 0;  // 内核存储、指令台账每次写失败的概率
    private readonly double _hang = extra.TryGetValue("hang", out var hg) ? double.Parse(hg!) : 0;    // 内核存储、指令台账每次写卡住几秒的概率
    private readonly double _jhang = extra.TryGetValue("jhang", out var jh) ? double.Parse(jh!) : 0;  // 作业库、业务表每次写卡住几秒的概率（配正式的作业库）
    private readonly int _cancel = extra.TryGetValue("cancel", out var cc) ? int.Parse(cc!) : 0;     // 每多少秒取消或改车一次

    /// <summary>执行器、桥接还有没有在等结果、接着做的</summary>
    private static bool Following(object of)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
        object later = of.GetType().GetField("_later", Any)!.GetValue(of)!, entries = later.GetType().GetField("_entries", Any)!.GetValue(later)!;
        return !(bool)entries.GetType().GetProperty("IsEmpty")!.GetValue(entries)!;
    }

    private readonly Queue<(DateTime At, int Rms, int Lift, string Text)> _trace = new();
    private readonly HashSet<string> _dumped = [];

    private void Trace(int rms, int lift, string s)
    {
        lock (_trace) { _trace.Enqueue((_clock.UtcNow, rms, lift, s)); while (_trace.Count > 60000) _trace.Dequeue(); }
    }

    /// <summary>打印这台车、它所在或要去的提升机最近几分钟的经过；同一类问题只打印前两次</summary>
    private void Dump(int rms, int lift, string why, double minutes = 4)
    {
        string kind = Regex.Replace(why, @"\d+", "#");
        if (!_dumped.Add(kind) && !_dumped.Add(kind + "2")) return;
        lock (_trace)
        {
            if (lift < 0) lift = _trace.LastOrDefault(x => x.Rms == rms && x.Lift >= 0).Lift;
            var from = _clock.UtcNow.AddMinutes(-minutes);
            Console.WriteLine($"---- 现场：{why}（{_clock.UtcNow:HH:mm:ss}，提升机 {lift}）");
            foreach (var x in _trace.Where(x => x.At >= from && (x.Rms == rms || (lift >= 0 && x.Lift == lift))).TakeLast(90)) Console.WriteLine($"  {x.At:HH:mm:ss.f} {(x.Rms > 0 ? $"车{x.Rms}" : $"梯{x.Lift}")} {(x.Text.Length > 260 ? x.Text[..260] : x.Text)}");
        }
    }

    /// <summary>打印同一层所有车的状态和最近几分钟的经过；最多打印 6 次</summary>
    private int _layerDumps;
    /// <summary>谁占着这一格：车、位置、手上的作业，以及格上的租约</summary>
    private async Task<string> Holders(SiteRuntime rt, IJobStore store, int cell)
    {
        var ks = await rt.QueryAsync();
        var cars = StrategySnapshotBuilder.HoldersOf(ks, cell).Select(id => $"车{id} 在 {_codes.CodeOf(_fleet.Cars[id].Cell)}，"
            + string.Join(",", store.All().Where(j => j.ClaimedBy == id && JobRules.IsActive(j.Status)).Select(j => $"{j.JobId} {j.Status} 段{j.Segment}")));
        var leases = ks.Leases.Where(l => l.Resource.Kind == ResourceKind.Cell && l.Resource.CellIdx == cell).Select(l => l.ToString());
        return $"{_codes.CodeOf(cell)}：{string.Join("；", cars)}；租约 {string.Join("；", leases)}";
    }

    private async Task DumpLayer(SiteRuntime rt, int rms, IJobStore store, string why)
    {
        if (++_layerDumps > 6) return;
        int layer = _map.LayerOf(_fleet.Cars[rms].Cell);
        Console.WriteLine($"==== 车{rms} {why}（{_clock.UtcNow:HH:mm:ss}），第 {layer} 层的车：");
        var ids = _fleet.Cars.Values.Where(c => _map.LayerOf(c.Cell) == layer).Select(c => c.Id).ToList();
        foreach (int id in ids)
            Console.WriteLine($"  车{id} {_codes.CodeOf(_fleet.Cars[id].Cell)} 载货{_fleet.Cars[id].Loaded}：{await Why(rt, id)}；作业 "
                + string.Join(",", store.All().Where(j => j.ClaimedBy == id && JobRules.IsActive(j.Status)).Select(j => $"{j.JobId} {j.Status} 段{j.Segment} {_codes.CodeOf(j.Pickup.CellIdx)}→{_codes.CodeOf(j.Dropoff.CellIdx)}")));
        string Cells(string t) => Regex.Replace(t, @"Cell(\d+)", m => _codes.CodeOf(int.Parse(m.Groups[1].Value)) ?? m.Value);
        lock (_trace)
            foreach (var x in _trace.Where(x => ids.Contains(x.Rms) && x.At >= _clock.UtcNow.AddMinutes(-5)).DistinctBy(x => (x.Rms, x.Text)).TakeLast(70)) Console.WriteLine($"  {x.At:HH:mm:ss} 车{x.Rms} {Cells(x.Text.Length > 300 ? x.Text[..300] : x.Text)}");
    }

    private void Log(string s)
    {
        string key = Regex.Replace(s, @"\d+(\.\d+)?", "#");
        lock (_logs) _logs[key] = _logs.TryGetValue(key, out var x) ? (x.Count + 1, x.Sample) : (1, s);
    }

    private int Cell(string code) => _codes.TryGetCell(code, out int c) ? c : throw new InvalidOperationException("没有格 " + code);
    private static int LayerOf(BusinessTask r) => int.Parse(r.StartCell[..2]);

    public async Task<int> RunAsync()
    {
        timeBeginPeriod(1);
        string dir = AppContext.BaseDirectory, root = dir;
        while (!File.Exists(Path.Combine(root, "RCS.sln"))) root = Path.GetDirectoryName(root)!;
        var site = JsonSerializer.Deserialize<SiteJson>(File.ReadAllText(Path.Combine(dir, "site.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var options = new ConfigurationBuilder().AddJsonFile(Path.Combine(root, "RCS.Presentation.Rest", "appsettings.json")).AddInMemoryCollection(extra)
            .Build().GetSection("Kernel").Get<KernelOptions>()!;
        var maps = DispatchProxy.Create<ISiteMapService, FakeMaps>();
        ((FakeMaps)(object)maps).Site = site;
        var adapter = new LegacyDictConfigAdapter(maps, options, NullLogger<LegacyDictConfigAdapter>.Instance);
        var mapOptions = await adapter.BuildSiteMapOptionsAsync(options.Map);
        if (extra.ContainsKey("liftoff")) mapOptions.Lifts[0].Disabled = true;
        var model = new FourWayModelAdapter();
        var built = SiteMapBuilder.Build(site.Cells, site.Dicts, mapOptions, model);
        _codes = new CellCodeIndex(built.Codes);
        _map = built.Map with
        {
            ConfigVersion = 1, Evasion = options.Evasion,
            Config = KernelConfig.ForProduction(built.Map.Config, 20000, 20000) with { AutoRecoverOnReconnect = true, RecoveryTimeoutTicks = 2, OfflineMaintenanceTicks = 0 },
        };
        if (scenario == "map")
        {
            Draw(1); Draw(5);
            foreach (var w in built.Warnings.Take(10)) Console.WriteLine(w);
            return 0;
        }

        // ---------- 车、提升机 ----------
        double Rate(string name) => extra.TryGetValue(name, out var r) ? double.Parse(r!) : 0;
        _fleet = new Fleet(_map) { Loss = _loss, Dice = new Random(seed + 2000), Blank = Rate("blank"), Misread = Rate("misread") };
        foreach (var c in _map.Cells.Where(c => c.Type == CellType.Charger)) _fleet.Chargers.Add(c.CellIdx);
        var liftOf = new Dictionary<int, PlcSim>();
        var units = new Dictionary<string, LiftService.Unit>();
        foreach (var l in mapOptions.Lifts)
        {
            var cells = l.Layers!.Select(z => Cell($"{z:D2}-{l.X:D2}-{l.Y:D2}")).ToHashSet();
            var plc = new PlcSim(() => _fleet.AnyIn(cells.Contains));
            int li = _plcs.Count;
            plc.Trace = t => Trace(0, li, t);
            _plcs.Add(plc);
            foreach (int c in cells) liftOf[c] = plc;
            units[l.DeviceId.ToString()] = new LiftService.Unit(l.DeviceId.ToString(), new S7LiftChannel(plc, "s", "DB1.1000,b,16", "DB2.1000,b,16"),
                l.Layers!.ToDictionary(z => z, z => (uint)(z * 10000 + 2031)));
        }
        _fleet.LiftAt = c => liftOf.GetValueOrDefault(c);
        int LiftNo(int c) => liftOf.TryGetValue(c, out var q) ? _plcs.IndexOf(q) : -1;
        _fleet.Trace = (id, t) => Trace(id, LiftNo(_fleet.Cars[id].Cell), t);
        _fleet.OnBad = (id, t) => { if (id > 0) Dump(id, -1, t); };
        void GatewayLog(string t) { if (Regex.Match(t, @"\b1\d{3}\b") is { Success: true } g && int.Parse(g.Value) is var id and > 1000 and < 1014) Trace(id, -1, t); }
        var lifts = new LiftService(NullLogger.Instance, units, pollMs: 2, resetGapMs: 0);
        var repo = new RepoFake();
        var binding = await new LiftServiceProvider(lifts, repo, NullLoggerFactory.Instance).CreateAsync(mapOptions.Lifts);

        // ---------- 网关、内核 ----------
        StuckDb.Now = () => _clock.UtcNow;
        var saved = _jhang > 0 ? new PersistentJobStore(new JobTable(_jhang), new KernelOptions { SiteId = "S" }) : null;
        IJobStore store = saved is null ? new InMemoryJobStore("S") : saved;
        var tasks = new TaskStore(rms => store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status))?.JobId);
        var gateway = new TcpVehicleGateway(_map, model, new Codec(), _fleet, FlakyPort<IDeviceTaskStore>.Of(tasks, _kfail, _hang, seed + 1), _clock,
            new VehicleGatewayOptions { TimerMs = 3, MailboxWarnDepth = 0, AckTimeoutMs = 10000, OfflineMs = 10000 }, lift: binding, log: GatewayLog, warn: s => { GatewayLog("!" + s); Log("网关 " + s); });
        var db = new InMemoryKernelStore();
        var outgoing = new Outgoing(db, t => { if (!_fleet.Violations.Contains(t)) _fleet.Bad(t); });
        var plans = new PlanWatch(_clock, extra.TryGetValue("cross", out var cr) ? double.Parse(cr!) : 0, seed);
        var rt = new SiteRuntime(_map, [model], outgoing.Wrap(gateway), gateway, _clock, FlakyPort<IKernelStore>.Of(db, _kfail, _hang, seed + 2), inputRecorder: plans);
        gateway.AttachPermitPort(new Outgoing.Permitting(rt.PermitPort, outgoing));
        rt.PermitAvailable += p => outgoing.Permit(p.RmsId, p.RouteId, p.GrantedToStep);
        if (saved is not null) { saved.Bind(_map); saved.BindClock(rt.UtcOfTick, rt.TickOfUtc); }
        for (int i = 1; i <= 13; i++) gateway.AddVehicle(1000 + i);
        await rt.RecoverAsync();
        await KernelSessionFactory.SyncLiftsAsync(rt, mapOptions.Lifts);
        int[] layers = [.. _map.Layers!];
        for (int i = 0; i < 13; i++)
            _fleet.Cars[1001 + i] = new Fleet.Car
            {
                Id = 1001 + i, Battery = _soc > 0 ? _soc + _rnd.Next(20) : 55 + _rnd.Next(45), Axis = TravelAxis.Main,
                Cell = Cell(i < 11 ? $"{layers[i]:D2}-08-03" : $"{layers[i - 11]:D2}-05-25"),   // 先停在自由避让点
            };
        BuildTasks(layers);
        await rt.SetInitialGoodsStateAsync(_fleet.Goods);
        await gateway.RecoverAsync();
        foreach (var c in _fleet.Cars.Values) await rt.RegisterVehicleAsync(c.Id, model.ModelId, new Pose(_map.LayerOf(c.Cell), c.Cell, c.Axis));

        // ---------- 派车执行器、业务桥接 ----------
        var telemetry = new TelemetryStore();
        long seq = 0;
        gateway.Telemetry += e => telemetry.Report(e.RmsId, e.BatteryPercent, _clock.UtcNow, Interlocked.Increment(ref seq));
        var d = StrategyConfig.Default(_map.ConfigVersion);
        var o = options.Dispatch;
        var cfg = (d with
        {
            Charging = await adapter.BuildChargingConfigAsync(d.Charging),
            Layer = await adapter.BuildLayerConfigAsync(d.Layer with { AllowChangeLayer = true, LayerRebalanceEnabled = true }, _map, _codes),
            Dispatch = d.Dispatch with
            {
                K = o.K, KMax = Math.Max(o.K, o.KMax), RetryIncompleteTicks = o.RetryIncompleteTicks, RetryWaitingTicks = o.RetryWaitingTicks,
                YieldIdleBlockers = o.YieldIdleBlockers, YieldGainSeconds = o.YieldGainSeconds,
                InOutRatio = InOutTurn.Parse(o.InOutRatio), MaxOutboundPerPort = _stationSeconds > 0 ? options.Port.MaxOutboundPerPort : 0,
            },
        }).Validate();
        IJobStore jobs = _dbFail > 0 ? FlakyJobs.Of(store, _dbFail, seed) : store;
        var builder = new StrategySnapshotBuilder("S", rt, _map, () => cfg, jobs, telemetry, _fleet.Cars.Keys.Select(r => new VehicleProfile(r)),
            KernelSessionFactory.ChargersOf(_map, _codes), () => _clock.UtcNow);
        var moves = new KernelMoveGateway(plans.Wrap(rt));
        var policy = new Timed(new StrictOrderDispatchPolicy(cfg));
        var co = new DispatchCoordinator("S", cfg, _map, new Dictionary<string, IVehicleAdapter> { [model.ModelId] = model }, jobs, moves, builder,
            policy, new DefaultChargingPolicy(cfg), () => _clock.UtcNow) { TasksOfJob = id => _dbFail > 0 && Random.Shared.NextDouble() < _dbFail ? throw new TimeoutException("测试：指令记录读不出来") : tasks.LoadByJobAsync(id), CheckStations = _stationSeconds > 0, CodeOf = _codes.CodeOf,
            LiftBlockedOf = rms => gateway.View(rms)?.LiftBlocked, LiftWaitOf = rms => gateway.View(rms)?.LiftWait };
        var stations = _stationSeconds > 0 ? new Stations(_map, _codes, _clock, _stationSeconds, new Random(seed), _flip) : null;
        if (stations is not null) _fleet.OnStationDrop = (id, c) => stations.Dropped(id, c, t => _fleet.Bad(t, id));
        int now = 0;
        var bridge = new BusinessBridge(_map, _codes, StuckTable.Of(_table, _jhang), jobs, co, moves, (r, k, at, c) => gateway.ServiceAsync(r, k, at, c), async () => (await rt.QueryAsync()).Vehicles,
            () => now, () => _clock.UtcNow, options.Bridge, warn: s => Log("桥接 " + s), onGoodsChanged: (c, g) => rt.SetGoodsStateAsync(c, g), stations: stations);

        // ---------- 跑 ----------
        FlakyPort.On = true;
        int steps = (int)(hours * StepsPerHour), doneSeen = 0, doneStep = 0, alarms = 0, rounds = 0, s = 0;
        var peak = layers.ToDictionary(l => l, _ => 0);
        double maxRound = 0, sumRound = 0, maxTick = 0, sumTick = 0, maxBridge = 0;
        double maxCommit = 0, sumBuild = 0, maxBuild = 0; int builds = 0;
        long idleSteps = 0;
        var pumps = new List<double>();
        var over = new HashSet<(int, int)>();
        var slow = new List<(double Ms, string Text)>();
        var blocked = new HashSet<string>();
        var evading = new HashSet<int>();
        var yields = new HashSet<string>();
        long overSteps = 0, evadeSteps = 0, yieldSteps = 0, holdSteps = 0;
        int evades = 0, stops = 0;
        bool stalled = false;
        Alarm? lastAlarm = null;
        var start = _clock.UtcNow;
        var wall = Stopwatch.StartNew();
        var still = _fleet.Cars.Keys.ToDictionary(k => k, _ => (Cell: -1, Step: 0));
        for (; s < steps && _table.Count + _future.Count > 0; s++)
        {
            _clock.Advance(500);
            StuckDb.Step();
            AddDue();
            if (scenario == "fault") InjectFault(s, liftOf);
            await LiftTroubleAsync(s, rt, gateway, repo, liftOf);
            if (_offline > 0 && s % (_offline * 120) == 60 && _fleet.Cars.Values.ElementAt(_hand.Next(13)) is var lost) { lost.Lost = true; _back[lost.Id] = s + 30; }
            foreach (var (id, until) in _back.Where(x => s >= x.Value).ToList()) { _fleet.Cars[id].Lost = false; _back.Remove(id); }
            if (_cancel > 0 && s % (_cancel * 2) == 0 && s > 60 && store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).ToList() is { Count: > 0 } live)
                await HandAsync(async () => Log($"业务取消、改车 {(await co.CancelJobAsync(live[_hand.Next(live.Count)].JobId, now, _hand.Next(2) == 0, "测试")).State}"));
            if (_manual > 0 && s % (_manual * 2) == 0 && s > 60) { int at = now; await HandAsync(() => ByHandAsync(co, rt, builder, at)); }
            _fleet.Step();
            stations?.Watch(_fleet.Cars.Values, t => { if (!_fleet.Violations.Contains(t)) _fleet.Bad(t); });
            foreach (var p in _plcs) p.Step();
            foreach (var (id, st) in _fleet.Statuses()) gateway.PostStatus(id, st);
            long tp = Stopwatch.GetTimestamp();
            if (s % 2 == 0) try { await rt.PumpAsync(); } catch (TimeoutException) when (_kfail > 0) { }
            if (s % 2 == 0) pumps.Add(Stopwatch.GetElapsedTime(tp).TotalMilliseconds);
            var ks = await rt.QueryAsync();
            now = ks.NowTick;
            int fresh = ks.Alarms.Count;
            while (fresh > 0 && !ReferenceEquals(ks.Alarms[fresh - 1], lastAlarm)) fresh--;
            foreach (var a in ks.Alarms.Skip(fresh))
            {
                if (a.RmsId is int ar) Trace(ar, -1, "内核 " + a.Message); else foreach (Match m in Regex.Matches(a.Message, @"\b10\d\d\b")) Trace(int.Parse(m.Value), -1, "内核 " + a.Message);
                if (Environment.GetEnvironmentVariable("DUMP") is { Length: > 0 } dump && a.RmsId is int dr && a.Message.Contains(dump)) Dump(dr, -1, a.Message, 30);
                if (a.Level >= AlarmLevel.Warning) Log($"内核 {a.Kind} {a.Message}");
            }
            if (ks.Alarms.Count > 0) lastAlarm = ks.Alarms[^1];

            long t = Stopwatch.GetTimestamp();
            try { await co.TickAsync(now); } catch (Exception) when (_dbFail > 0) { }   // 正式宿主也是记日志后接着下一拍
            double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            sumTick += ms; maxTick = Math.Max(maxTick, ms);
            if (co.CurrentRound is { IsCompleted: false } round)
            {
                try { await round; } catch (Exception) when (_dbFail > 0) { }   // 下一拍 TickAsync 会再抛一次，由宿主记日志
                ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                rounds++; sumRound += ms; maxRound = Math.Max(maxRound, ms);
                maxCommit = Math.Max(maxCommit, ms - policy.Last);
                long tb = Stopwatch.GetTimestamp(); await builder.BuildAsync(); double mb = Stopwatch.GetElapsedTime(tb).TotalMilliseconds; builds++; sumBuild += mb; maxBuild = Math.Max(maxBuild, mb);
                if (ms > 1000 && slow.Count < 400 && co.ReportsSnapshot().LastOrDefault(r => r.Dispatch is not null)?.Dispatch is { } q)
                    slow.Add((ms, $"{ms:F0} ms：候选车 {q.Scope.CandidateRmsIds.Count}，看了 {q.Scope.ScannedJobIds.Count} 单，试算 {q.TrialsUsed} 次、展开 {q.PlanningExpansionsUsed} 步，派出 {q.Assignments.Count}；没派 {string.Join("，", q.Skipped.GroupBy(k => k.Reason).Select(g => $"{g.Key} {g.Count()}"))}"));
            }
            t = Stopwatch.GetTimestamp();
            await bridge.TickAsync();
            // 时钟是假的，一步 0.5 秒其实只过了几毫秒：放开锁以后在后台接着做的先等它做完，不然凭空多算一拍。写库会卡住、会失败的场景不等：那要时钟往前走才有结果
            while (_jhang == 0 && _hang == 0 && _kfail == 0 && (Following(bridge) || Following(co))) await Task.Yield();
            maxBridge = Math.Max(maxBridge, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            await Task.Delay(1);   // 让邮箱、提升机轮询这些后台任务跑一跑

            // ---------- 统计 ----------
            WatchIdleGrants(ks, gateway);
            WatchQueued(ks, rt);
            WatchHints(ks, store, co, gateway);
            foreach (var v in ks.Vehicles)
            {
                if (v.ContinuationGoal is not null) { evadeSteps++; if (evading.Add(v.RmsId)) { evades++; if (v.RequestId is string er) _evadesOf[er] = _evadesOf.GetValueOrDefault(er) + 1; } } else evading.Remove(v.RmsId);
                if (v.HoldBlocker is { Blockers.Count: > 0 }) holdSteps++;
            }
            foreach (var j in store.All().Where(j => j.Kind == IntentKind.Relocation && j.JobId.StartsWith("YLD-") && JobRules.IsActive(j.Status))) { yieldSteps++; yields.Add(j.JobId); }
            foreach (var g in _fleet.Cars.Values.GroupBy(c => _map.LayerOf(c.Cell)))
            {
                peak[g.Key] = Math.Max(peak[g.Key], g.Count());
                if (cfg.Layer.MaxVehicles is { } mv0 && g.Count() > mv0[g.Key]) overSteps++;
                if (cfg.Layer.MaxVehicles is { } mv && g.Count() > mv[g.Key] && over.Add((g.Key, g.Count())))
                {
                    Console.WriteLine($"[{s / 120} 分] 第 {g.Key} 层有 {g.Count()} 台车，超过上限 {mv[g.Key]}：" + string.Join("；", g.Select(c => $"车{c.Id} {_codes.CodeOf(c.Cell)} {string.Join(",", store.All().Where(j => j.ClaimedBy == c.Id && JobRules.IsActive(j.Status)).Select(j => j.JobId))}")));
                    foreach (var c in g) Dump(c.Id, -1, $"超过上限 车{c.Id} 第{g.Key}层", 2);
                }
            }
            var al = co.AlarmsSnapshot();
            if (al.Count < alarms) alarms = 0;
            for (; alarms < al.Count; alarms++)
            {
                Log("执行器 " + al[alarms]);
                if (Regex.Match(al[alarms], @"^\[\d+\] (\S+) 放回待派（车(\d+)）") is { Success: true } pb) (_putBacks.TryGetValue(pb.Groups[1].Value, out var list) ? list : _putBacks[pb.Groups[1].Value] = []).Add(int.Parse(pb.Groups[2].Value));
            }
            if (s % 20 == 0)
            {
                var active = store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => g.First());
                if (_table.All().Any(r => r.Status == 0)) idleSteps += 20 * _fleet.Cars.Keys.Count(id => !active.ContainsKey(id));
                foreach (var c in _fleet.Cars.Values)
                {
                    // 在充电的不算停着：不然充够 10 分钟、刚接到离桩就会误报
                    if (still[c.Id].Cell != c.Cell || active.TryGetValue(c.Id, out var now0) && now0.Kind == IntentKind.Charging) { still[c.Id] = (c.Cell, s); continue; }
                    if (s - still[c.Id].Step == 360 && active.TryGetValue(c.Id, out var js) && js.Kind != IntentKind.Charging && !liftOf.ContainsKey(c.Cell))
                        await DumpLayer(rt, c.Id, store, "停了 3 分钟");
                    if (s - still[c.Id].Step == 1200 && active.TryGetValue(c.Id, out var j) && j.Kind != IntentKind.Charging && ++stops > 0)
                        Console.WriteLine($"[{s / 120} 分] 车{c.Id} 带着 {j.JobId}（{j.Status} 段{j.Segment} {_codes.CodeOf(j.Pickup.CellIdx)}→{_codes.CodeOf(j.Dropoff.CellIdx)}）在 {_codes.CodeOf(c.Cell)} 停了 10 分钟：{await Why(rt, c.Id)}；在等 {(co.WaitsSnapshot().TryGetValue(j.JobId, out var why) ? $"{why.Code} {(why.Cell is int wc ? _codes.CodeOf(wc) : "")} 车{why.RmsId}" : "-")}"
                            + (why?.Cell is int at ? "；相关的单 " + string.Join("、", store.All().Where(x => x.Kind == IntentKind.Transport && (x.Pickup.CellIdx == at || x.Dropoff.CellIdx == at)).Select(x => $"{x.JobId} {x.Status} {_codes.CodeOf(x.Pickup.CellIdx)}→{_codes.CodeOf(x.Dropoff.CellIdx)}{(co.WaitsSnapshot().TryGetValue(x.JobId, out var w2) ? " 等 " + w2.Code + " " + (w2.Cell is int c2 ? _codes.CodeOf(c2) : "") : "")}")) : ""));
                    if (s - still[c.Id].Step == 1200 && active.TryGetValue(c.Id, out var jh) && jh.Kind != IntentKind.Charging)
                        Console.WriteLine($"    占着终点的车：{await Holders(rt, store, jh.Segment == 1 ? jh.Pickup.CellIdx : jh.Dropoff.CellIdx)}");
                    if (s - still[c.Id].Step == 600 && liftOf.ContainsKey(c.Cell)) Dump(c.Id, LiftNo(c.Cell), $"车{c.Id} 在轿厢里停了 5 分钟", 8);
                    if (s % 1200 == 0 && s - still[c.Id].Step >= 1200 && active.TryGetValue(c.Id, out var jj) && jj.Kind != IntentKind.Charging && blocked.Add($"{c.Id}{jj.JobId}"))
                        Console.WriteLine($"    {jj.JobId} 终点巷道（{_codes.CodeOf(jj.Dropoff.CellIdx)}）：" + string.Join(" ", Enumerable.Range(0, _map.Height).Select(y => _map.GlobalOf(_map.LayerOf(jj.Dropoff.CellIdx), y * _map.Width + _map.Cells[jj.Dropoff.CellIdx].X)).Select(x => _map.Cells[x].Type != CellType.Cell ? "|" : _fleet.Goods.Contains(x) ? "货" : x == jj.Dropoff.CellIdx ? "★" : "空")));
                }
            }
            if (stations is not null && cfg.Dispatch.MaxOutboundPerPort is > 0 and var limit)
                foreach (var g in store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status) && j.JobId.StartsWith("RMS-") && _map.Cells[j.Dropoff.CellIdx].Type == CellType.Road).GroupBy(j => j.Dropoff.CellIdx).Where(g => g.Count() > limit))
                    if ($"出口 {_codes.CodeOf(g.Key)} 在途 {g.Count()} 台车，超过 {limit}" is var t2 && !_fleet.Violations.Contains(t2)) _fleet.Bad(t2);
            if (_table.Done.Count != doneSeen) { doneSeen = _table.Done.Count; doneStep = s; }
            if (s - doneStep > 3600) { stalled = true; break; }
            if (s % StepsPerHour == StepsPerHour - 1) Report($"第 {(s + 1) / StepsPerHour} 小时");
        }

        void Report(string what)
        {
            double h = (_clock.UtcNow - start).TotalHours;
            var left = _table.All();
            Console.WriteLine($"{what}：完成 {_table.Done.Count}（{_table.Done.Count / h:F0} 单/时），剩 {left.Count + _future.Count}，乘梯 {_fleet.Cars.Values.Sum(c => c.LiftRides)} 次；"
                + "各层 完成/剩余 " + string.Join(" ", layers.Select(l => $"{l}:{_table.Done.Count(x => LayerOf(x.Task) == l)}/{left.Count(r => LayerOf(r) == l)}")));
        }

        Report(stalled ? "!!! 30 分钟没有完成任何任务，停止" : "结束");
        Console.WriteLine($"每层车数最高 {string.Join(" ", peak.Select(p => $"{p.Key}:{p.Value}"))}；有单待派时车空闲 {idleSteps * 100.0 / Math.Max(1, (long)s * 13):F1}%；"
            + $"电量 {_fleet.Cars.Values.Min(c => c.Battery):F0}~{_fleet.Cars.Values.Max(c => c.Battery):F0}%；提升机运行 {_plcs.Average(p => p.BusySteps * 100.0 / Math.Max(1, s)):F0}%；没结束的换层组 {repo.Groups}");
        Console.WriteLine($"退让 {evades} 次共 {evadeSteps / 2} 秒；空闲让位 {yields.Count} 次共 {yieldSteps / 2} 秒；被别的车挡住共 {holdSteps / 2} 秒；停 10 分钟以上 {stops} 次；超层数上限 {over.Count} 种共 {overSteps / 2} 秒");
        Console.WriteLine($"派车轮 {rounds} 次，平均 {sumRound / Math.Max(1, rounds):F0} ms，最长 {maxRound:F0} ms；执行器拍平均 {sumTick / Math.Max(1, s):F1} ms，最长 {maxTick:F0} ms；桥接拍最长 {maxBridge:F0} ms；{wall.Elapsed.TotalSeconds:F0} 秒跑完 {s / (double)StepsPerHour:F2} 小时");
        Console.WriteLine($"派车轮拆开：算 平均 {policy.Ms / Math.Max(1, policy.Calls):F1} ms；提交和收尾 平均 {(sumRound - policy.Ms) / Math.Max(1, rounds):F1} ms、最长 {maxCommit:F0} ms；派出 {policy.Given} 单，一轮最多 {policy.MostGiven} 单；取一次全场快照 平均 {sumBuild / Math.Max(1, builds):F2} ms、最长 {maxBuild:F1} ms（{builds} 次）");
        Console.WriteLine($"派车轮试算：一轮最多 {policy.MostTrials} 次，用完名额 {policy.Cut} 轮，用完名额时一张都没派出 {policy.CutEmpty} 轮");
        Console.WriteLine($"算路：{PlanWatch.Text(plans.Plan)}；没跨拍的提交 {PlanWatch.Text(plans.Commit)}；跨了一拍、在内核循环里重算的 {PlanWatch.Text(plans.Again)}（其中排队 {plans.Queued}，被拒 {plans.Refused}）；内核每秒一拍 {PlanWatch.Text(pumps)}");
        Console.WriteLine($"任务备注写库 {_table.Remarks.Values.Sum()} 次：{string.Join("，", _table.Remarks.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}"))}");
        if (slow.Count > 0) Console.WriteLine($"派车轮超过 1 秒 {slow.Count} 次，最慢几次：" + string.Concat(slow.OrderByDescending(x => x.Ms).Take(5).Select(x => "\n  " + x.Text)));
        var oldest = _table.All().Where(r => r.Status == 0).OrderBy(r => r.CreateTime).Take(3).ToList();
        if (oldest.Count > 0) Console.WriteLine("最早还没派的单：" + string.Join("；", oldest.Select(r => $"{r.TaskNo} {r.StartCell}→{r.EndCell}，{(_clock.UtcNow - r.CreateTime!.Value).TotalMinutes:F0} 分")));
        if (co.ReportsSnapshot().LastOrDefault(r => r.Dispatch is not null)?.Dispatch is { } last)
            Console.WriteLine($"最后一轮后面没看 {last.NotReached} 单，没派的原因：{string.Join("，", last.Skipped.GroupBy(k => k.Reason).Select(g => $"{g.Key} {g.Count()}（例 {g.First().JobId} {g.First().Detail}）"))}");
        if (stalled)
        {
            foreach (int id in _fleet.Cars.Keys)
                Console.WriteLine($"  车{id} {_codes.CodeOf(_fleet.Cars[id].Cell)} 载货{_fleet.Cars[id].Loaded}：{await Why(rt, id)}；作业 "
                    + string.Join(",", store.All().Where(j => j.ClaimedBy == id && JobRules.IsActive(j.Status)).Select(j => $"{j.JobId} {j.Status} 段{j.Segment} {_codes.CodeOf(j.Pickup.CellIdx)}→{_codes.CodeOf(j.Dropoff.CellIdx)}")));
            foreach (var p in _plcs) Console.WriteLine("  提升机 " + p.Text);
        }
        bool Outbound(BusinessTask r) => _map.Cells[Cell(r.EndCell)].Type == CellType.Road;
        Console.WriteLine($"完成入库 {_table.Done.Count(x => !Outbound(x.Task))}，出库 {_table.Done.Count(x => Outbound(x.Task))}"
            + (stations is null ? "" : $"；出口放货 {stations.Drops} 次，货取走后平均 {stations.Gaps.DefaultIfEmpty().Average():F0} 秒放下一托；驮货进口 {stations.Entered} 次，其中站台不能放还开进去 {stations.EnteredDown.Count} 次（那时已经坏了 {string.Join("、", stations.EnteredDown.Order())} 秒）"));
        Console.WriteLine($"放行了车却停着满 {IdleGrantSteps / 2} 秒 {_idleGrants} 次，最长 {_idleGrantMax / 2} 秒");
        Console.WriteLine($"排队等路、没有车挡着却停满 60 秒 {_queuedStuck} 次");
        Console.WriteLine($"该走却停满 20 秒、任务上没有提示 {_silentStops} 次；没有任务号可提示的充电、移位 {_silentIdle} 次；提示里说不出是哪台车共 {_unnamedSteps / 2} 秒");
        if (_fleet.Blanks + _fleet.Misreads > 0) Console.WriteLine($"漏扫 {_fleet.Blanks} 格，误读 {_fleet.Misreads} 次");
        Console.WriteLine($"放回待派 {_putBacks.Sum(x => x.Value.Count)} 次，同一单最多 {_putBacks.Values.Select(x => x.Count).DefaultIfEmpty().Max()} 次，又派回同一台车再放回 {_putBacks.Values.Sum(x => x.Count - x.Distinct().Count())} 次；同一趟最多让路 {_evadesOf.Values.DefaultIfEmpty().Max()} 次");
        Console.WriteLine($"没人管的充电、移位作业 {store.All().Count(j => j.Kind != IntentKind.Transport && j.Status == JobStatus.New)} 条");
        Console.WriteLine($"写库卡住 {StuckDb.Count} 次；核对放行 {outgoing.Permits} 次、路线 {outgoing.Routes} 条，都要先写进库再发");
        Console.WriteLine($"危险动作 {_fleet.Violations.Count} 条" + string.Concat(_fleet.Violations.Take(8).Select(v => "\n  " + v)));
        Console.WriteLine("日志 / 告警：" + string.Concat(_logs.Values.OrderByDescending(x => x.Count).Where((x, i) => i < 16 || Regex.IsMatch(x.Sample, "放回待派（|越界|转故障|经常收不到格码")).Select(x => $"\n  {x.Count,6} 次 {(x.Sample.Length > 210 ? x.Sample[..210] : x.Sample)}")));
        co.RequestStop();
        await gateway.DisposeAsync();
        await rt.DisposeAsync();
        return stalled || _fleet.Violations.Count > 0 ? 1 : 0;
    }

    /// <summary>每 10 分钟随机一台车故障 2 分钟（不在轿厢里）</summary>
    private void InjectFault(int s, Dictionary<int, PlcSim> liftOf)
    {
        if (s % 1200 == 600 && _fleet.Cars.Values.ElementAt(_rnd.Next(13)) is var c && !liftOf.ContainsKey(c.Cell)) { c.Faulty = true; _faultUntil[c.Id] = s + 240; }
        foreach (var (id, until) in _faultUntil.ToList())
            if (s >= until) { _fleet.Cars[id].Faulty = false; _faultUntil.Remove(id); }
    }

    private bool _liftStopped;
    private int Minute(string name) => extra.TryGetValue(name, out var m) ? int.Parse(m!) * 120 : -1;
    private readonly double _cabFault = extra.TryGetValue("cabfault", out var ca) ? double.Parse(ca!) : 0;
    private readonly Dictionary<int, int> _cabUntil = [];

    /// <summary>1 号提升机坏了、被人停用、人结束卡在它上面的换层；在轿厢里的车闪故障</summary>
    private async Task LiftTroubleAsync(int s, SiteRuntime rt, TcpVehicleGateway gateway, RepoFake repo, Dictionary<int, PlcSim> liftOf)
    {
        var lift = _map.Facilities!.Where(f => f.Kind == ResourceKind.Lift).MinBy(f => f.Id)!;
        if (s == Minute("liftbad")) _plcs[0].Broken = true;
        if (!_liftStopped && Minute("liftstop") is > 0 and var at && s >= at)
        {
            var owner = (await rt.QueryAsync()).Leases.FirstOrDefault(l => l.Status == LeaseStatus.Held && l.Resource.Kind == ResourceKind.Lift && l.Resource.Id == lift.Id)?.OwnerRmsId;
            if (owner is null && extra.ContainsKey("liftheld")) return;
            _liftStopped = true;
            await rt.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(lift.Id), "页面停用提升机"));
            Console.WriteLine($"[{s / 120} 分] 停用提升机 {lift.Code}，当时{(owner is int r ? $"车{r} 占着它，在 {_codes.CodeOf(_fleet.Cars[r].Cell)}" : "没有车占着它")}");
        }
        if (Minute("liftend") is > 0 and var every && s % every == 0)
            foreach (var c in _fleet.Cars.Values.Where(c => gateway.View(c.Id)?.LiftId == lift.Id && _plcs[0].Broken))
            {
                var (done, why) = await gateway.EndLiftAsync(c.Id, lift.Id);
                if (done) repo.DeleteLift(lift.Code.Replace("LIFT-", ""));
                Log($"人工结束换层 {done}：{why}");
            }
        foreach (var (id, until) in _cabUntil.Where(x => s >= x.Value).ToList()) { _fleet.Cars[id].Faulty = false; _cabUntil.Remove(id); }
        if (_cabFault > 0 && s % 20 == 0)
            foreach (var c in _fleet.Cars.Values.Where(c => !c.Faulty && liftOf.ContainsKey(c.Cell)))
                if (_hand.NextDouble() < _cabFault) { c.Faulty = true; _cabUntil[c.Id] = s + 10; Log("在轿厢里闪故障"); }
    }

    private const int IdleGrantSteps = 30;
    private readonly Dictionary<int, (string Mark, int Steps)> _idleGrant = [];
    private int _idleGrants, _idleGrantMax;

    /// <summary>内核放行了、车手上却没有指令（不算等提升机、故障、断线）：停满 15 秒记一次，打印内核和执行器各自的状态</summary>
    private void WatchIdleGrants(SiteSnapshot ks, TcpVehicleGateway gateway)
    {
        foreach (var v in ks.Vehicles)
        {
            var car = _fleet.Cars[v.RmsId];
            string mark = $"{v.RouteId} {v.ConfirmedStep}";
            if (v.RouteId is null || v.GrantedStep <= v.ConfirmedStep || car.Cmd is not null || car.Lost || car.Faulty || gateway.View(v.RmsId)!.LiftId is not null) { _idleGrant.Remove(v.RmsId); continue; }
            int n = _idleGrant.TryGetValue(v.RmsId, out var old) && old.Mark == mark ? old.Steps + 1 : 1;
            _idleGrant[v.RmsId] = (mark, n);
            _idleGrantMax = Math.Max(_idleGrantMax, n);
            if (n != IdleGrantSteps || ++_idleGrants > 5) continue;
            const BindingFlags all = BindingFlags.NonPublic | BindingFlags.Instance;
            var exec = ((System.Collections.IDictionary)typeof(TcpVehicleGateway).GetField("_exec", all)!.GetValue(gateway)!)[v.RmsId]!;
            string Field(string f) => $"{f}={exec.GetType().GetField(f, all)!.GetValue(exec) switch { Route r => $"{r.RouteId}/{r.LastStep}步", System.Collections.ICollection c => c.Count.ToString(), var x => x ?? "空" }}";
            Console.WriteLine($"@放行不动 [{_clock.UtcNow:HH:mm:ss}] 车{v.RmsId} 在 {_codes.CodeOf(car.Cell)}，内核 {v}\n  执行器 "
                + string.Join(" ", new[] { "_online", "_cell", "_route", "_done", "_pending", "_via", "_exec", "_permitted", "_cancelling", "_task", "_unsaved", "_asking", "_lastAskFull", "_stopping", "_recovered", "_service", "_invalidateRequestId", "_settleCell", "_settleCount", "_lift", "_liftResume", "_liftRiding", "_carFaulted" }.Select(Field)));
            Dump(v.RmsId, -1, $"车{v.RmsId} 放行了不动", 3);
        }
    }

    private readonly Dictionary<int, (string Mark, int Steps)> _queued = [];
    private int _queuedStuck;

    /// <summary>在排队等路、停着满 60 秒、又没有车挡着：打印内核里这台车排队的原因和重试情况</summary>
    private void WatchQueued(SiteSnapshot ks, SiteRuntime rt)
    {
        foreach (var v in ks.Vehicles)
        {
            string mark = $"{v.PendingGoal} {v.LastConfirmed.CellIdx}";
            if (v.PendingGoal is null || v.HoldBlocker is not null || _fleet.Cars[v.RmsId] is { Cmd: not null } or { Lost: true } or { Faulty: true }) { _queued.Remove(v.RmsId); continue; }
            int n = _queued.TryGetValue(v.RmsId, out var old) && old.Mark == mark ? old.Steps + 1 : 1;
            _queued[v.RmsId] = (mark, n);
            if (n != 120 || ++_queuedStuck > 5) continue;
            const BindingFlags all = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
            var car = ((System.Collections.IDictionary)typeof(SiteRuntime).GetField("_vehicles", all)!.GetValue(rt)!)[v.RmsId]!;
            string Get(string name) => $"{name}={(car.GetType().GetField(name, all)?.GetValue(car) ?? car.GetType().GetProperty(name, all)?.GetValue(car)) switch { Route r => $"{r.RouteId}/{r.LastStep}步", var x => x ?? "空" }}";
            Console.WriteLine($"@排队不动 [{_clock.UtcNow:HH:mm:ss}] 车{v.RmsId} 在 {_codes.CodeOf(v.LastConfirmed.CellIdx)} 去 {_codes.CodeOf(v.PendingGoal.Value)}，第 {ks.NowTick} 拍 "
                + string.Join(" ", new[] { "Pending", "NextRetryTick", "LastTrialTick", "RetryOwed", "Route", "ConfirmedStep", "GrantedStep", "Residual", "State", "Load", "Freeze", "IsClosing", "CancelRequested", "AwaitsIdle", "PendingReeval", "PendingCause", "PlanningInFlightCount", "Continuation" }.Select(Get)));
            foreach (var u in ks.Vehicles.Where(u => u.RmsId != v.RmsId && u.LastConfirmed.Layer == v.LastConfirmed.Layer)) Console.WriteLine($"    同层 车{u.RmsId} 在 {_codes.CodeOf(u.LastConfirmed.CellIdx)} {u.State} 停滞{u.Stalled} 路线 {u.RouteId} {u.ConfirmedStep}/{u.GrantedStep} 占 {string.Join(" ", u.OccupiedCells.Select(c => _codes.CodeOf(c)))}");
        }
    }

    private readonly Dictionary<int, (string Mark, int Steps)> _silent = [];
    private int _silentStops, _silentIdle, _unnamedSteps;
    private readonly Dictionary<string, List<int>> _putBacks = [];   // 作业 → 依次在哪些车上被放回
    private readonly Dictionary<string, int> _evadesOf = [];         // 行走请求 → 临时让过几次路

    /// <summary>车有地方要去、却停着满 20 秒（不算故障、断线、换层、取消中）：任务上应该写着在等什么</summary>
    private void WatchHints(SiteSnapshot ks, IJobStore store, DispatchCoordinator co, TcpVehicleGateway gateway)
    {
        var waits = co.WaitsSnapshot();
        var jobs = store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status) && j.Status is not (JobStatus.ManualRequired or JobStatus.Closing)).ToLookup(j => j.ClaimedBy!.Value);
        foreach (var v in ks.Vehicles)
        {
            var car = _fleet.Cars[v.RmsId];
            var j = jobs[v.RmsId].FirstOrDefault();
            string mark = $"{j?.JobId} {v.LastConfirmed.CellIdx}";
            if (j is null || (v.RouteId ?? (object?)v.PendingGoal ?? v.ContinuationGoal) is null || v.State is not (VehicleState.Idle or VehicleState.Working) || v.Closing || v.CancelPending
                || car.Cmd is not null || car.Lost || car.Faulty) { _silent.Remove(v.RmsId); continue; }
            int n = _silent.TryGetValue(v.RmsId, out var old) && old.Mark == mark ? old.Steps + 1 : 1;
            _silent[v.RmsId] = (mark, n);
            var w = waits.GetValueOrDefault(j.JobId) ?? co.CarWaitsSnapshot().GetValueOrDefault(v.RmsId);
            if (w is { Code: TaskWait.TrafficQueue }) _unnamedSteps++;
            if (n != 40 || w is not null) continue;
            if (j.Kind != IntentKind.Transport) { _silentIdle++; continue; }
            if (++_silentStops > 5) continue;
            Console.WriteLine($"@停着没提示 [{_clock.UtcNow:HH:mm:ss}] 车{v.RmsId} 在 {_codes.CodeOf(car.Cell)}，{j.JobId} {j.Status} 段{j.Segment} {_codes.CodeOf(j.Pickup.CellIdx)}→{_codes.CodeOf(j.Dropoff.CellIdx)}：执行器 {gateway.View(v.RmsId)}；{v}");
        }
    }

    private readonly Dictionary<int, int> _back = [];   // 断线的车 → 第几步连回来

    /// <summary>
    /// 人点一下。写库会失败的场景不原地等结果：失败的要等时钟往前走才重写，停着时钟等就永远等不到。没写成的正式也是报错给点的人，记一笔
    /// </summary>
    private async Task HandAsync(Func<Task> click)
    {
        async Task Run() { try { await click(); } catch (Exception ex) when (_dbFail > 0 || _kfail > 0) { Log($"人工操作没成：{ex.GetBaseException().Message}"); } }
        var doing = Run();
        if (_dbFail == 0 && _kfail == 0) await doing;
    }

    /// <summary>随机一次人工操作：和派车、充电、调车抢同一台车。规则同 KernelManualCommandHandler：有作业的车不能人工换层</summary>
    private async Task ByHandAsync(DispatchCoordinator co, SiteRuntime rt, StrategySnapshotBuilder builder, int now)
    {
        int rms = 1001 + _hand.Next(13);
        var snap = await builder.BuildAsync();
        switch (_hand.Next(5))
        {
            case 0: Log($"人工去充电 {(await co.GoChargeAsync(rms)).Done}"); break;
            case 1: case 2: Log($"人工结束充电 {(await co.EndChargeAsync(snap.Vehicles.FirstOrDefault(v => v.ActivePurpose == DispatchPurpose.Charging)?.RmsId ?? rms, now)).Done}"); break;
            case 3:
                var ch = snap.Chargers[_hand.Next(snap.Chargers.Count)];
                var res = Resource.ChargingPoint(ch.CellIdx);
                if (!ch.Healthy) await rt.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(res));
                else if (snap.Chargers.Count(c => !c.Healthy) < 3) Log($"人工停用充电位 {(await co.DisableChargerAsync(new ChargerConfig(ch.Code, ch.Layer, ch.CellIdx, ch.EntryAxis), () => rt.StartManualAsync(new ManualCommand.QuarantineResource(res, "测试")), now, "测试")).Result?.Accepted}");
                break;
            case 4:
                if (snap.Vehicles.First(v => v.RmsId == rms).ActiveClaimJobId is null && await co.LayerParkingGoalAsync(1 + _hand.Next(11)) is { } goal) Log($"人工换层 {(await rt.SubmitMoveAsync(MoveAdmission.Manual, rms, goal.CellIdx)).Accepted}");
                break;
        }
    }

    private async Task<string> Why(SiteRuntime rt, int id)
    {
        var v = (await rt.QueryAsync()).Vehicles.First(x => x.RmsId == id);
        return $"{v.State}{(v.Closing ? " 收尾中" : "")}{(v.ManualRequired ? " 待人工" : "")}{(v.CancelPending ? " 取消中" : "")} 路线 {v.RouteId ?? "-"} 确认步 {v.ConfirmedStep}/许可 {v.GrantedStep} 排队目标 {(v.PendingGoal is int g ? _codes.CodeOf(g) : "-")} 挡住 "
            + (v.HoldBlocker is { } b ? $"{b.Reason} 车{string.Join("、", b.Blockers)}" : "-");
    }

    /// <summary>
    /// 每层按先后造任务：入库 = 层间线取货格 → 最里面的空货位，出库 = 最外面的有货货位 → 层间线放货格；
    /// 同一巷道隔若干单才再用，免得先后颠倒互相堵死。避让点、充电位不放货。
    /// </summary>
    private void BuildTasks(int[] layers)
    {
        var t0 = _clock.UtcNow;
        var rows = new List<(DateTime At, string From, string To)>();
        var counts = new List<int>();
        int laneCount = 0;
        foreach (var (l, li) in layers.Select((l, i) => (l, i)))
        {
            var lanes = Lanes(l);
            laneCount = lanes.Count;
            var full = lanes.Select(x => _rnd.Next(x.Count + 1)).ToArray();   // 每条巷道最里面几格已有货
            for (int i = 0; i < lanes.Count; i++) _fleet.Goods.UnionWith(lanes[i].Take(full[i]));
            int want = scenario == "skew" ? (l is 3 or 4 or 5 ? perLayer * 2 : perLayer / 3) : perLayer;
            int gap = Math.Min(15, lanes.Count / 2), tries = 0;
            var recent = new Queue<int>();
            int n = 0, run = 0, k = 0;
            bool inbound = false;
            var use = new bool?[lanes.Count];   // 连着下单时一条通道只入库或只出库：WMS 不会把还没出空的货位分给新单
            if (_batch > 0) gap = Math.Min(gap, 3);
            while (n < want && tries++ < want * 50)
            {
                if (run > 0 && (inbound ? full[k] < lanes[k].Count : full[k] > 0)) run--;
                else
                {
                    run = _batch > 0 ? _rnd.Next(_batch) : 0;
                    inbound = _rnd.Next(2) == 0;
                    var can = Enumerable.Range(0, lanes.Count).Where(i => !recent.Contains(i) && (inbound ? full[i] < lanes[i].Count : full[i] > 0) && (_batch == 0 || use[i] is null || use[i] == inbound)).ToList();
                    if (can.Count == 0) { run = 0; continue; }
                    k = can[_rnd.Next(can.Count)];
                    use[k] = inbound;
                }
                int line = _stationSeconds > 0 ? (inbound ? new[] { 2, 7 } : [4, 9])[_rnd.Next(2)] : new[] { 2, 4, 7, 9 }[_rnd.Next(4)];   // 模拟站台时同现场：X2、X7 入库，X4、X9 出库
                recent.Enqueue(k);
                if (recent.Count > gap) recent.Dequeue();
                var at = scenario switch
                {
                    "bylayer" => t0.AddHours(-1).AddSeconds((li * perLayer + n) * 1.0),   // 一层一层地下单，每秒一单
                    "arrive" => t0.AddSeconds(n * hours * 3600 / perLayer + li),
                    _ => t0.AddMinutes(-10).AddSeconds(n * 0.2 + li * 0.01),              // 各层同时下单
                };
                rows.Add(inbound ? (at, $"{l:D2}-{line:D2}-03", _codes.CodeOf(lanes[k][full[k]++])!) : (at, _codes.CodeOf(lanes[k][--full[k]])!, $"{l:D2}-{line:D2}-02"));
                n++;
            }
            counts.Add(n);
        }
        long no = 0;
        foreach (var (at, from, to) in rows.OrderBy(r => r.At)) _future.Add((at, new BusinessTask(++no, no, 1, 0, from, to, null, 1, at, 0, null)));
        AddDue();
        Console.WriteLine($"场景 {scenario}，种子 {seed}：{rows.Count} 单（每层 {string.Join("/", counts)}），每层约 {laneCount} 条货位巷道，初始有货 {_fleet.Goods.Count} 格");
    }

    /// <summary>
    /// 到时间的单放进业务表。同一货位前一张出库单还没做完，后一张先不下：WMS 不会给还没入库的货下出库单；dup=1 不管这条。
    /// 模拟站台时，同一个站台前一托还没取走，后一张入库单先不下：现场是货到了站台才有四向车单（同起点两张都没派车的单，规则是都不派）
    /// </summary>
    private void AddDue()
    {
        bool Station(string code) => _map.Cells[Cell(code)].Type != CellType.Cell;
        var open = _table.All().Where(r => !Station(r.StartCell) || r.Status < 3).Select(r => r.StartCell).ToHashSet();
        for (int i = 0; i < _future.Count;)
        {
            var (at, row) = _future[i];
            if (at <= _clock.UtcNow && (open.Add(row.StartCell) || (Station(row.StartCell) ? _stationSeconds == 0 : _dup))) { _table.Add(row); _future.RemoveAt(i); }
            else i++;
        }
    }

    /// <summary>货位只能沿 Y 进出：同一列连续的货位为一条巷道，从挨着轨道的一头进出（两头都通时只用 Y 小的一头），离进出口远的在前</summary>
    private List<List<int>> Lanes(int layer)
    {
        var keep = new HashSet<int> { Cell($"{layer:D2}-08-03"), Cell($"{layer:D2}-05-25") };
        var lanes = new List<List<int>>();
        CellType At(int x, int y) => y < 0 || y >= _map.Height ? CellType.Wall : _map.Cells[_map.GlobalOf(layer, y * _map.Width + x)].Type;
        for (int x = 0; x < _map.Width; x++)
            for (int y = 0; y < _map.Height; y++)
            {
                if (At(x, y) != CellType.Cell) continue;
                int top = y;
                while (At(x, y + 1) == CellType.Cell) y++;
                var cells = Enumerable.Range(top, y - top + 1).Select(i => _map.GlobalOf(layer, i * _map.Width + x)).ToList();
                if (cells.Any(keep.Contains)) continue;
                if (_batch > 0 && cells.Count > 1 && At(x, top - 1) == CellType.Road && At(x, y + 1) == CellType.Road) { lanes.Add(cells.Take(cells.Count / 2).Reverse().ToList()); lanes.Add(cells.Skip(cells.Count / 2).ToList()); }
                else if (At(x, top - 1) == CellType.Road) { cells.Reverse(); lanes.Add(cells); }
                else if (At(x, y + 1) == CellType.Road) lanes.Add(cells);
            }
        return lanes;
    }

    private void Draw(int layer)
    {
        Console.WriteLine($"第 {layer} 层，宽 {_map.Width} 高 {_map.Height}。#禁用 =轨道 +路口 .货位 C充电 L提升机；n 禁停；后面是货位组尾号");
        var lift = _map.Facilities!.Where(f => f.Kind == ResourceKind.Lift).SelectMany(f => f.Cells).Where(c => c.Layer == layer).Select(c => _map.GlobalOf(c.Layer, c.CellIdx)).ToHashSet();
        for (int y = 0; y < _map.Height; y++)
            Console.WriteLine($"{y,3} | " + string.Join(" ", Enumerable.Range(0, _map.Width).Select(x =>
            {
                int c = _map.GlobalOf(layer, y * _map.Width + x);
                var m = _map.Cells[c];
                char ch = lift.Contains(c) ? 'L' : m.Type switch { CellType.Wall => '#', CellType.Cell => '.', CellType.Charger => 'C', CellType.Road => '=', _ => '+' };
                return $"{ch}{(m.NoStop ? 'n' : ' ')}{(m.GroupCode is { Length: >= 5 } g ? g[^5..] : "     ")}";
            })));
        Console.WriteLine($"左上第一格 = {string.Join(" ", Enumerable.Range(0, _map.LayerSize).Select(i => _codes.CodeOf(_map.GlobalOf(layer, i))).Where(x => x is not null).Take(3))}");
    }
}

/// <summary>照常选车，另外记用了多久、试算了几次、名额用完几轮</summary>
sealed class Timed(IDispatchPolicy inner) : IDispatchPolicy
{
    public double Ms, Last;
    public int Calls, Given, MostGiven, MostTrials, Cut, CutEmpty;
    public AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget)
    {
        long t = Stopwatch.GetTimestamp();
        var r = inner.Assign(snap, planner, budget);
        Last = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
        Ms += Last; Calls++; Given += r.Assignments.Count;
        MostGiven = Math.Max(MostGiven, r.Assignments.Count); MostTrials = Math.Max(MostTrials, r.TrialsUsed);
        if (r.TrialsUsed >= budget.MaxTrialsPerRound || r.NotReached > 0 && !r.IsComplete) { Cut++; if (r.Assignments.Count == 0) CutEmpty++; }
        return r;
    }
}
