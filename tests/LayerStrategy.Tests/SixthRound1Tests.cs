using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Strategies.Execution;
using System.Reflection;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>第六轮第 1 轮（接单、派车）的用例，参数 round6 单独跑</summary>
static class SixthRound1Tests
{
    public static IEnumerable<Func<Task>> Cases(Action<bool, string> check) =>
    [
        () => { Starve(check); return Task.CompletedTask; },
        () => { WarnRace(check); return Task.CompletedTask; },
        () => { SameLoops(check); return Task.CompletedTask; },
        () => { WhoIsInWay(check); return Task.CompletedTask; },
    ];

    /// <summary>试算走不通时说得清是谁挡的：停着的车、正要停到起点上的车、没有车</summary>
    private static void WhoIsInWay(Action<bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var map = World.Map(1);
        map = map with { Cells = map.Cells.Select(c => c.X == 10 && c.Y != 5 ? c with { Type = CellType.Wall } : c).ToArray() };
        var cfg = StrategyConfig.Default();
        var car = World.Car(1, 1);
        int gate = World.Cell(1, 5 * World.W + 10), pick = World.Cell(1, 2 * World.W + 15);
        var job = new StrategyJob("A", 1, new PoseGoal(1, pick), new PoseGoal(1, pick + World.W), 0, t0, 1, JobStatus.New);
        string Who(OccupancyWindow[] others, int[] closed)
        {
            var snap = World.Snap(t0, [car], [job]) with { Occupancy = [new OccupancyWindow(1, 1, car.Pose.CellIdx, 0, Tick.Forever), .. others], BlockedCells = closed };
            var r = new SnapshotTrialPlanner(map, new Dictionary<string, IVehicleAdapter> { ["m"] = new FourWayModelAdapter("m") }, snap, cfg.Charging.EffectivePower, cfg, new StaticReachTable(map, cfg.Charging.EffectivePower, true))
                .PlanJob(new JobTrialRequest(1, car.Pose, snap.NowTick, job.Pickup, job.Dropoff, car.Context, car.Context with { Load = LoadState.Loaded }), new SearchLimit(50000));
            return $"{r.Status} {(r.InWay is null ? "说不准" : "[" + string.Join(",", r.InWay) + "]")}";
        }
        var got = (Who([], []), Who([new OccupancyWindow(2, 1, gate, 0, Tick.Forever)], []), Who([new OccupancyWindow(2, 1, gate, 0, Tick.Forever)], [gate]), Who([new OccupancyWindow(2, 1, pick, 101, Tick.Forever)], []), Who([], [gate]));
        check(got == ("Ok 说不准", "Infeasible [2]", "Infeasible [2]", "Infeasible [2]", "Infeasible []"), $"走不通是谁挡的：没挡 / 车停在通口 / 车停在通口且格被隔离 / 车正要停到起点 / 通口被隔离、没有车 = {got}");
    }

