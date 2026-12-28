using System.Text.Json;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;

// 一层格号沿用 NEWTEST 的映射。二层使用全局格号，确保切层后不串线。
var codes = new CellCodeIndex(Enumerable.Range(0, 500)
    .Select(i => ($"{i / 250 + 1:00}-{i % 10 + 1:00}-{i % 250 / 10 + 1:00}", i)));
Pose At(int idx) => new(idx / 250 + 1, idx, TravelAxis.Main);
RouteView PathFor(int id, params int[] cells) =>
    new(id, new Route($"R{id}", cells.Select(At).ToArray(), [], [], [], 1, 1, true), RouteStatus.Executing);
VehicleView Car(int id, int at, int granted, PermitBlocker? hold = null) =>
    new(id, "rgv", VehicleState.Working, At(at), $"R{id}", 0, granted, [at], hold, 0, 0);
void Check(bool condition, string what)
{
    if (!condition) throw new InvalidOperationException(what);
    Console.WriteLine($"通过 {what}");
}

var blocked = Car(1009, 162, 0, new(1005, 3, WaitReason.Occupied));
var moving = Car(1005, 174, 1) with { OccupiedCells = [174, 184] };
var other = Car(1002, 412, -1);
var ahead = Car(1011, 166, 1, new(1005, 3, WaitReason.YieldOrder));
var snap = new SiteSnapshot(7, SiteRunState.Running, [blocked, moving, ahead, other],
    [PathFor(1009, 162, 172, 173, 174, 184, 194, 204, 214), PathFor(1005, 174, 184, 194),
     PathFor(1011, 166, 176, 175, 174), PathFor(1002, 412, 422, 172, 173, 423)], [],
    [new(1009, 1005, 3, WaitReason.Occupied), new(1011, 1005, 3, WaitReason.YieldOrder)], []);
KernelFloorTraffic Floor(SiteSnapshot s) => KernelFloorTraffic.FromSnapshot(s, codes, 1);
var floor = Floor(snap);
Check(floor.Routes.Select(r => r.RmsId).SequenceEqual([1005, 1009, 1011]) &&
    floor.Routes[1].Steps[^1].CellCode == "01-05-22", "全层多车与格码");
Check(floor.Blocks.Count == 2 && floor.Blocks[0].Kind == "Waiting" &&
    floor.Blocks[0].RmsId == 1009 && floor.Blocks[0].BlockerIds.SequenceEqual([1005]) &&
    floor.Blocks[0].CellCode == "01-05-18" && floor.Blocks[1].Kind == "Ahead", "区分停等、前方受阻，忽略仍在行进的旧等待边");
var upper = KernelFloorTraffic.FromSnapshot(snap, codes, 2);
Check(upper.Routes.Single().Steps.Count == 2 && upper.Routes.Single().GrantedStep == -1 &&
    upper.Blocks.Count == 0, "跨层折返不补线，未获许可也保留预判路线");
var clear = snap with { Vehicles = [blocked with { HoldBlocker = null }, moving, ahead with { CancelPending = true }] };
Check(Floor(clear).Blocks.Count == 0, "旧等待边、取消和几何交叉不产生阻挡");
var multi = snap with { Vehicles = [blocked with { HoldBlocker = new(1005, 3, WaitReason.LaneDirection, [1005, 1011, 1005]) },
    moving, ahead with { HoldBlocker = null }], WaitEdges = [new(1009, 1005, 3, WaitReason.LaneDirection), new(1009, 1011, 3, WaitReason.LaneDirection)] };
Check(Floor(multi).Blocks.Single().BlockerIds.SequenceEqual([1005, 1011]), "有多台车挡着时保留全部车号并去重");
// 挡它的车隔着一格（通道里的保护格），或在层间线的别的格：停下来等的照样写是哪台车；还在走的只认压着那一格的
var aside = moving with { LastConfirmed = At(184), ConfirmedStep = 1, OccupiedCells = [184] };
Check(Floor(snap with { Vehicles = [blocked, aside] }).Blocks.SingleOrDefault() is { Kind: "Waiting", RmsId: 1009, BlockerIds: [1005], CellCode: "01-05-18" }, "挡路的车没压着那一格：停等的也显示是哪台车");
Check(Floor(snap with { Vehicles = [blocked with { GrantedStep = 2 }, aside] }).Blocks.Count == 0, "还在走的：没压着那一格的不算");
var isolated = snap with { Vehicles = [blocked with { HoldBlocker = new(null, 3, WaitReason.Quarantined) }] };
Check(Floor(isolated).Blocks.Single() is { Reason: "Quarantined", BlockerIds.Count: 0 }, "禁入格无假想阻挡车");
var parked = moving with { State = VehicleState.Idle, RouteId = null, OccupiedCells = [174] };
var queued = blocked with { State = VehicleState.Idle, RouteId = null, PendingGoal = 174, HoldBlocker = null };
var queue = snap with { Vehicles = [queued, parked], Routes = [], WaitEdges = [] };
Check(Floor(queue).Routes.Count == 0 && Floor(queue).Blocks.Single() is { Kind: "TargetOccupied", RmsId: 1009, BlockerIds: [1005] },
    "无路线的排队车和空闲挡车");
Check(Floor(queue with { Vehicles = [queued, parked with { LastConfirmed = At(194), OccupiedCells = [194] }] }).Blocks.Count == 0,
    "目标腾空后关系消失");
Check(Floor(snap with { Vehicles = [moving with { LastConfirmed = At(184), ConfirmedStep = 1 }] })
    .Routes.Single().Steps.First().Step == 1, "裁剪已走步后保留原始步号");
Check(await KernelFloorTraffic.OfAsync(new KernelHost(), 1) == null, "内核未启动不回放历史路线");
if (args.Length == 1)
    File.WriteAllText(args[0], JsonSerializer.Serialize(floor, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
