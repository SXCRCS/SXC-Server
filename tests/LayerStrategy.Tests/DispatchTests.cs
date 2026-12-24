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
        LaneView Lane(int id, bool busy) => new(id, busy);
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
        // 不频繁换层：那一层有车在干活，或者车一走本层就没车了，单都先等满 180 秒再跨层派。第 1 层有两台空车
        StrategyVehicle own = World.Car(2, 2) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X" };
        AssignmentResult Far(double waited, params StrategyVehicle[] cars)
        {
            var cfg = StrategyConfig.Default();
            cfg = cfg with { Layer = cfg.Layer with { AllowChangeLayer = true, CrossLayerWaitSec = 180 } };
            var snap = World.Snap(t0, [World.Car(1, 1), World.Car(4, 1), .. cars], [World.Job("F", 2, t0.AddSeconds(-waited))]);
            return new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget);
        }
        string Spread(double waited, StrategyVehicle[] cars, params int[] layers)
        {
            var cfg = StrategyConfig.Default();
            cfg = cfg with { Layer = cfg.Layer with { AllowChangeLayer = true, CrossLayerWaitSec = 180 } };
            var snap = World.Snap(t0, cars, layers.Select((l, i) => World.Job("J" + i, l, t0.AddSeconds(i - waited))).ToList());
            return string.Join(",", new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget).Assignments.OrderBy(a => a.JobId).Select(a => $"{a.JobId}:{cars.First(c => c.RmsId == a.RmsId).Pose.Layer}"));
        }
        check(Far(170, own) is { Assignments.Count: 0 } r && r.Skipped.Single().Reason == SkipReason.LayerChangeHeld, "别的层的车先不来：第 2 层有车在干活，单等它");
        check(Far(180, own).Assignments.Count == 1, "等满 180 秒还没派出去：从别的层叫车");
        check(Far(0).Assignments.Count == 1, "第 2 层一台车都没有：马上从别的层叫车");
        check(Far(0, own with { State = VehicleState.Fault }).Assignments.Count == 1 && Far(0, own with { ActivePurpose = DispatchPurpose.Charging }).Assignments.Count == 1, "第 2 层的车故障、在充电：不等它");
        check(Far(0, own with { Pose = World.Car(2, 3).Pose, HeadingLayers = [2] }).Assignments.Count == 0, "有车正在换层过去：等它，不再叫第二台");
        check(Far(0, own with { HeadingLayers = [3] }).Assignments.Count == 1, "第 2 层的车正要换走：不等它");
        check(Far(0, World.Car(3, 2)).Assignments.Single().RmsId == 3, "第 2 层有空车：就派它");
        check(Spread(0, [World.Car(1, 1)], 2) == "" && Spread(200, [World.Car(1, 1)], 2) == "J0:1", "本层只剩一台车：不马上走，单等满 180 秒才跨层去做");
        check(Spread(0, two, 2, 3) == "J0:1", "本层两台车，两个没车的层都有单：先走一台，不会一起走把本层走空");
        check(Spread(0, [World.Car(1, 1), World.Car(2, 1), World.Car(3, 1)], 2, 2) == "J0:1", "没车的层有两张单：先过去一台，后一张等它，不会一下叫两台");
        check(Spread(0, [World.Car(1, 1), World.Car(2, 1), World.Car(3, 5)], 2, 5) is "J0:1,J1:5", "跨层的不影响本层的单照派");
        check(Assign(one, busy, [Job("A", 7, 1, flow: JobFlow.Out), Job("C", null, 3, flow: JobFlow.In)], ratio: (1, 1)) == "C:1", "轮到出库，但出库单的通道里有车在忙：先做入库");
        check(Assign(one, free, [Job("A", 7, 1, flow: JobFlow.Out), Job("C", null, 0, flow: JobFlow.In)], ratio: (1, 1)) == "A:1", "通道不忙时出入库照常轮流");
    }
}
