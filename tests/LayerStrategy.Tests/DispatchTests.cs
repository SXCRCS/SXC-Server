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
        string Assign(StrategyVehicle[] cars, LaneView[] lanes, StrategyJob[] jobs, (int, int, int)? ratio = null)
        {
            var cfg = StrategyConfig.Default();
            cfg = cfg with { Layer = cfg.Layer with { AllowChangeLayer = true }, Dispatch = cfg.Dispatch with { InOutRatio = ratio } };
            var snap = World.Snap(t0, cars, jobs) with { Lanes = lanes, InOut = new Dictionary<int, InOutTurn> { [1] = default(InOutTurn).After(JobFlow.In, (1, 1, 1)) } };   // 上一单是入库，该轮到出库
            return string.Join(",", new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget).Assignments.Select(a => $"{a.JobId}:{a.RmsId}").Order());
        }
        StrategyVehicle[] one = [World.Car(1, 1)], two = [World.Car(1, 1), World.Car(2, 1)];
        LaneView[] free = [Lane(7, false), Lane(8, false)], busy = [Lane(7, true), Lane(8, false)];

        check(Assign(two, free, [Job("A", 7, 1), Job("B", 7, 2), Job("C", 8, 3)]) is "A:1,C:2" or "A:2,C:1", "同一条通道两张单：先派一张，另一台车去做别的通道的单");
        check(Assign(two, free, [Job("A", 7, 1), Job("B", 7, 2)]) is "A:1,B:2" or "A:2,B:1", "没别的单可做：同一条通道照样派两台，不让车闲着");
        check(Assign(one, busy, [Job("A", 7, 1), Job("C", 8, 3)]) == "C:1", "通道里已有车在忙：先做别的通道的单");
        check(Assign(one, free, [Job("A", 7, 1), Job("C", 8, 3)]) == "A:1", "通道空出来了：照下单先后派");
        check(Assign(one, busy, [Job("A", 7, 1), Job("C", null, 3)]) == "C:1", "通道里已有车在忙：入库单不受影响，照派");
        check(Assign(one, busy, [Job("A", 7, 1, priority: 1), Job("C", 8, 3)]) == "A:1", "优先级高的单照样先派");
        check(Assign(one, busy, [Job("A", 7, 1), Job("C", 8, 3, layer: 2)]) == "A:1", "别的单在别的层：本层的车照样做这条通道的单，不为躲它去换层");
        // 从别的层叫车：看单子和车数，缺车要先连续满防抖时间（见 LayerShortage）。第 1 层有两台空车
        StrategyVehicle own = World.Car(2, 2) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X" };
        StrategyVehicle Hold(int id) => World.Car(id, 2) with { ActiveClaimJobId = "H" + id, ActivePurpose = DispatchPurpose.JobLoaded, Blocks = VehicleBlock.Holding };
        StrategyVehicle[] idle = [World.Car(1, 1), World.Car(4, 1)];
        // layers = 各张单在哪一层，第一张最早；返回"单:派去的车原来在哪一层"
        string Call(StrategyVehicle[] cars, int[] lacking, int[] layers, int first = 0, double waited = 0, int[]? barred = null, int[]? noCar = null)
        {
            var cfg = StrategyConfig.Default();
            cfg = cfg with { Layer = cfg.Layer with { AllowChangeLayer = true } };
            var snap = World.Snap(t0, cars, layers.Select((l, i) => World.Job("J" + i, l, t0.AddSeconds(i - waited)) with { Priority = i == 0 ? first : 0, Barred = i == 0 ? barred?.ToHashSet() : null }).ToList()) with { ShortLayers = lacking.ToHashSet(), NoCarLayers = noCar?.ToHashSet() };
            var got = new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget);
            check(got.IsComplete, "算得完，不会来回循环");
            return string.Join(",", got.Assignments.OrderBy(x => x.JobId, StringComparer.Ordinal).Select(x => $"{x.JobId}:{cars.First(c => c.RmsId == x.RmsId).Pose.Layer}"));
        }
        check(Call(idle, [], [2]) == "" && Call(idle, [2], [2]) == "J0:1", "第 2 层一台车都没有：连续缺满防抖时间才从别的层叫车");
        check(Call([.. idle, own], [2], [2, 2]) == "" && Call([.. idle, own], [2], [2, 2], waited: 3000) == "", "第 2 层有车在干活、单子不多：不叫车，单等多久都一样");
        check(Call([.. idle, own], [2], [2, 2, 2]) == "" && Call([.. idle, own], [2], [2, 2, 2, 2]) == "J0:1", "第 2 层单子多、车不够：从有空闲车的层叫一台，叫来就够了，不叫第二台");
        check(Call([.. idle, own], [], [2, 2, 2, 2]) == "", "第 2 层单子刚变多，还没满防抖时间：先不叫");
        check(Call([World.Car(1, 1), World.Car(4, 1) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "Y" }, own], [2], [2, 2, 2, 1, 1, 1]) == "J3:1", "别的层自己的单也不少：不从那里叫，它先做本层的");
        check(Call([.. idle, own with { State = VehicleState.Fault }], [2], [2]) == "J0:1" && Call([.. idle, own with { ActivePurpose = DispatchPurpose.Charging }], [2], [2]) == "J0:1", "第 2 层的车故障、在充电：不算本层有车");
        check(Call([.. idle, own with { Pose = World.Car(2, 3).Pose, HeadingLayers = [2] }], [2], [2]) == "", "有车正在换层过去：等它，不再叫第二台");
        check(Call([.. idle, own with { HeadingLayers = [3] }], [2], [2]) == "J0:1", "第 2 层的车正要换走：不算本层有车");
        check(Call([.. idle, World.Car(3, 2)], [], [2]) == "J0:2", "第 2 层有空车：就派它");
        {
            var cfg = StrategyConfig.Default();   // 防抖 60 秒
            var shortage = new LayerShortage();
            StrategySnapshot Mark(int second, int jobs, params StrategyVehicle[] cars) => shortage.Mark(World.Snap(t0.AddSeconds(second), cars, Enumerable.Range(0, jobs).Select(i => World.Job("J" + i, 2, t0)).ToList()), cfg);
            bool Lack(int second, int jobs, params StrategyVehicle[] cars) => Mark(second, jobs, cars).ShortLayers!.Contains(2);
            bool NoCar(int second, int jobs, params StrategyVehicle[] cars) => Mark(second, jobs, cars).NoCarLayers!.Contains(2);
            check(!Lack(0, 1) && !Lack(59, 1) && Lack(60, 1), "防抖：没车的层有单，连续满 60 秒才算缺车");
            check(!Lack(61, 1, own) && !Lack(62, 1) && !Lack(121, 1) && Lack(122, 1), "防抖：中途来了车就清掉，再缺重新计 60 秒");
            check(!Lack(200, 3, own) && !Lack(300, 3, own) && !Lack(301, 4, own) && Lack(361, 4, own), "一台车三张单不算缺，四张单连续满 60 秒才算缺");
            check(!NoCar(1000, 5, own) && !NoCar(2000, 5) && !NoCar(2599, 5) && NoCar(2600, 1), "没车等 10 分钟：从有单又没车那一刻算起，之前有车、只是单多的时间不算");
            check(!NoCar(2700, 0) && !NoCar(2701, 1) && !NoCar(3300, 1) && NoCar(3301, 1), "没车等 10 分钟：中途没单了，再来单重新计");
        }
        // 驮着货等终点的车也算本层有车；它正在等的那一单（优先级被提到最高），本层又没有别的车能做时，马上叫，不用防抖
        check(Call([.. idle, Hold(2), Hold(3)], [], [2]) == "" && Call([.. idle, Hold(2), Hold(3)], [2], [2]) == "", "本层两台车都驮着货在等、单子不多：不叫车");
        check(Call([.. idle, Hold(2), Hold(3)], [], [2], int.MaxValue) == "J0:1", "驮货车正在等的那一单，本层没有别的车能做：马上从别的层叫车");
        check(Call([.. idle, Hold(2), own with { RmsId = 3 }], [], [2], int.MaxValue) == "", "驮货车正在等的那一单，本层还有别的车在干活：先等那台车");
        check(Call([.. idle, own], [], [2], barred: [2]) == "J0:1", "本层的车被这张单排除了，做不了：马上从别的层叫车");
        {
            // 人工解绑过的单（原来是车 1，在第 1 层）：先给本层别的车，没有才给它。bad = 试算走不通的车；返回派给谁、没派的原因
            string Unbound(StrategyVehicle[] cars, int[]? bad = null, int[]? lacking = null)
            {
                var cfg = StrategyConfig.Default();
                cfg = cfg with { Layer = cfg.Layer with { AllowChangeLayer = true } };
                var snap = World.Snap(t0, cars, [World.Job("J", 1, t0) with { Unbound = 1 }]) with { ShortLayers = (lacking ?? []).ToHashSet(), NoCarLayers = lacking?.ToHashSet() };
                var got = new StrictOrderDispatchPolicy(cfg).Assign(snap, new BadCarPlanner(bad ?? []), snap.Budget);
                return got.Assignments.Count > 0 ? $"车{got.Assignments[0].RmsId}" : got.Skipped[0].Reason.ToString();
            }
            StrategyVehicle first = World.Car(1, 1), second = World.Car(2, 1), busy2 = second with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X" };
            check(Unbound([first, second]) == "车2" && Unbound([first]) == "车1", "解绑过的单：本层有别的空车就派它，只有原来的车就派原来的");
            check(Unbound([first, busy2]) == "Unbound", "解绑过的单：本层别的车在忙，等它");
            check(Unbound([first, second], bad: [2]) == "车1" && Unbound([first, busy2, World.Car(3, 1)], bad: [3]) == "Unbound", "解绑过的单：别的空车走不通就派原来的车；还有一台在忙的，等它");
            check(Unbound([first, second with { Blocks = VehicleBlock.Holding, ActiveClaimJobId = "H" }]) == "车1", "解绑过的单：别的车驮着货在等，不等它，派原来的车");
            check(new[] { second with { State = VehicleState.Fault }, second with { State = VehicleState.Offline }, second with { Blocks = VehicleBlock.ManualRequired }, busy2 with { ActivePurpose = DispatchPurpose.Charging }, busy2 with { HeadingLayers = [2] }, busy2 with { Pose = World.Car(2, 2).Pose, HeadingLayers = [1] } }
                .All(x => Unbound([first, x]) == "车1"), "解绑过的单：别的车故障、离线、待人工、在充电、要换走、还没换过来，都不等，派原来的车");
            check(Unbound([first, World.Car(5, 2), World.Car(6, 2)], lacking: [1]) == "车1" && Unbound([first, busy2, World.Car(5, 2), World.Car(6, 2)], lacking: [1]) == "Unbound", "解绑过的单：不因为避开原来的车就从别的层叫车");
        }
        check(Call(idle, [2, 3], [2, 3]) == "J0:1,J1:1", "两个没车的层都有单，第 1 层没单：两台都可以走");
        check(Call([World.Car(1, 1), World.Car(2, 1), World.Car(3, 1)], [2], [2, 2]) == "J0:1", "没车的层有两张单：先过去一台，后一张等它，不会一下叫两台");
        // 都有单时从忙的层匀车：第 1 层两台车，一台在忙、一台空着，手上还有单
        StrategyVehicle working = World.Car(4, 1) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "Y" };
        StrategyVehicle[] twoCars = [World.Car(1, 1), working];
        check(Call(twoCars, [2], [1, 1, 1, 1, 2, 2, 2, 2, 2]) == "J4:1", "没车的层 5 张单，别的层 2 台车、4 张单：匀 1 台过去，不管那边的单下得多早");
        check(Call(twoCars, [], [1, 1, 1, 1, 2, 2, 2, 2, 2]) == "J0:1", "没车的层还没满防抖时间：先不匀，做本层的");
        check(Call([.. twoCars, own], [2], [1, 1, 1, 1, 2, 2, 2, 2, 2]) == "J0:1", "已经匀过去 1 台：再匀，那边剩下的车就更忙了，不匀");
        check(Call([.. twoCars, own], [2], [1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2]) == "J0:1", "1 台车 8 张单，别的层 2 台车 4 张单：匀完两边一样忙，不匀");
        check(Call([.. twoCars, own], [2], [1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2, 2, 2]) == "J4:1", "有车的层也一样：1 台车 9 张单，别的层 2 台车 4 张单，匀 1 台");
        check(LayerShortage.Gives(49, 2, 100, 1) && !LayerShortage.Gives(60, 2, 100, 1), "大批量：1 台车 100 张单，别的层 2 台车 49 张就匀，60 张不匀");
        check(Call(twoCars, [2], [1, 1, 1, 1, 1, 2]) == "J0:1", "没车的层只有 1 张单，别的层每台车都有好几张：不匀，免得匀走又叫回来");
        check(Call(twoCars, [2], [1, 1, 1, 1, 1, 2], noCar: [2]) == "J5:1", "没车的层只有 1 张单，已经等满 10 分钟：别的层再忙，有 2 台车就过去 1 台");
        check(Call([World.Car(1, 1), World.Car(4, 1)], [2, 3], [1, 1, 1, 1, 1, 2, 3], noCar: [2, 3]) is "J0:1,J5:1", "两个没车的层都等满 10 分钟，别的层只有 2 台车：只过去 1 台，留 1 台做本层的");
        check(Call([World.Car(1, 1)], [2], [1, 2, 2, 2], noCar: [2]) == "J0:1", "没车的层等满 10 分钟，别的层只有 1 台车、自己有单：还是不让");
        check(Call([.. twoCars, own], [2], [1, 1, 1, 1, 1, 2], noCar: [2]) == "J0:1", "已经有车过去了：不再叫");
        check(Call([World.Car(1, 1)], [2], [1, 2, 2, 2]) == "J0:1", "别的层只有 1 台车、自己有单：不匀，免得两层轮流没车");
        check(Call([World.Car(1, 1), World.Car(4, 1)], [2], [1, 1, 1, 2, 2, 2, 2]) is "J0:1,J3:1", "匀走 1 台，另一台留下做本层的单");
        {
            // 从 a 层匀 1 台到 b 层以后，单数不变时，反过来不会成立
            var n = Enumerable.Range(0, 61);
            check(!(from oa in n from ob in n from ca in Enumerable.Range(1, 6) from cb in Enumerable.Range(0, 6)
                    where LayerShortage.Short(ob, cb) && LayerShortage.Gives(oa, ca, ob, cb) && LayerShortage.Short(oa, ca - 1) && LayerShortage.Gives(ob, cb + 1, oa, ca - 1)
                    select 1).Any(), "匀完以后反过来不成立，单数不变就不会来回调");
        }
        check(Call([World.Car(1, 1), World.Car(2, 1), World.Car(3, 5)], [2], [2, 5]) is "J0:1,J1:5", "跨层的不影响本层的单照派");
        check(Assign(one, busy, [Job("A", 7, 1, flow: JobFlow.Out), Job("C", null, 3, flow: JobFlow.In)], ratio: (1, 1, 1)) == "C:1", "轮到出库，但出库单的通道里有车在忙：先做入库");
        check(Assign(one, free, [Job("A", 7, 1, flow: JobFlow.Out), Job("C", null, 0, flow: JobFlow.In)], ratio: (1, 1, 1)) == "A:1", "通道不忙时出入库照常轮流");
        check(Assign(two, free, [Job("M1", 7, 0, flow: JobFlow.Move), Job("M2", 8, 1, flow: JobFlow.Move), Job("O1", null, 2, flow: JobFlow.Out), Job("O2", null, 3, flow: JobFlow.Out)], ratio: (1, 1, 1)).Split(',').Select(x => x[0]).SequenceEqual("MO"), "移库先下了 2 单、出库后下 2 单，2 台车：出库、移库各给 1 台");
    }
}
