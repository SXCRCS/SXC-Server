using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>同一条通道里已有车在忙，另一张单怎么派：先做别的通道的单，没别的单可做就照样派；通道里停着空车的，先做这条通道的单</summary>
static class DispatchTests
{
    public static void Run(Action<bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
        // 各单的起点各在一格；lane = 起点在哪条通道，null = 站台
        StrategyJob Job(string id, int? lane, int seconds, int priority = 0, int layer = 1, JobFlow flow = JobFlow.Other) =>
            World.Job(id, layer, t0.AddSeconds(seconds)) with { PickupLane = lane, Priority = priority, Pickup = new PoseGoal(layer, World.Cell(layer, 20 + seconds)), Dropoff = new PoseGoal(layer, World.Cell(layer, 60 + seconds)), Flow = flow };
        LaneView Lane(int id, bool busy) => new(id, 5, 0, 0, [], busy);
        string Assign(StrategyVehicle[] cars, LaneView[] lanes, StrategyJob[] jobs, int delay = 0, (int, int)? ratio = null)
        {
            var cfg = StrategyConfig.Default();
            cfg = cfg with { Layer = cfg.Layer with { AllowChangeLayer = true, CrossLayerOrderDelaySec = delay }, Dispatch = cfg.Dispatch with { InOutRatio = ratio } };
            var snap = World.Snap(t0, cars, jobs) with { Lanes = lanes, InOut = new Dictionary<int, InOutTurn> { [1] = new(0, true) } };   // 上一单是入库，该轮到出库
            return string.Join(",", new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget).Assignments.Select(a => $"{a.JobId}:{a.RmsId}").Order());
        }
        StrategyVehicle[] one = [World.Car(1, 1)], two = [World.Car(1, 1), World.Car(2, 1)];
        LaneView[] free = [Lane(7, false), Lane(8, false)], busy = [Lane(7, true), Lane(8, false)];

        foreach (int delay in new[] { 0, 120 })
        {
            string at = $"（跨层延后 {delay} 秒）";
            check(Assign(two, free, [Job("A", 7, 1), Job("B", 7, 2), Job("C", 8, 3)], delay) is "A:1,C:2" or "A:2,C:1", $"同一条通道两张单：先派一张，另一台车去做别的通道的单{at}");
            check(Assign(two, free, [Job("A", 7, 1), Job("B", 7, 2)], delay) is "A:1,B:2" or "A:2,B:1", $"没别的单可做：同一条通道照样派两台，不让车闲着{at}");
            check(Assign(one, busy, [Job("A", 7, 1), Job("C", 8, 3)], delay) == "C:1", $"通道里已有车在忙：先做别的通道的单{at}");
            check(Assign(one, free, [Job("A", 7, 1), Job("C", 8, 3)], delay) == "A:1", $"通道空出来了：照下单先后派{at}");
            check(Assign(one, busy, [Job("A", 7, 1), Job("C", null, 3)], delay) == "C:1", $"通道里已有车在忙：入库单不受影响，照派{at}");
            check(Assign(one, busy, [Job("A", 7, 1, priority: 1), Job("C", 8, 3)], delay) == "A:1", $"优先级高的单照样先派{at}");
            check(Assign(one, busy, [Job("A", 7, 1), Job("C", 8, 3, layer: 2)], delay) == "A:1", $"别的单在别的层：本层的车照样做这条通道的单，不为躲它去换层{at}");
        }
        check(Assign(one, busy, [Job("A", 7, 1, flow: JobFlow.Out), Job("C", null, 3, flow: JobFlow.In)], ratio: (1, 1)) == "C:1", "轮到出库，但出库单的通道里有车在忙：先做入库");
        check(Assign(one, free, [Job("A", 7, 1, flow: JobFlow.Out), Job("C", null, 0, flow: JobFlow.In)], ratio: (1, 1)) == "A:1", "通道不忙时出入库照常轮流");
    }
}