    /// <summary>“互相等”先分组再查：随机摆货、随机下单，和原来一张一张比的写法结果一样；3300 张单要多久</summary>
    private static void SameLoops(Action<bool, string> check)
    {
        const int W = 24, H = 14;   // y = 0、13 是主轨道，中间 12 格深的通道；偶数列两头通，奇数列 y = 1 封死（一头通）
        var cells = Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, i / W is 0 or H - 1 ? CellType.Road : i / W == 1 && i % W % 2 == 1 ? CellType.Wall : CellType.Cell)).ToArray();
        var lanes = Enumerable.Range(0, W).Select(x => new Lane(x, 0, Enumerable.Range(x % 2 == 1 ? 2 : 1, H - 2 - x % 2).Select(y => y * W + x).ToList(), TravelAxis.Cross)).ToList();
        var map = new SiteMap(W, H, cells, Lanes: lanes);
        var order = new LaneOrder(map);
        var storage = lanes.SelectMany(l => l.Cells).ToList();
        int bad = 0, rings = 0, runs = 600;
        for (int seed = 0; seed < runs; seed++)
        {
            var rnd = new Random(seed);
            var goods = storage.Where(_ => rnd.NextDouble() < 0.5).ToHashSet();
            var near = storage.Where(c => c % W < 4).ToList();   // 单子挤在几条通道里，容易绕成圈
            var jobs = new List<LaneJob>();
            for (int i = 0; i < 24; i++) jobs.Add(new LaneJob("J" + i, rnd.Next(4) == 0 ? null : near[rnd.Next(near.Count)], near[rnd.Next(near.Count)]));
            var inc = jobs.GroupBy(j => j.To).ToDictionary(g => g.Key, _ => new PlannedCargo("x"));
            var outg = jobs.Where(j => j.From is not null).GroupBy(j => j.From!.Value).ToDictionary(g => g.Key, _ => new PlannedCargo("x"));
            string Text(IReadOnlyDictionary<string, IReadOnlyList<LaneJob>> r) => string.Join(" / ", r.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + string.Join(">", x.Value.Select(j => j.Id))));
            string now = Text(order.Loops(jobs, goods, inc, outg)), old = Text(OldLoops(map, order, jobs, goods, inc, outg));
            if (now != old) bad++;
            if (old != "") rings++;
        }
        check(bad == 0 && rings > 20, $"“互相等”先分组再查，和原来的写法结果一样（{runs} 组随机，其中 {rings} 组有圈，{bad} 组不一样）");
    }

    /// <summary>改之前的写法，只用来对照</summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<LaneJob>> OldLoops(SiteMap map, LaneOrder order, IEnumerable<LaneJob> jobs, IReadOnlySet<int> goods, IReadOnlyDictionary<int, PlannedCargo> incoming, IReadOnlyDictionary<int, PlannedCargo> outgoing)
    {
        var left = jobs.ToList();
        var (now, inc, outg) = (goods.ToHashSet(), incoming.ToDictionary(), outgoing.ToDictionary());
        TaskWait? Wait(LaneJob j) => (j.From is int f ? order.Pickup(f, now, inc, outg) : null) ?? order.Dropoff(j.To, now, inc, outg);
        Dictionary<string, IReadOnlyList<LaneJob>> Rings()
        {
            var next = new Dictionary<LaneJob, LaneJob>();
            foreach (var j in left)
                if (Wait(j) is { Code: TaskWait.Inner or TaskWait.Outbound or TaskWait.Inbound, Cell: int c } w && left.Find(x => x != j && (w.Code == TaskWait.Outbound ? x.From : x.To) == c) is { } to) next[j] = to;
            var rings = new Dictionary<string, IReadOnlyList<LaneJob>>(StringComparer.Ordinal);
            foreach (var j in left)
            {
                var ring = new List<LaneJob> { j };
                while (next.TryGetValue(ring[^1], out var to) && !ring.Contains(to)) ring.Add(to);
                if (next.GetValueOrDefault(ring[^1]) == j) rings[j.Id] = ring;
            }
            return rings;
        }
        if (Rings().Count == 0) return Rings();
        foreach (int c in outg.Keys.Where(c => !left.Any(j => j.From == c)).ToList()) { now.Remove(c); outg.Remove(c); }
        while (left.RemoveAll(j =>
               {
                   if (Wait(j) is not null) return false;
                   if (j.From is int f) { now.Remove(f); outg.Remove(f); }
                   if (map.Cells[j.To].Type == CellType.Cell) { inc.Remove(j.To); now.Add(j.To); }
                   return true;
               }) > 0) { }
        return Rings();
    }

    /// <summary>
    /// 第 1 层主轨道中间停着一台坏车，把层隔成两半；很多单的起终点都在坏车那一边，1 号车过不去。
    /// 第 2 层有空车、有一张后下的单；第 1 层 1 号车这一边也有一张后下的单
    /// </summary>
    private static void Starve(Action<bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var map = World.Map(2);
        map = map with { Cells = map.Cells.Select(c => c.X == 10 && c.Y != 5 ? c with { Type = CellType.Wall } : c).ToArray() };
        int At(int layer, int x, int y) => World.Cell(layer, y * World.W + x);
        var model = new FourWayModelAdapter("m");
        var cfg = StrategyConfig.Default();
        cfg = cfg with { Dispatch = cfg.Dispatch with { K = 5, KMax = 20 }, Layer = cfg.Layer with { AllowChangeLayer = true } };
        StrategyVehicle Car(int id, int cell, VehicleState state) => World.Car(id, map.LayerOf(cell)) with { State = state, Pose = new Pose(map.LayerOf(cell), cell, TravelAxis.Main) };
        StrategyVehicle[] cars = [Car(1, At(1, 2, 5), VehicleState.Idle), Car(2, At(2, 2, 5), VehicleState.Idle), Car(3, At(1, 10, 5), VehicleState.Fault)];
        StrategyJob Job(string id, int layer, int x, int y, int second) => new(id, 1, new PoseGoal(layer, At(layer, x, y)), new PoseGoal(layer, At(layer, x, y + 1)), 0, t0.AddSeconds(second), 1, JobStatus.New);

        string Run(int behind)
        {
            var jobs = Enumerable.Range(0, behind).Select(i => Job($"堵{i}", 1, 12 + i % 7, i / 7 % 8, i)).Append(Job("本层", 1, 5, 2, 10000)).Append(Job("二层", 2, 5, 2, 10001)).ToList();
            var snap = World.Snap(t0, cars, jobs) with { ShortLayers = new HashSet<int>(), Occupancy = cars.Select(c => new OccupancyWindow(c.RmsId, c.Pose.Layer, c.Pose.CellIdx, 0, Tick.Forever)).ToList() };
            var planner = new SnapshotTrialPlanner(map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, snap, cfg.Charging.EffectivePower, cfg, new StaticReachTable(map, cfg.Charging.EffectivePower, true));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var got = new StrictOrderDispatchPolicy(cfg).Assign(snap, planner, snap.Budget);
            string text = string.Join("，", got.Assignments.Select(a => $"{a.JobId}→车{a.RmsId}").Order(StringComparer.Ordinal));
            Console.WriteLine($"  坏车那边 {behind} 单：试算 {got.TrialsUsed} 次、展开 {got.PlanningExpansionsUsed} 步、{watch.ElapsedMilliseconds} 毫秒，没看到的 {got.NotReached} 单，派出 [{text}]");
            return text;
        }
        string few = Run(150), many = Run(200), lots = Run(600), flood = Run(3000);
        check(few == "二层→车2，本层→车1", "坏车那边的单不多：这边的单、别的层的单照常派");
        check(many == few && lots == few && flood == few, "坏车那边的单很多（200 张以上）：这边的单、别的层的单也照常派");
    }

    /// <summary>站台检测在后台跑完再告警，和桥接自己的告警同时写同一张“什么时候报过”的表</summary>
    private static void WarnRace(Action<bool, string> check)
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
        int bad = 0;
        string why = "";
        for (int round = 0; round < 20 && bad == 0; round++)
        {
            var bridge = (BusinessBridge)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(BusinessBridge));
            void Set(string name, object value) => typeof(BusinessBridge).GetField(name, Any)!.SetValue(bridge, value);
            Set("_warned", new Dictionary<string, DateTime>(StringComparer.Ordinal));
            Set("_events", new List<string>());
            Set("_utcNow", () => DateTime.UtcNow);
            Set("_warn", (Action<string>)(_ => { }));
            Set("_opt", new Kean.Domain.Kernel.BridgeOptions());
            var warn = typeof(BusinessBridge).GetMethod("Warn", Any)!.CreateDelegate<Action<string, string>>(bridge);
            Parallel.For(0, 2, t => { try { for (int i = 0; i < 20000; i++) warn($"{t}:{i}", "x"); } catch (Exception ex) { why = ex.GetType().Name + "：" + ex.Message; Interlocked.Increment(ref bad); } });
            if (bad == 0 && ((Dictionary<string, DateTime>)typeof(BusinessBridge).GetField("_warned", Any)!.GetValue(bridge)!).Count is var n && n != 40000) { bad++; why = $"应有 40000 条，实际 {n} 条"; }
        }
        check(bad == 0, "两边同时告警不出错" + (bad == 0 ? "" : "（" + why + "）"));
    }
}

