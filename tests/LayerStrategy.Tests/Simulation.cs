using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;

/// <summary>
/// 离线仿真：11 层、13 台车、4 台提升机，用真实的派车策略和自动调车策略跑 4 小时，比较不同设置。
/// 简化：行驶时间固定（见 FakePlanner），不算路口等待和充电；一次换层从出发到出梯独占一台提升机。
/// </summary>
static class Simulation
{
    public sealed record Result(int Done, int LiftTrips, int AutoMoves, double AvgWaitMin, double MaxWaitMin);

    private sealed class Car { public int Id, Layer, To; public DateTime Free; public string? Job; public bool Auto; }

    public static Result Play(int seed, double jobsPerHour, int delay, bool auto, Dictionary<int, int>? caps = null, Action<int, int>? onCount = null)
    {
        const int Layers = 11, Cars = 13;
        var map = World.Map(Layers);
        var layer = new LayerConfig(AllowChangeLayer: true, LayerRebalanceEnabled: auto, AllowChangeLayerSoc: 45, MaxVehiclesPerLayer: 7, ReservedLayers: [1, 2, 3],
            MaxVehicles: caps, CrossLayerOrderDelaySec: delay,
            FreeParkingCells: Enumerable.Range(1, Layers).ToDictionary(l => l, l => (IReadOnlyList<int>)[World.Cell(l, 5), World.Cell(l, 6)]));
        var cfg = StrategyConfig.Default() with { Layer = layer };
        var dispatch = new StrictOrderDispatchPolicy(cfg);
        var rebalance = new DefaultLayerRebalancePolicy(cfg, map);
        var memory = new LayerRebalanceMemory();
        var planner = new FakePlanner();
        var rnd = new Random(seed);
        var t0 = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var end = t0.AddHours(4);
        var cars = Enumerable.Range(1, Cars).Select(i => new Car { Id = i, Layer = (i - 1) % Layers + 1, To = (i - 1) % Layers + 1, Free = t0 }).ToList();
        var lifts = Enumerable.Repeat(t0, 4).ToArray();
        var open = new Dictionary<string, StrategyJob>();
        var waits = new List<double>();
        int done = 0, trips = 0, moves = 0, n = 0;
        var nextJob = t0;
        double Gap() => -Math.Log(1 - rnd.NextDouble()) * 3600 / jobsPerHour;

        // 出发：跨层要先等到提升机；返回比不等提升机多花的时间
        double LiftWait(Car c, int to, DateTime now)
        {
            if (c.Layer == to) return 0;
            int i = Array.IndexOf(lifts, lifts.Min());
            var start = lifts[i] > now ? lifts[i] : now;
            lifts[i] = start.AddSeconds(FakePlanner.Empty(c.Layer, to) - 20);
            trips++;
            return (start - now).TotalSeconds;
        }

        for (var now = t0; now < end; now = now.AddSeconds(5))
        {
            for (; nextJob <= now; nextJob = nextJob.AddSeconds(Gap()))
            {
                string id = $"J{n++:D5}";
                open[id] = World.Job(id, rnd.Next(1, Layers + 1), nextJob);
            }
            foreach (var c in cars.Where(c => c.Free <= now && (c.Job is not null || c.Auto)))
            {
                if (c.Job is not null) { open.Remove(c.Job); done++; }
                c.Layer = c.To; c.Job = null; c.Auto = false;
            }
            StrategySnapshot Snap() => World.Snap(now, cars.Select(c =>
            {
                var v = World.Car(c.Id, c.Layer) with { Energy = new EnergySample(90, now, 1) };
                return c.Job is null && !c.Auto ? v : v with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = c.Job ?? "auto", HeadingLayers = c.To == c.Layer ? null : [c.To] };
            }).ToList(), open.Values.ToList());

            if (cars.Any(c => c.Job is null && !c.Auto) && open.Values.Any(j => j.Status == JobStatus.New))
            {
                var snap = Snap();
                foreach (var a in dispatch.Assign(snap, planner, snap.Budget).Assignments)
                {
                    var c = cars[a.RmsId - 1]; var j = open[a.JobId];
                    double wait = LiftWait(c, j.Pickup.Layer, now);
                    c.Free = now.AddSeconds(wait + FakePlanner.Empty(c.Layer, j.Pickup.Layer) + 60);
                    c.To = j.Pickup.Layer; c.Job = a.JobId;
                    open[a.JobId] = j with { Status = JobStatus.Dispatched };
                    waits.Add((now.AddSeconds(wait + FakePlanner.Empty(c.Layer, c.To)) - j.OrderTimeUtc).TotalMinutes);
                }
            }
            if (auto && (int)(now - t0).TotalSeconds % 20 == 0)
                foreach (var a in rebalance.Advise(Snap(), memory, cars.Count(c => c.Auto)).Advices)
                {
                    var c = cars[a.RmsId - 1];
                    c.Free = now.AddSeconds(LiftWait(c, a.ToLayer, now) + FakePlanner.Empty(c.Layer, a.ToLayer));
                    c.To = a.ToLayer; c.Auto = true; moves++;
                }
            if (onCount is not null) foreach (int l in Enumerable.Range(1, Layers)) onCount(l, cars.Count(c => c.Layer == l || c.To == l));
        }
        // 还没取货的任务也计入等待，免得把难做的单拖着不做反而显得快
        waits.AddRange(open.Values.Where(j => j.Status == JobStatus.New).Select(j => (end - j.OrderTimeUtc).TotalMinutes));
        return new Result(done, trips, moves, waits.Average(), waits.Max());
    }

    public static void Run(Action<bool, string> check, bool print)
    {
        int[] seeds = [1, 2, 3];
        Result Avg(double rate, int delay, bool auto, Dictionary<int, int>? caps = null)
        {
            var rs = seeds.Select(s => Play(s, rate, delay, auto, caps)).ToList();
            return new Result((int)rs.Average(r => r.Done), (int)rs.Average(r => r.LiftTrips), (int)rs.Average(r => r.AutoMoves), rs.Average(r => r.AvgWaitMin), rs.Max(r => r.MaxWaitMin));
        }
        if (print)
        {
            var cases = from rate in new[] { 60.0, 150, 220, 300 }
                        from x in new (int Delay, bool Auto)[] { (0, false), (0, true), (60, true), (120, true), (300, false), (300, true) }
                        select (rate, x.Delay, x.Auto);
            foreach (var line in cases.AsParallel().AsOrdered().WithDegreeOfParallelism(Math.Max(1, Environment.ProcessorCount / 2)).Select(x =>
            {
                var r = Avg(x.rate, x.Delay, x.Auto);
                return $"  每小时 {x.rate,3} 单 延后 {x.Delay,3} 秒 自动调车{(x.Auto ? "开" : "关")}：完成 {r.Done,5}，乘梯 {r.LiftTrips,4} 次（自动调车 {r.AutoMoves,3}），平均等待 {r.AvgWaitMin,5:F1} 分，最长 {r.MaxWaitMin,5:F1} 分";
            }).ToList()) Console.WriteLine(line);
        }

        var caps = Enumerable.Range(1, 11).ToDictionary(l => l, _ => 2);
        int worst = 0;
        Play(1, 220, 120, true, caps, (_, c) => worst = Math.Max(worst, c));
        check(worst <= 2, "仿真 4 小时：每层上限 2，任何时刻都没有超过");
        Result before = Avg(300, 0, false), after = Avg(300, 120, true);
        check(after.Done >= before.Done && after.LiftTrips < before.LiftTrips, $"仿真 任务压满时：完成 {before.Done} → {after.Done}，乘梯 {before.LiftTrips} → {after.LiftTrips} 次");
    }
}
