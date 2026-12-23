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

    private readonly int _batch = extra.TryGetValue("batch", out var b) ? int.Parse(b!) : 0;   // 同一条通道连着下几单（最多）；0 = 同一条通道隔若干单才再用

    private readonly bool _dup = extra.ContainsKey("dup");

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
    private async Task<string> Holders(SiteRuntime rt, InMemoryJobStore store, int cell)
    {
        var ks = await rt.QueryAsync();
        var cars = StrategySnapshotBuilder.HoldersOf(ks, cell).Select(id => $"车{id} 在 {_codes.CodeOf(_fleet.Cars[id].Cell)}，"
            + string.Join(",", store.All().Where(j => j.ClaimedBy == id && JobRules.IsActive(j.Status)).Select(j => $"{j.JobId} {j.Status} 段{j.Segment}")));
        var leases = ks.Leases.Where(l => l.Resource.Kind == ResourceKind.Cell && l.Resource.CellIdx == cell).Select(l => l.ToString());
        return $"{_codes.CodeOf(cell)}：{string.Join("；", cars)}；租约 {string.Join("；", leases)}";
    }

    private async Task DumpLayer(SiteRuntime rt, int rms, InMemoryJobStore store, string why)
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
        _fleet = new Fleet(_map);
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
        var store = new InMemoryJobStore("S");
        var tasks = new TaskStore(rms => store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status))?.JobId);
        var gateway = new TcpVehicleGateway(_map, model, new Codec(), _fleet, tasks, _clock,
            new VehicleGatewayOptions { TimerMs = 3, MailboxWarnDepth = 0, AckTimeoutMs = 10000, OfflineMs = 10000 }, lift: binding, log: GatewayLog, warn: s => { GatewayLog("!" + s); Log("网关 " + s); });
        var rt = new SiteRuntime(_map, [model], gateway, gateway, _clock, new InMemoryKernelStore());
        gateway.AttachPermitPort(rt.PermitPort);
        for (int i = 1; i <= 13; i++) gateway.AddVehicle(1000 + i);
        await rt.RecoverAsync();
        int[] layers = [.. _map.Layers!];
        for (int i = 0; i < 13; i++)
            _fleet.Cars[1001 + i] = new Fleet.Car
            {
                Id = 1001 + i, Battery = 55 + _rnd.Next(45), Axis = TravelAxis.Main,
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
        var builder = new StrategySnapshotBuilder("S", rt, _map, () => cfg, store, telemetry, _fleet.Cars.Keys.Select(r => new VehicleProfile(r)),
            KernelSessionFactory.ChargersOf(_map, _codes), () => _clock.UtcNow, rt.UtcOfTick(0));
        var moves = new KernelMoveGateway(rt);
        var co = new DispatchCoordinator("S", cfg, _map, new Dictionary<string, IVehicleAdapter> { [model.ModelId] = model }, store, moves, builder,
            new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => _clock.UtcNow) { TasksOfJob = tasks.LoadByJobAsync, CheckStations = _stationSeconds > 0, CodeOf = _codes.CodeOf };
        var stations = _stationSeconds > 0 ? new Stations(_map, _codes, _clock, _stationSeconds, new Random(seed)) : null;
        if (stations is not null) _fleet.OnStationDrop = (id, c) => stations.Dropped(id, c, t => _fleet.Bad(t, id));
        int now = 0;
        var bridge = new BusinessBridge(_map, _codes, _table, store, co, moves, (r, k, c) => gateway.ServiceAsync(r, k, c), async () => (await rt.QueryAsync()).Vehicles,
            () => now, () => _clock.UtcNow, options.Bridge, warn: s => Log("桥接 " + s), onGoodsChanged: (c, g) => rt.SetGoodsStateAsync(c, g), stations: stations);

        // ---------- 跑 ----------
        int steps = (int)(hours * StepsPerHour), doneSeen = 0, doneStep = 0, alarms = 0, rounds = 0, s = 0;
        var peak = layers.ToDictionary(l => l, _ => 0);
        double maxRound = 0, sumRound = 0, maxTick = 0, sumTick = 0, maxBridge = 0;
        long idleSteps = 0;
        var over = new HashSet<(int, int)>();
        var slow = new List<(double Ms, string Text)>();
        var blocked = new HashSet<string>();
        var evading = new HashSet<int>();
        var yields = new HashSet<string>();
        long evadeSteps = 0, yieldSteps = 0, holdSteps = 0;
        int evades = 0, stops = 0;
        bool stalled = false;
        Alarm? lastAlarm = null;
        var start = _clock.UtcNow;
        var wall = Stopwatch.StartNew();
        var still = _fleet.Cars.Keys.ToDictionary(k => k, _ => (Cell: -1, Step: 0));
        for (; s < steps && _table.Count + _future.Count > 0; s++)
        {
            _clock.Advance(500);
            AddDue();
            if (scenario == "fault") InjectFault(s, liftOf);
            _fleet.Step();
            stations?.Watch(_fleet.Cars.Values, t => { if (!_fleet.Violations.Contains(t)) _fleet.Bad(t); });
            foreach (var p in _plcs) p.Step();
            foreach (var (id, st) in _fleet.Statuses()) gateway.PostStatus(id, st);
            if (s % 2 == 0) await rt.PumpAsync();
            var ks = await rt.QueryAsync();
            now = ks.NowTick;
            int fresh = ks.Alarms.Count;
            while (fresh > 0 && !ReferenceEquals(ks.Alarms[fresh - 1], lastAlarm)) fresh--;
            foreach (var a in ks.Alarms.Skip(fresh))
            {
                if (a.RmsId is int ar) Trace(ar, -1, "内核 " + a.Message); else foreach (Match m in Regex.Matches(a.Message, @"\b10\d\d\b")) Trace(int.Parse(m.Value), -1, "内核 " + a.Message);
                if (a.Level >= AlarmLevel.Warning) Log($"内核 {a.Kind} {a.Message}");
            }
            if (ks.Alarms.Count > 0) lastAlarm = ks.Alarms[^1];

            long t = Stopwatch.GetTimestamp();
            await co.TickAsync(now);
            double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            sumTick += ms; maxTick = Math.Max(maxTick, ms);
            if (co.CurrentRound is { IsCompleted: false } round)
            {
                await round;
                ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                rounds++; sumRound += ms; maxRound = Math.Max(maxRound, ms);
                if (ms > 1000 && slow.Count < 400 && co.ReportsSnapshot().LastOrDefault(r => r.Dispatch is not null)?.Dispatch is { } q)
                    slow.Add((ms, $"{ms:F0} ms：候选车 {q.Scope.CandidateRmsIds.Count}，看了 {q.Scope.ScannedJobIds.Count} 单，试算 {q.TrialsUsed} 次、展开 {q.PlanningExpansionsUsed} 步，派出 {q.Assignments.Count}；没派 {string.Join("，", q.Skipped.GroupBy(k => k.Reason).Select(g => $"{g.Key} {g.Count()}"))}"));
            }
            t = Stopwatch.GetTimestamp();
            await bridge.TickAsync();
            maxBridge = Math.Max(maxBridge, Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            await Task.Delay(1);   // 让邮箱、提升机轮询这些后台任务跑一跑

            // ---------- 统计 ----------
            foreach (var v in ks.Vehicles)
            {
                if (v.ContinuationGoal is not null) { evadeSteps++; if (evading.Add(v.RmsId)) evades++; } else evading.Remove(v.RmsId);
                if (v.HoldBlocker is { Blockers.Count: > 0 }) holdSteps++;
            }
            foreach (var j in store.All().Where(j => j.Kind == IntentKind.Relocation && j.JobId.StartsWith("YLD-") && JobRules.IsActive(j.Status))) { yieldSteps++; yields.Add(j.JobId); }
            foreach (var g in _fleet.Cars.Values.GroupBy(c => _map.LayerOf(c.Cell)))
            {
                peak[g.Key] = Math.Max(peak[g.Key], g.Count());
                if (cfg.Layer.MaxVehicles is { } mv && g.Count() > mv[g.Key] && over.Add((g.Key, g.Count())))
                {
                    Console.WriteLine($"[{s / 120} 分] 第 {g.Key} 层有 {g.Count()} 台车，超过上限 {mv[g.Key]}：" + string.Join("；", g.Select(c => $"车{c.Id} {_codes.CodeOf(c.Cell)} {string.Join(",", store.All().Where(j => j.ClaimedBy == c.Id && JobRules.IsActive(j.Status)).Select(j => j.JobId))}")));
                    foreach (var c in g) Dump(c.Id, -1, $"超过上限 车{c.Id} 第{g.Key}层", 2);
                }
            }
            var al = co.AlarmsSnapshot();
            if (al.Count < alarms) alarms = 0;
            for (; alarms < al.Count; alarms++) Log("执行器 " + al[alarms]);
            if (s % 20 == 0)
            {
                var active = store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => g.First());
                if (_table.All().Any(r => r.Status == 0)) idleSteps += 20 * _fleet.Cars.Keys.Count(id => !active.ContainsKey(id));
                foreach (var c in _fleet.Cars.Values)
                {
                    if (still[c.Id].Cell != c.Cell) { still[c.Id] = (c.Cell, s); continue; }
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
        Console.WriteLine($"退让 {evades} 次共 {evadeSteps / 2} 秒；空闲让位 {yields.Count} 次共 {yieldSteps / 2} 秒；被别的车挡住共 {holdSteps / 2} 秒；停 10 分钟以上 {stops} 次；超层数上限 {over.Count} 种");
        Console.WriteLine($"派车轮 {rounds} 次，平均 {sumRound / Math.Max(1, rounds):F0} ms，最长 {maxRound:F0} ms；执行器拍平均 {sumTick / Math.Max(1, s):F1} ms，最长 {maxTick:F0} ms；桥接拍最长 {maxBridge:F0} ms；{wall.Elapsed.TotalSeconds:F0} 秒跑完 {s / (double)StepsPerHour:F2} 小时");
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
            + (stations is null ? "" : $"；出口放货 {stations.Drops} 次，货取走后平均 {stations.Gaps.DefaultIfEmpty().Average():F0} 秒放下一托"));
        Console.WriteLine($"危险动作 {_fleet.Violations.Count} 条" + string.Concat(_fleet.Violations.Take(8).Select(v => "\n  " + v)));
        Console.WriteLine("日志 / 告警：" + string.Concat(_logs.Values.OrderByDescending(x => x.Count).Take(16).Select(x => $"\n  {x.Count,6} 次 {(x.Sample.Length > 210 ? x.Sample[..210] : x.Sample)}")));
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

    /// <summary>到时间的单放进业务表。同一货位前一张出库单还没做完，后一张先不下：WMS 不会给还没入库的货下出库单；dup=1 不管这条</summary>
    private void AddDue()
    {
        var open = _table.All().Select(r => r.StartCell).ToHashSet();
        for (int i = 0; i < _future.Count;)
        {
            var (at, row) = _future[i];
            if (at <= _clock.UtcNow && (open.Add(row.StartCell) || _dup || _map.Cells[Cell(row.StartCell)].Type != CellType.Cell)) { _table.Add(row); _future.RemoveAt(i); }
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