static partial class KernelTests
{
    public static IEnumerable<Func<Task>> Round6Cases(Action<bool, string> check) => [() => ClaimLostAsync(check), () => RefusedAgainAsync(check), () => NoWayHintAsync(check), () => QueueHintAsync(check), () => NoPowerHintAsync(check), () => LayerFullHintAsync(check)];

    private static JobRecord Order(string id, int i) => new() { JobId = id, Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60 + i)), Dropoff = new PoseGoal(1, World.Cell(1, 80 + i)), OrderTimeUtc = DateTime.UtcNow.AddSeconds(i) };

    /// <summary>作业库一直写不进（断网、锁表）：认领每次都失败。同一个原因每台车只记一次日志，满 1 分钟每台车报警一次，库好了照常派</summary>
    private static async Task ClaimLostAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([], new ChargingConfig(Enabled: true), known: [1, 2]);
        s.Store.LoseClaims = true;
        await s.Store.AddAsync(Order("A", 0));
        await s.Store.AddAsync(Order("B", 1));
        await s.RunAsync(null, 4000);
        int lost = s.Coordinator.AlarmsSnapshot().Count(x => x.Contains("认领失败"));
        check(lost is 1 or 2 && s.Checks.Count == 0, $"认领一直写不进库：每台车只记一次日志，不满 1 分钟不报警（4 秒、{s.Coordinator.ReportsSnapshot().Count} 轮，记了 {lost} 条）");
        for (int i = 0; i < 7; i++) { s.Ahead += TimeSpan.FromSeconds(10); await s.RunAsync(null, 700); }   // 时钟往前拨，一共 70 秒
        check(s.Checks.Count is 1 or 2 && s.Checks.Select(x => x.Rms).Distinct().Count() == s.Checks.Count && s.Checks.All(x => x.Text.Contains("认领任务") && x.Text.Contains("没写进库")), $"满 1 分钟还写不进：每台车报警一次，写明原因（{string.Join(" / ", s.Checks.Select(x => x.Text))}）");
        s.Store.LoseClaims = false;
        await s.RunAsync(() => s.Store.All().All(j => j.Status == JobStatus.Dispatched));
        check(true, "库好了：两张单照常派出去");
    }

    /// <summary>派出去被内核拒绝：不管写库当场有没有结果，那台车都歇一轮，马上重算</summary>
    private static async Task RefusedAgainAsync(Action<bool, string> check)
    {
        foreach (int delay in new[] { 0, 5 })
        {
            int refused = 0;
            await using var s = await Rig.CreateAsync([], new ChargingConfig(Enabled: true), known: [1, 2], refuse: r => r.JobId.StartsWith('A') && refused++ < 2 ? new SubmitOutcome(SubmitStatus.Rejected, "测试：拒绝") : null);
            s.Store.DelayMs = delay;
            await s.Store.AddAsync(Order("A", 0));
            string end = "派出去了";
            try { await s.RunAsync(() => s.Store.Get("A")?.Status == JobStatus.Dispatched, 8000); } catch (InvalidOperationException) { end = "没派出去"; }
            check(end == "派出去了" && refused == 3, $"写库 {delay} 毫秒、被内核拒绝两次：第三次派出去（{end}，提交了 {refused} 次，{s.Coordinator.ReportsSnapshot().Count} 轮）");
        }
    }

    /// <summary>主轨道唯一的通口上停着坏车（不在这张单的通道里），别的车都开不过去：任务上要说清为什么派不出去</summary>
    private static async Task NoWayHintAsync(Action<bool, string> check)
    {
        // 2 号车停在 140 格（x = 0，y = 7）；x = 3 一列砌墙，只留 y = 7 的通口，坏的 3 号车登记在通口上
        int gate = World.Cell(1, 7 * World.W + 3);
        var map = World.Map(1) with { TickMs = 100, Facilities = [], Config = new KernelConfig(AutoRecoverOnReconnect: false) };
        map = map with { Cells = map.Cells.Select(c => c.X == 3 && c.CellIdx != gate ? c with { Type = CellType.Wall } : c).ToArray() };
        var io = new FakeVehicles();
        var model = new FourWayModelAdapter("m");
        await using var rt = new SiteRuntime(map, [model], io, io, new SystemClock(), new InMemoryKernelStore());
        foreach (var (id, cell) in new[] { (2, World.Cell(1, 140)), (3, gate) }) { await rt.RegisterVehicleAsync(id, "m", new Pose(1, cell, TravelAxis.Main)); io.Report(id, 1, cell); }
        await rt.ManualAsync(new ManualCommand.EnterMaintenance(3, "坏了", "测试"));
        var cfg = StrategyConfig.Default(map.ConfigVersion);
        var store = new InMemoryJobStore("s");
        var telemetry = new TelemetryStore();
        telemetry.Report(2, 80, DateTime.UtcNow, 1);
        var builder = new StrategySnapshotBuilder("s", rt, map, () => cfg, store, telemetry, [], [], () => DateTime.UtcNow);
        var co = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, store, new KernelMoveGateway(rt), builder, new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => DateTime.UtcNow);
        co.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
        await store.AddAsync(Order("A", 5));
        for (int i = 0; i < 60; i++) { await rt.PumpAsync(); await co.TickAsync((await rt.QueryAsync()).NowTick); await co.CurrentRound; await Task.Delay(20); }
        string why = string.Join("、", co.ReportsSnapshot().SelectMany(r => r.Dispatch?.Skipped ?? []).Select(k => $"{k.Reason} {k.Detail}").Distinct());
        check(store.Get("A")!.Status == JobStatus.New && why != "", $"坏车堵在通口上：这张单派不出去（派车轮记的原因：{why}）");
        var told = co.WaitsSnapshot().GetValueOrDefault("A");
        check(told is { Code: TaskWait.CarMaintenance, RmsId: 3 }, $"坏车堵在通口上：任务上写明是哪台车挡着、为什么（{told?.Code} 车{told?.RmsId}）");
        check(co.AlarmsSnapshot().Count(x => x.Contains("车 3（维护）挡住任务 A")) == 1, "坏车挡住任务的报警跟着有，只报一次");
        // 坏车挪走，通口被隔离：没有车挡，就是没有路
        int away = World.Cell(1, 190);
        await rt.ManualAsync(new ManualCommand.RegisterPosition(3, away));
        io.Report(3, 1, away);
        await rt.PumpAsync();
        await rt.ManualAsync(new ManualCommand.EnterMaintenance(3, "坏了", "测试"));
        await rt.ManualAsync(new ManualCommand.QuarantineCell(gate, "测试"));
        async Task TicksAsync(int n) { for (int i = 0; i < n; i++) { await rt.PumpAsync(); await co.TickAsync((await rt.QueryAsync()).NowTick); await co.CurrentRound; await Task.Delay(20); } }
        co.MarkDirty();
        await TicksAsync(60);
        told = co.WaitsSnapshot().GetValueOrDefault("A");
        check(told is { Code: TaskWait.NoWay }, $"坏车挪走、通口被隔离：提示路不通，没有车挡着（{told?.Code}）");
        await rt.ManualAsync(new ManualCommand.ReleaseQuarantine(gate));
        co.MarkDirty();
        await TicksAsync(60);
        check(store.Get("A")!.Status != JobStatus.New && !co.WaitsSnapshot().ContainsKey("A"), $"路通了：派出去，提示没了（{store.Get("A")!.Status}，{co.WaitsSnapshot().GetValueOrDefault("A")?.Code}）");
        await rt.ManualAsync(new ManualCommand.QuarantineCell(Order("B", 6).Pickup.CellIdx, "测试"));
        await store.AddAsync(Order("B", 6));
        await TicksAsync(20);
        check(co.WaitsSnapshot().GetValueOrDefault("B") is { Code: TaskWait.NoWay }, $"起点被隔离：提示路不通，不说等空车（{co.WaitsSnapshot().GetValueOrDefault("B")?.Code}）");
    }

    /// <summary>单比车多：排队的都提示等空车，派车轮没看到的也有；车一忙一闲提示不变，派出去才没</summary>
    private static async Task QueueHintAsync(Action<bool, string> check)
    {
        int unseen = 0;
        await using var s = await Rig.CreateAsync([], new ChargingConfig(Enabled: true), known: [1, 2], computed: r => unseen = Math.Max(unseen, r.NotReached));
        s.Coordinator.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
        string[] ids = [.. Enumerable.Range(0, 16).Select(i => "J" + i.ToString("00"))];
        for (int i = 0; i < ids.Length; i++) await s.Store.AddAsync(Order(ids[i], i));
        List<string> Left() => [.. ids.Where(id => s.Store.Get(id)!.Status == JobStatus.New)];
        bool All() => Left() is var left && left.Count <= 14 && left.All(id => s.Coordinator.WaitsSnapshot().GetValueOrDefault(id)?.Code == TaskWait.NoCar);
        await s.RunAsync(All);
        check(unseen > 0 && ids.Except(Left()).All(id => s.Coordinator.WaitsSnapshot().GetValueOrDefault(id)?.Code != TaskWait.NoCar), $"2 台车、16 张单：没派出去的 {Left().Count} 张都提示等空车，派车轮没看到的（最多 {unseen} 张）也有；派出去的没有");
        int changed = 0;
        for (int i = 0; i < 40; i++)
        {
            if (i % 10 == 5) foreach (var j in s.Store.All().Where(j => j.Status == JobStatus.Dispatched).Take(1)) await s.Coordinator.CancelJobAsync(j.JobId, 0, false, "测试：车空出来");
            await s.RunAsync(null, 60);
            changed += Left().Count(id => s.Coordinator.WaitsSnapshot().GetValueOrDefault(id)?.Code != TaskWait.NoCar);
        }
        check(changed == 0 && Left().Count < 14, $"车一忙一闲（又派了 {14 - Left().Count} 张）：还在排队的一直是等空车，没有变过（变了 {changed} 次）");
    }

    /// <summary>本层的车都低于低电量线、读不到电量：提示电量不够；有一台电量好了就照常派</summary>
    private static async Task NoPowerHintAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([], new ChargingConfig(Enabled: true), known: [1]);   // 2 号车没报过电量
        s.Telemetry.Report(1, 10, DateTime.UtcNow, 2);
        s.Coordinator.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
        await s.Store.AddAsync(Order("A", 0));
        await s.RunAsync(() => s.Coordinator.WaitsSnapshot().ContainsKey("A"));
        await s.RunAsync(null, 400);
        check(s.Coordinator.WaitsSnapshot().GetValueOrDefault("A") is { Code: TaskWait.NoPower } && s.Checks.Count == 0, $"本层一台电量低、一台读不到电量：提示电量不够，不报警（{s.Coordinator.WaitsSnapshot().GetValueOrDefault("A")?.Code}）");
        s.Telemetry.Report(2, 80, DateTime.UtcNow, 1);
        s.Coordinator.MarkDirty();
        await s.RunAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched);
        await s.RunAsync(null, 200);
        check(!s.Coordinator.WaitsSnapshot().ContainsKey("A"), "有车电量够了：照常派，提示没了");
    }

    /// <summary>第 2 层上限 1 台，那一台不能干活；第 1 层有空车也进不去：提示层满</summary>
    private static async Task LayerFullHintAsync(Action<bool, string> check)
    {
        var layer = new LayerConfig(AllowChangeLayer: true, DebounceSeconds: 0, MaxVehicles: new Dictionary<int, int> { [2] = 1 });
        await using var s = await Rig.CreateAsync([], new ChargingConfig(Enabled: true), known: [1, 2], layer: layer);
        s.Coordinator.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
        await s.EnableAsync(3, World.Cell(2, 190));   // 3 号车在第 2 层，没报过电量
        await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(2, World.Cell(2, 60)), Dropoff = new PoseGoal(2, World.Cell(2, 80)), OrderTimeUtc = DateTime.UtcNow });
        await s.RunAsync(() => s.Coordinator.WaitsSnapshot().GetValueOrDefault("A")?.Code == TaskWait.NoPower);
        check(true, "第 2 层那一台读不到电量：先说电量不够，不说层满");
        s.Telemetry.Report(3, 80, DateTime.UtcNow, 1);
        for (int i = 0; i < 8; i++) await s.Store.AddAsync(new JobRecord { JobId = "B" + i, Kind = IntentKind.Transport, Pickup = new PoseGoal(2, World.Cell(2, 100 + i)), Dropoff = new PoseGoal(2, World.Cell(2, 120 + i)), OrderTimeUtc = DateTime.UtcNow.AddSeconds(i + 1) });
        s.Coordinator.MarkDirty();
        await s.RunAsync(() => s.Store.All().Count(j => j.Status == JobStatus.New) == 8 && s.Store.All().Where(j => j.Status == JobStatus.New).All(j => s.Coordinator.WaitsSnapshot().GetValueOrDefault(j.JobId)?.Code == TaskWait.LayerFull));
        check(s.Store.Get("A")!.ClaimedBy == 3, "第 2 层那一台在忙、车数到上限，第 1 层的空车进不去：剩下的都提示层满");
    }
}
