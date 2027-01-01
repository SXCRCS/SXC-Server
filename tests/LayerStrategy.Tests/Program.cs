// dotnet run --project tests/LayerStrategy.Tests
// 每层车数上限、派车时本层任务优先、自动调车。不连设备、不写数据库。加参数 sim 打印仿真对比。
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Infrastructure.Connection.Kernel.FourWay;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过 " + what);
    Console.WriteLine("通过 " + what);
}

if (args is ["port"]) { await EvasionTests.PortAsync(Check); return; }   // 只跑层间线口、放回和让位记忆这一组
if (args is ["unbind"]) { await EvasionTests.UnbindAsync(Check); return; }   // 只跑“解绑重新派车先不派原来的车”这一组
if (args is ["runtime"]) { await RuntimeRuleTests.RunAsync(Check); return; }   // 只跑内核运行时规则这一组
if (args is ["dispatch"]) { DispatchTests.Run(Check); return; }   // 只跑派车这一组
if (args is ["submit"]) { await KernelTests.SubmitAsync(Check); return; }   // 只跑“提交、对账出错时别的单照常派”
if (args is ["canwork"]) { await KernelTests.CanWorkAsync(Check); return; }   // 只跑“本层有没有车能干活”
if (args is ["fault"]) { foreach (var run in KernelTests.FaultAlarmCases(Check)) try { await run(); } catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); } return; }   // 只跑“连续出错报警”
if (args is ["retry"]) { try { await KernelTests.RetryAsync(Check); } catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); } return; }   // 只跑“排队的行走请求会不会漏算”
if (args is ["standoff"]) { await StandoffTests.RunAsync(Check); return; }   // 只跑提升机口这一组
if (args is ["yield"]) { await EvasionTests.CannotYieldAsync(Check); return; }   // 只跑“空闲车让不开时怎么提示”
if (args is ["charging"]) { foreach (var run in KernelTests.ChargingCases(Check).Append(() => EvasionTests.YieldFaultAsync(Check)).Append(() => { EvasionTests.Swap(Check); return Task.CompletedTask; })) try { await run(); } catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); } return; }   // 只跑充电、让位、调车互相影响这一组
if (args is ["jam"]) { foreach (var run in EvasionTests.JamCases(Check)) try { await run(); } catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); } return; }   // 只跑“堵车时库出错、断线、没有路”这一组
if (args is ["isolate"]) { foreach (var run in EvasionTests.IsolationCases(Check)) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 异常冲出来了：" + ex.Message); } return; }   // 只跑“一台车、一张单出错不带累别的”这一组
if (args is ["scan"]) { foreach (var run in EvasionTests.ScanCases(Check)) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 异常冲出来了：" + ex); } return; }   // 只跑“漏扫、误读、短暂离线”这一组
if (args is ["round5"]) { foreach (var run in EvasionTests.Round5Cases(Check).Concat(KernelTests.Round5Cases(Check))) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 " + ex); } return; }   // 只跑第五轮第 5 轮这一组
if (args is ["round6"]) { foreach (var run in SixthRound1Tests.Cases(Check).Concat(KernelTests.Round6Cases(Check))) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 " + ex); } return; }   // 只跑第六轮第 1 轮这一组
if (args is ["round6-2"]) { foreach (var run in EvasionTests.Round62Cases(Check)) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 " + ex); } return; }   // 只跑第六轮第 2 轮这一组
if (args is ["round6-3"]) { foreach (var run in EvasionTests.Round63Cases(Check)) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 " + ex); } return; }   // 只跑第六轮第 3 轮这一组
if (args is ["round6-4"]) { foreach (var run in EvasionTests.Round64Cases(Check).Concat(StandoffTests.Round64Cases(Check)).Concat(KernelTests.Round64Cases(Check))) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 " + ex); } return; }   // 只跑第六轮第 4 轮这一组
if (args is ["evasion"]) { await EvasionTests.RunAsync(Check); return; }   // 只跑避让这一组
if (args is ["reserve"]) { foreach (var run in KernelTests.ReserveCases(Check)) try { await run(); } catch (Exception ex) { Console.WriteLine(ex.Message.StartsWith("未通过") ? ex.Message : "未通过 异常冲出来了：" + ex); } return; }   // 只跑保留层和充电这一组
// 卡住测试：random 起始种子 结束种子 每层几台车 拍数 载货比例，数有几组卡住
if (args is ["random", ..])
{
    int from = int.Parse(args[1]), to = int.Parse(args[2]), cars = int.Parse(args[3]), ticks = int.Parse(args[4]);
    double share = double.Parse(args[5]);
    var runs = await Task.WhenAll(Enumerable.Range(from, to - from + 1).Select(seed => Task.Run(() => EvasionTests.RandomRunAsync(seed, cars, ticks, share))));
    Console.WriteLine($"{cars} 台车、载货比例 {share}：{runs.Length} 组，卡住 {runs.Count(r => r.Stuck > 0)} 组，到终点 {runs.Sum(r => r.Arrived)} 次，一趟最多让 {runs.Max(r => r.MostEvades)} 次，内核一拍最长 {runs.Max(r => r.MaxPumpMs):F0} 毫秒");
    return;
}

var t0 = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);

// ---------- 每层车数口径 ----------
{
    var snap = World.Snap(t0, [World.Car(1, 1), World.Car(2, 1) with { HeadingLayers = [2] }, World.Car(3, 2) with { State = VehicleState.Offline },
        World.Car(5, 2) with { State = VehicleState.Fault }, World.Car(6, 2) with { State = VehicleState.Maintenance },
        World.Car(4, 3) with { State = VehicleState.Unregistered }], []);
    var cap = new LayerCapacity(snap, new LayerConfig(MaxVehicles: new Dictionary<int, int> { [1] = 2, [2] = 4, [3] = 1 }));
    Check(cap.Count(1) == 2 && cap.Count(2) == 3, "正在换层过来的车算进目标层，离开前仍算在原层；故障的、离线的也算，禁用的不算");
    Check(cap.Count(3) == 0 && cap.Room(3) == 1, "没登记的车不算");
    Check(cap.FullLayer(9, 1) == 1 && cap.FullLayer(9, 2) is null && cap.FullLayer(9, 4) is null, "到上限的层不能进；没写上限的层不限");
    Check(cap.FullLayer(1, 1) is null && cap.FullLayer(2, 2) is null, "已经算在该层里的车不重复要名额");
    cap.Enter(9, 2);
    Check(cap.FullLayer(8, 2) == 2, "同一轮里先进的车占掉名额");
}

// ---------- 迁入、迁出同时进行 ----------
{
    // 第 2 层上限 2：2 号车正从第 2 层去第 3 层，1 号车正从第 1 层来第 2 层
    var caps = new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 1 };
    StrategyVehicle leaving = World.Car(2, 2) with { HeadingLayers = [3] }, coming = World.Car(1, 1) with { HeadingLayers = [2] };
    var both = new LayerCapacity(World.Snap(t0, [leaving, coming], []), new LayerConfig(MaxVehicles: caps));
    Check(both.Count(1) == 1 && both.Count(2) == 2 && both.Count(3) == 1, "同时有进有出：起始层离开前、目标层出发起，两头都算");
    Check(both.FullLayer(9, 2) == 2 && both.FullLayer(9, 1) == 1 && both.FullLayer(9, 3) == 3, "要走的车还没离开，起始层不提前放别的车进来");
    var left = new LayerCapacity(World.Snap(t0, [World.Car(2, 3), coming], []), new LayerConfig(MaxVehicles: caps));
    Check(left.FullLayer(9, 2) is null && left.Count(2) == 1 && left.FullLayer(9, 3) == 3, "车真正离开后起始层立刻空出名额，目标层不重复算");
}

// ---------- 派车 ----------
LayerConfig Layers(Dictionary<int, int>? caps = null) => new(AllowChangeLayer: true, MaxVehicles: caps);
AssignmentResult Assign(LayerConfig lc, IReadOnlyList<StrategyVehicle> cars, IReadOnlyList<StrategyJob> jobs)
{
    var cfg = StrategyConfig.Default() with { Layer = lc };
    var snap = World.Snap(t0, cars, jobs);
    return new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget);
}
string Pairs(AssignmentResult r) => string.Join(" ", r.Assignments.OrderBy(a => a.JobId, StringComparer.Ordinal).Select(a => $"{a.JobId}:{a.RmsId}"));
{
    // 10 张单：两台车做还太多，要叫第三台
    StrategyJob[] jobs = [.. "ABCDEFGHIJ".Select((c, i) => World.Job(c.ToString(), 2, t0.AddSeconds(i)))];
    StrategyVehicle[] cars = [World.Car(1, 1), World.Car(2, 1), World.Car(3, 3)];
    Check(Assign(Layers(), cars, jobs).Assignments.Count == 3, "没设上限：三台车都去第 2 层");
    var r = Assign(Layers(new() { [2] = 2 }), cars, jobs);
    Check(r.Assignments.Count == 2 && r.Assignments.All(a => a.JobId is "A" or "B"), "上限 2：同一轮只放 2 台进去，先下单的先派");
    Check(r.Skipped.Single(s => s.JobId == "C") is { Reason: SkipReason.LayerFull, Detail: { } d } && d.Contains("上限 2"), "没派的单写明该层已满");

    var busy = World.Car(4, 2) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X" };
    r = Assign(Layers(new() { [2] = 1 }), [.. cars, busy], jobs);
    Check(r.Assignments.Count == 0 && r.Skipped.All(s => s.Reason == SkipReason.LayerFull), "该层已有车在干活且到上限：别层的车不进");
    r = Assign(Layers(new() { [2] = 1 }), [.. cars, World.Car(5, 1) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X", HeadingLayers = [2] }], jobs);
    Check(r.Assignments.Count == 0, "正在过来的车也占名额");
    StrategyVehicle goingOut = World.Car(5, 2) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X", HeadingLayers = [3] };
    Check(Assign(Layers(new() { [2] = 1 }), [.. cars, goingOut], jobs).Assignments.Count == 0, "派车：第 2 层的车正要走但还没离开，别层的车先不进");
    Check(Assign(Layers(new() { [2] = 1 }), [.. cars, goingOut with { Pose = World.Car(5, 3).Pose, HeadingLayers = null }], jobs).Assignments.Count == 1, "派车：它离开后就派一台进去");
    r = Assign(Layers(new() { [2] = 1 }), [.. cars, World.Car(6, 2)], jobs);
    Check(Pairs(r) == "A:6", "到上限的层里，本层的空闲车照常接单");
    r = Assign(Layers(new() { [2] = 1 }), [World.Car(6, 2), World.Car(7, 2), World.Car(8, 2), World.Car(1, 1)], jobs);
    Check(r.Assignments.Count == 3 && r.Assignments.All(a => a.RmsId >= 6), "已超过上限的层：本层的车照常干活，只是不再进车");

    // 名额只剩 1 个时，被挤下来的车应在同一轮改去别的层，不白等
    StrategyJob[] mixed = [World.Job("A", 2, t0), World.Job("B", 2, t0.AddSeconds(1)), World.Job("C", 4, t0.AddSeconds(2))];
    r = Assign(Layers(new() { [2] = 1 }), [World.Car(1, 1), World.Car(2, 1)], mixed);
    Check(r.Assignments.Select(a => a.JobId).Order().SequenceEqual(["A", "C"]), "被名额挤下来的车同一轮改派别层的单");
}
{
    // 车在第 3 层；最早的单在第 8 层，第 3 层还有晚 1 分钟的单
    StrategyJob[] jobs = [World.Job("far", 8, t0), World.Job("near1", 3, t0.AddSeconds(60)), World.Job("near2", 3, t0.AddSeconds(70))];
    Check(Pairs(Assign(Layers(), [World.Car(1, 3)], jobs)) == "near1:1", "本层只有 1 台车又有单：先做本层的单，不管别层的单早多少");
    Check(Pairs(Assign(Layers(), [World.Car(1, 3), World.Car(2, 5)], jobs)) == "far:2 near1:1",
        "两台车：本层的车做本层，别层的车去最早的那单，不会都挤在第 3 层");
    StrategyJob[] urgent = [World.Job("near", 3, t0), World.Job("urgent", 8, t0.AddSeconds(60)) with { Priority = 5 }];
    Check(Pairs(Assign(Layers(), [World.Car(1, 3)], urgent)) == "urgent:1", "高优先级的单不受本层优先影响");
}

{
    // 排在最前面的 300 单都在满了的第 2 层，后面一单在第 1 层：照样派得出去
    var full = World.Car(9, 2) with { State = VehicleState.Fault };
    StrategyJob[] jobs = [.. Enumerable.Range(0, 300).Select(i => World.Job($"A{i:D3}", 2, t0.AddSeconds(i))), World.Job("Z", 1, t0.AddSeconds(600))];
    Check(Pairs(Assign(Layers(new() { [2] = 1 }), [World.Car(1, 1), full], jobs)) == "Z:1", "前面 300 单都派不了时，排在后面的单仍能派出");
}
{
    // 一条单行通道中间停着一台不动的车：试算马上判不可行，不把整段时域搜完
    int C(int x) => x;
    var map = new SiteMap(30, 1, Enumerable.Range(0, 30).Select(i => new CellMeta(i, i, 0, CellType.Road)).ToArray());
    var car = World.Car(1, map.Layers?[0] ?? map.Layer) with { Pose = new Pose(map.Layer, C(0), TravelAxis.Main) };
    StrategySnapshot Snap(bool blocked) => World.Snap(t0, [car], []) with { BuildId = map.BuildId, Occupancy = blocked ? [new OccupancyWindow(2, map.Layer, C(15), 0, Tick.Forever)] : [] };
    TrialResult Try(bool blocked) => new SnapshotTrialPlanner(map, new Dictionary<string, IVehicleAdapter> { ["m"] = new FourWayModelAdapter("m") }, Snap(blocked))
        .Plan(1, car.Pose, new PoseGoal(map.Layer, C(29)), car.Context, 100, new SearchLimit(50000));
    Check(Try(false).Status == TrialStatus.Ok, "试算：通道没堵时走得通");
    Check(Try(true) is { Status: TrialStatus.Infeasible, NodesUsed: 0 }, "试算：通道被停着的车堵死时马上判不可行");
}

// ---------- 跨层充电 ----------
{
    var charging = new ChargingConfig(Enabled: true);
    StrategyVehicle low = World.Car(1, 1) with { Energy = new EnergySample(25, t0, 1) };
    ChargerView[] chargers = [new("C2", 2, 0, TravelAxis.Cross, true, null, 0)];
    IReadOnlyList<ChargingAdvice> Charge(Dictionary<int, int>? caps, params StrategyVehicle[] cars)
    {
        var cfg = StrategyConfig.Default() with { Layer = Layers(caps), Charging = charging };
        return new DefaultChargingPolicy(cfg).Advise(World.Snap(t0, cars, []) with { Chargers = chargers }, new FakePlanner(), ChargingMemory.Empty);
    }
    var other = World.Car(2, 2) with { State = VehicleState.Fault };
    Check(Charge(null, low, other).Any(a => a is { RmsId: 1, ChargerCode: "C2", Level: ChargingLevel.MustCharge }), "没设上限：低电量车可跨层充电");
    StrategyVehicle Soc(double soc) => low with { Energy = new EnergySample(soc, t0, 1) };
    Check(Charge(null, Soc(15), other).Any(a => a is { RmsId: 1, ChargerCode: "C2", Level: ChargingLevel.MustCharge }), "电量低于 20%：照样自动派去充电");
    Check(Charge(null, Soc(4), other).Single(a => a.RmsId == 1) is { Level: ChargingLevel.EnergyRisk, ChargerCode: null }, "电量低于关机保护线：只告警，等人工");
    Check(Charge(new() { [2] = 1 }, low, other).Single(a => a.RmsId == 1).Level == ChargingLevel.Unreachable, "目标层已满：不跨层充电，告警");
    // 没有能去的桩：写明是哪一种；电量够干活（60%）的车本来就不用急着充，不提示
    string? Hint(ChargerView at, double soc, Dictionary<int, int>? caps = null) { chargers = [at]; return Charge(caps, Soc(soc), other).SingleOrDefault(a => a.RmsId == 1)?.Hint; }
    ChargerView There(int layer = 2, bool healthy = true, int? by = null) => new("C2", layer, 0, TravelAxis.Cross, healthy, by, by is null ? 0 : 1);
    Check(Hint(There(), 25, new() { [2] = 1 }) == TaskWait.ChargeLayerFull, "没有能去的充电位：提示那一层车满了");
    Check(Hint(There(healthy: false), 25) == TaskWait.ChargeNone, "没有能去的充电位：提示充电位都停用了");
    Check(Hint(There(by: 2), 25) == TaskWait.ChargeFull, "没有能去的充电位：提示充电位上都有车");
    Check(Hint(There(by: 2), 59) == TaskWait.ChargeFull && Hint(There(1, by: 2), 61) is null, "电量到了 60%：能干活，不提示没有充电位");
    Check(Hint(There(), 25) is null, "有能去的充电位：不提示");
}

// ---------- 自动调车 ----------
{
    // 6 层，每层 3 个避让点
    var map = World.Map(6);
    var parking = Enumerable.Range(1, 6).ToDictionary(l => l, l => (IReadOnlyList<int>)Enumerable.Range(5, 3).Select(i => World.Cell(l, i)).ToList());
    LayerConfig Auto(Dictionary<int, int>? caps = null) => new(AllowChangeLayer: true, LayerRebalanceEnabled: true, AllowChangeLayerSoc: 45,
        MaxVehiclesPerLayer: 7, ReservedLayers: [1], MaxVehicles: caps, FreeParkingCells: parking);
    (DefaultLayerRebalancePolicy Policy, LayerRebalanceMemory Memory) New(LayerConfig lc) =>
        (new DefaultLayerRebalancePolicy(StrategyConfig.Default() with { Layer = lc }, map), new LayerRebalanceMemory());
    StrategyVehicle C(int id, int layer, DateTime at) => World.Car(id, layer) with { Energy = new EnergySample(80, at, 1) };
    StrategyJob Blocked(string id, int layer) => World.Job(id, layer, t0) with { PreconditionsMet = false };

    var (p, m) = New(Auto());
    LayerRebalanceResult At(int sec, StrategyVehicle[] cars, StrategyJob[] jobs, int inFlight = 0) =>
        p.Advise(World.Snap(t0.AddSeconds(sec), cars.Select(c => c with { Energy = new EnergySample(80, t0.AddSeconds(sec), 1) }).ToList(), jobs), m, inFlight);
    string Moves(LayerRebalanceResult r) => string.Join(" ", r.Advices.OrderBy(a => a.ToLayer).Select(a => $"{a.RmsId}:{a.FromLayer}>{a.ToLayer}"));

    StrategyVehicle[] four = [C(1, 1, t0), C(2, 1, t0), C(3, 1, t0), C(4, 1, t0)];
    StrategyJob[] three = [Blocked("a", 3), Blocked("b", 4), Blocked("c", 4), Blocked("d", 6)];
    Check(At(0, four, three).Advices.Count == 0 && At(40, four, three).Advices.Count == 0, "刚缺车不调，要连续满 60 秒");
    Check(At(50, four, []).Advices.Count == 0 && At(60, four, three).Advices.Count == 0, "中途不缺了就重新计时");
    var got = At(120, four, three);
    Check(got.Advices.Count == 2 && got.Advices.Select(a => a.ToLayer).Distinct().Count() == 2 && got.Advices.Any(a => a.ToLayer == 4),
        "多层同时缺车：一次调两台去不同的层，任务多的层先调");
    Check(got.Advices.Select(a => a.RmsId).Distinct().Count() == 2 && got.Advices.All(a => a.Goal.Layer == a.ToLayer), "每台车只去一层，停在目标层的避让点");

    (p, m) = New(Auto());
    At(0, four, three);
    Check(At(100, four, three, 2).Advices.Count == 0, "途中已有 2 台时不再发");
    Check(At(120, four, three, 1).Advices.Count == 1, "途中 1 台时只再发 1 台");

    (p, m) = New(Auto(new() { [3] = 0, [4] = 1 }));
    At(0, [.. four, C(9, 4, t0) with { State = VehicleState.Fault }], three);
    Check(Moves(At(100, [.. four, C(9, 4, t0) with { State = VehicleState.Fault }], three)).EndsWith(">6"), "到上限的层不调车，只去还有名额的层");
    // 断线的车还停在那一层，占着名额（用户 2026-12-25 定）；要让出来就把它禁用
    foreach (var (gone, takes) in new[] { (VehicleState.Offline, true), (VehicleState.Maintenance, false) })
    {
        (p, m) = New(Auto(new() { [3] = 0, [4] = 1 }));
        At(0, [.. four, C(9, 4, t0) with { State = gone }], three);
        Check(Moves(At(100, [.. four, C(9, 4, t0) with { State = gone }], three)).Contains(">4") != takes, $"{gone} 的车{(takes ? "照样占名额：不再调车过去" : "不占名额：照样能调一台过去")}");
    }
    // 本层 2 台车都堵在半路（有路线、走不动、暂时干不了活），单子再多也不超过上限 2
    StrategyVehicle Jam(int id) => C(id, 4, t0) with { State = VehicleState.Working, RouteId = "R" + id, Blocks = VehicleBlock.ManualRequired };
    (p, m) = New(Auto(new() { [3] = 0, [4] = 2 }));
    At(0, [.. four, Jam(9), Jam(10)], three);
    Check(Moves(At(100, [.. four, Jam(9), Jam(10)], three)).EndsWith(">6"), "本层的车都堵着：照样算本层的车，到了上限不再调车过去");

    (p, m) = New(Auto());
    StrategyVehicle[] one = [C(1, 1, t0)];
    At(0, one, three);
    Check(At(100, one, three).Advices.Count == 0, "保留车层只剩 1 台车时不调走");

    // 车少层多、两层任务数来回变化：已经到位的车不应跟着来回跑
    (p, m) = New(Auto());
    int swings = 0; int at2 = 3;
    for (int s = 0; s < 7200; s += 20)
    {
        bool flip = s / 400 % 2 == 0;
        StrategyJob[] jobs = [.. Enumerable.Range(0, flip ? 3 : 2).Select(i => Blocked($"x{i}", 3)), .. Enumerable.Range(0, flip ? 2 : 3).Select(i => Blocked($"y{i}", 5))];
        foreach (var a in At(s, [C(1, 1, t0), C(2, at2, t0)], jobs).Advices.Where(a => a.RmsId == 2)) { swings++; at2 = a.ToLayer; }
    }
    Check(swings == 0, "两层任务量差不多、来回变化时车不来回跑");

    // 途中的车：目标层算已有，起始层算已少
    StrategyVehicle Moving(int id, int from, int to) => C(id, from, t0) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X", HeadingLayers = [to] };
    (p, m) = New(Auto());
    StrategyVehicle[] toSix = [C(1, 1, t0), C(2, 1, t0), Moving(3, 1, 6)];
    At(0, toSix, [Blocked("a", 6)]);
    Check(At(100, toSix, [Blocked("a", 6)]).Advices.Count == 0, "目标层已有车在路上：不重复调车");
    (p, m) = New(Auto());
    StrategyVehicle[] drain = [C(1, 1, t0), Moving(2, 1, 6)];
    At(0, drain, [Blocked("a", 3)]);
    Check(At(100, drain, [Blocked("a", 3)]).Advices.Count == 0, "起始层已有车要走：剩下的保留车不再调走");
    foreach (bool capped in new[] { false, true })
    {
        (p, m) = New(Auto(capped ? new() { [1] = 1 } : null));
        StrategyVehicle[] refill = [Moving(1, 1, 6), C(2, 4, t0)];
        At(0, refill, []);
        Check(Moves(At(100, refill, [])) == (capped ? "" : "2:4>1"), capped ? "保留车层上限 1、原来的车还没离开：先不补车" : "保留车层唯一的车要走：补一台");
        if (!capped) continue;
        StrategyVehicle[] gone = [C(1, 6, t0), C(2, 4, t0)];
        At(120, gone, []);
        Check(Moves(At(200, gone, [])) == "2:4>1", "原来的车离开后再补车");
    }

    // 和派车同一条账（LayerShortage）
    string Called(int orders, params StrategyVehicle[] cars)
    {
        (p, m) = New(Auto());
        StrategyJob[] jobs = [.. Enumerable.Range(0, orders).Select(i => Blocked($"x{i}", 5))];
        At(0, cars, jobs);
        return Moves(At(100, cars, jobs));
    }
    Check(Called(1, four).EndsWith(">5") && Called(2, four).Split(' ') is [var single] && single.EndsWith(">5"), "没车的层有 1 张或 2 张单：只调 1 台");
    Check(Called(2, [.. four[..3], Moving(4, 1, 5)]) == "" && Called(2, [.. four[..3], C(4, 5, t0)]) == "", "没车的层有 2 张单，派车已经叫了 1 台（在路上或已经到了）：自动调车不再调第 2 台");
    Check(Called(4, [.. four[..3], Moving(4, 1, 5)]).EndsWith(">5"), "有 4 张单、已经叫了 1 台：还缺，再调 1 台");
    Check(Called(4, [.. four[..2], Moving(3, 1, 5), Moving(4, 1, 5)]) == "" && Called(9, [.. four[..2], Moving(3, 1, 5), Moving(4, 1, 5)]) == "", "4 张或 9 张单、已经有 2 台：不再调");
    (p, m) = New(Auto());
    StrategyVehicle[] shared = [C(1, 1, t0), C(2, 2, t0), C(3, 2, t0), C(4, 5, t0)];
    StrategyJob[] uneven = [Blocked("a", 2), Blocked("b", 2), .. Enumerable.Range(0, 8).Select(i => Blocked($"y{i}", 5))];
    At(0, shared, uneven);
    Check(Moves(At(100, shared, uneven)) is "2:2>5" or "3:2>5", "都有单但差得多：从每台车摊的单少的层调 1 台去单多的层，保留车层只剩 1 台的不动");

    // 没有任务时只补保留车层，不乱调
    (p, m) = New(Auto());
    StrategyVehicle[] away = [C(1, 4, t0), C(2, 5, t0)];
    At(0, away, []);
    Check(Moves(At(100, away, [])) == "1:4>1", "保留车层没车：补 1 台，挑最近的");
    (p, m) = New(Auto());
    At(0, four, []);
    Check(At(100, four, []).Advices.Count == 0, "没有任务、保留车层有车：不调车");

    // 刚到一层的车要停够 5 分钟
    (p, m) = New(Auto());
    At(0, [C(1, 1, t0), C(2, 2, t0)], []);
    At(20, [C(1, 1, t0), C(2, 3, t0)], []);
    At(40, [C(1, 1, t0), C(2, 3, t0)], [Blocked("a", 6)]);
    Check(At(200, [C(1, 1, t0), C(2, 3, t0)], [Blocked("a", 6)]).Advices.Count == 0, "车刚到一层，没停够 5 分钟不调走");
    Check(Moves(At(340, [C(1, 1, t0), C(2, 3, t0)], [Blocked("a", 6)])) == "2:3>6", "停够后可以调走");
}

if (args is ["lane"]) { await EvasionTests.TwoInLaneAsync(Check); await EvasionTests.OneByOneAsync(Check); return; }   // 只跑一条通道两台车这一组
await ConfigTests.RunAsync(Check);
DispatchTests.Run(Check);
await KernelTests.CanWorkAsync(Check);
await KernelTests.RunAsync(Check);
foreach (var run in KernelTests.ReserveCases(Check)) await run();   // 保留层和充电
await StandoffTests.RunAsync(Check);
await EvasionTests.RunAsync(Check);
await EvasionTests.PortAsync(Check);
await RuntimeRuleTests.RunAsync(Check);
foreach (var run in EvasionTests.Round5Cases(Check).Concat(KernelTests.Round5Cases(Check))) await run();
foreach (var run in SixthRound1Tests.Cases(Check).Concat(KernelTests.Round6Cases(Check))) await run();   // 第六轮第 1 轮
foreach (var run in EvasionTests.Round62Cases(Check)) await run();   // 第六轮第 2 轮
foreach (var run in EvasionTests.Round63Cases(Check)) await run();   // 第六轮第 3 轮
foreach (var run in EvasionTests.Round64Cases(Check).Concat(StandoffTests.Round64Cases(Check)).Concat(KernelTests.Round64Cases(Check))) await run();   // 第六轮第 4 轮
Simulation.Run(Check, args.Contains("sim"));
Console.WriteLine("换层策略检查通过。");
