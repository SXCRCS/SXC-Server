// dotnet run --project tests/ManualCommand.Tests
// 用真实内核和内存存储验证人工命令，不连设备、不写数据库。
using Kean.Domain.Kernel.CommandHandlers;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Infrastructure.Connection.Kernel.FourWay;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过 " + what);
    Console.WriteLine("通过 " + what);
}

if (args is ["hand"]) { await PickupTests.HandAsync(Check); return; }   // 只跑取放货核对位置、解绑、人工处置这一组
if (args is ["jobs"]) { await JobRecordTests.RunAsync(Check); return; }   // 只跑作业记录这一组
if (args is ["ports"]) { await PickupTests.PortsAsync(Check); return; }   // 只跑站台这一组
if (args is ["walk"]) { await PickupTests.WalkAsync(Check); await PickupTests.SwitchTwiceAsync(Check); return; }   // 只跑行走指令丢失、换路线这一组
if (args is ["lane"]) { await PickupTests.LaneAsync(Check); return; }   // 只跑通道这一组
if (args is ["startup"]) { await StartupTests.RunAsync(Check); return; }   // 只跑启动、写库这一组
if (args is ["start"]) { await PickupTests.StartReportAsync(Check); return; }   // 只跑回告 WMS“开始执行”这一组
if (args is ["cancel"]) { await PickupTests.CancelAsync(Check); await PickupTests.CancelOrderAsync(Check); return; }   // 只跑取消这一组
if (args is ["start-point"]) { await ExecutorRuleTests.StartPointAsync(Check); return; }   // 只跑发指令前核对起点这一组
if (args is ["cancel-stop"]) { await ExecutorRuleTests.CancelStopAsync(Check); return; }   // 只跑取消时停在哪一格这一组
if (args is ["executor"]) { await ExecutorRuleTests.RunAsync(Check); return; }   // 只跑车辆执行器规则这一组
if (args is ["intake"]) { await PickupTests.IntakeAsync(Check); return; }   // 只跑接单这一组
if (args is ["round6-3"]) { await PickupTests.Round63Async(Check); return; }   // 只跑第六轮第 3 轮这一组
if (args is ["round6-4"]) { await PickupTests.Round64Async(Check); return; }   // 只跑第六轮第 4 轮这一组
if (args is ["crash"]) { await PickupTests.CrashAfterFinishAsync(Check); return; }   // 只跑“放完货断电重启”
if (args is ["claims"]) { await PickupTests.StaleClaimsAsync(Check); return; }   // 只跑“认领没关完就断电”
if (args is ["faults", var first, var many, var rate]) { await PickupTests.FaultsAsync(Check, int.Parse(first), int.Parse(many), double.Parse(rate)); return; }   // 随机故障：起始种子 个数 出错概率

// ---------- 取货 / 放货的货位判据 ----------
VehicleView Car(LoadState load, bool idle, bool? carrying) =>
    new(1, "m", VehicleState.Idle, new Pose(0, 0, TravelAxis.Main), null, -1, -1, [0], null, 0, 0, Load: load, IdleConfirmed: idle, Carrying: carrying);
Check(!ManualCargo.IsCarrying(Car(LoadState.Loaded, true, false)), "空车停在货物下方不算带货");
Check(ManualCargo.IsCarrying(Car(LoadState.Loaded, false, null)) && ManualCargo.IsCarrying(Car(LoadState.Loaded, true, true)), "带货车识别为带货");
Check(ManualCargo.RejectReason(true, true) != null && ManualCargo.RejectReason(true, false) == null && ManualCargo.RejectReason(false, true) == null, "已带货时拒绝再取货");
Check(ManualCargo.CellLoadedAfter(true, false, false) == false, "取到货后该格改为无货");
Check(ManualCargo.CellLoadedAfter(true, false, true) == null, "空顶不改货位");
Check(ManualCargo.CellLoadedAfter(false, true, false) == true, "放货后该格改为有货");
Check(ManualCargo.CellLoadedAfter(false, false, false) == null, "空放不改货位");

// ---------- 一键登记 ----------
// 12 × 8 的通道图；1 正常空闲、2 人工停用、3 作业中、4 离线、5 位置不自洽被转维护、6 取消中
const int W = 12, H = 8;
int At(int x, int y) => y * W + x;
var map = new SiteMap(W, H, Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, CellType.Road)).ToArray(),
    Config: new KernelConfig(AutoRecoverOnReconnect: false));
var io = new FakeVehicles();
await using var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, new SystemClock());
for (int id = 1; id <= 6; id++)
{
    await rt.RegisterVehicleAsync(id, "m", new Pose(0, At(0, id), TravelAxis.Main));
    io.Report(id, At(0, id));
}
async Task<VehicleView> View(int id) => (await rt.QueryAsync()).Vehicles.Single(v => v.RmsId == id);
Check((await rt.QueryAsync()).Vehicles.All(v => v.State == VehicleState.Idle), "六台车上报后空闲");

await rt.ManualAsync(new ManualCommand.EnterMaintenance(2, "检修", "测试"));
Check((await rt.SubmitMoveAsync(MoveAdmission.Manual, 3, At(8, 3))).Accepted, "3 号车开始作业");
io.GoOffline(4);
io.Report(5, At(6, 5));   // 空闲车报到别的格：不自洽，自动转维护
Check((await rt.SubmitMoveAsync(MoveAdmission.Manual, 6, At(8, 6))).Accepted, "6 号车开始作业");
await rt.ManualAsync(new ManualCommand.CancelRoute(6));
Check((await View(5)).State == VehicleState.Maintenance, "5 号车位置不自洽，转维护");
string route3 = (await View(3)).RouteId!;

var busy = await rt.ManualAsync(new ManualCommand.RegisterAllPositions("测试", [1, 2, 3, 4, 5, 6]));
Check(!busy.Accepted && busy.Message.Contains("车5：车正在动或处于手动") && busy.Message.Contains("车3：正在作业") && (await View(5)).State == VehicleState.Maintenance, "一键登记：正在动的车跳过，状态和占用不变");
var result = await rt.ManualAsync(new ManualCommand.RegisterAllPositions("测试"));
Console.WriteLine("  " + result.Message);
Check(result.Accepted, "一键登记已执行");
Check((await View(2)).State == VehicleState.Maintenance, "人工停用的车保持停用");
Check((await View(3)) is { State: VehicleState.Working } w && w.RouteId == route3 && !io.Invalidated.ContainsKey(3), "作业中的车路线不受影响");
Check((await View(4)).State == VehicleState.Offline, "离线车不按旧位置登记");
Check((await View(5)) is { State: VehicleState.Locating } c5 && c5.LastConfirmed.CellIdx == At(6, 5), "卡住的车登记到实际所在格");
Check(result.Message.Contains("等待停稳确认 1 台") && (await View(6)).PendingRegisterCell == At(0, 6), "取消中的车等停稳确认，不计入成功");

// 6 号车停到了下一格：不能再按旧格登记
io.ConfirmInvalidated(6, At(1, 6));
Check((await View(6)) is { PendingRegisterCell: null } v6 && v6.State != VehicleState.Locating && v6.RouteId != null, "停到别的格后不按旧格登记，占用保持");
// ---------- 人工按层移车（手动换层开关关）的停车格选点：与层均衡共用 LayerParking ----------
// 两层 10 × 4，提升机在第 2 层 (0,0)；第 2 层自由避让点 (2,0) 禁停、(3,1) 距 4、(5,0) 距 5、(6,1) 充电格、(9,3) 距 12；第 1 层没配避让点
{
    const int PW = 10, PH = 4;
    int G(int layer, int x, int y) => (layer - 1) * PW * PH + y * PW + x;
    var cells = Enumerable.Range(0, 2 * PW * PH).Select(i =>
    {
        int local = i % (PW * PH), x = local % PW, y = local / PW;
        var type = i == G(2, 6, 1) ? CellType.Charger : CellType.Road;
        return new CellMeta(i, x, y, type, NoStop: i == G(2, 2, 0));
    }).ToArray();
    var pmap = new SiteMap(PW, PH, cells, Layers: [1, 2],
        Facilities: [new FacilityResource(ResourceKind.Lift, 1, "L1", [new CellRef(1, 0), new CellRef(2, 0)])]);
    var lc = new LayerConfig(FreeParkingCells: new Dictionary<int, IReadOnlyList<int>>
    {
        [2] = [G(2, 9, 3), G(2, 5, 0), G(2, 2, 0), G(2, 6, 1), G(2, 3, 1)],
    });
    StrategySnapshot Snap(IReadOnlyList<OccupancyWindow> occ, IReadOnlyList<int> blocked) =>
        new("s", 1, 1, 100, DateTime.UtcNow, 1000, SiteRunState.Running, [], [], [], [],
            occ, blocked, new DispatchBudget());

    Check(LegacyDictConfigAdapter.ParkingDictName(1) == "一层自由避让点" && LegacyDictConfigAdapter.ParkingDictName(10) == "十层自由避让点"
        && LegacyDictConfigAdapter.ParkingDictName(11) == "十一层自由避让点" && LegacyDictConfigAdapter.ParkingDictName(19) == "十九层自由避让点"
        && LegacyDictConfigAdapter.ParkingDictName(0) is null && LegacyDictConfigAdapter.ParkingDictName(20) is null, "各层自由避让点的字典名，含 11 层");
    Check(!LayerParking.Configured(lc, 1) && LayerParking.Pick(Snap([], []), pmap, lc, 1) is null, "目标层没配自由避让点：不选格（人工按层移车拒绝）");
    Check(LayerParking.Configured(lc, 2) && LayerParking.Pick(Snap([], []), pmap, lc, 2) is { Layer: 2 } p1 && p1.CellIdx == G(2, 3, 1),
        "选离提升机最近的可停避让点，跳过禁停格和充电格");
    Check(LayerParking.Pick(Snap([new OccupancyWindow(7, 2, G(2, 3, 1), 90, 110)], []), pmap, lc, 2)?.CellIdx == G(2, 5, 0), "被占用的格不选，换下一个");
    Check(LayerParking.Pick(Snap([new OccupancyWindow(7, 2, G(2, 3, 1), 50, 100)], []), pmap, lc, 2)?.CellIdx == G(2, 3, 1), "占用已结束的格照常可选");
    Check(LayerParking.Pick(Snap([new OccupancyWindow(7, 1, G(2, 3, 1), 90, 110)], []), pmap, lc, 2)?.CellIdx == G(2, 3, 1), "别的层的占用不影响本层");
    Check(LayerParking.Pick(Snap([new OccupancyWindow(7, 2, G(2, 3, 1), 90, 110)], [G(2, 5, 0)]), pmap, lc, 2)?.CellIdx == G(2, 9, 3), "隔离格不选");
    Check(LayerParking.Pick(Snap([new OccupancyWindow(7, 2, G(2, 3, 1), 90, 110), new OccupancyWindow(8, 2, G(2, 9, 3), 0, Tick.Forever)], [G(2, 5, 0)]), pmap, lc, 2) is null,
        "全部不可用时不选格（人工按层移车拒绝：暂无可用停车格）");
}
// ---------- 移车请求排队时的说明 ----------
{
    string Text(RouteFailReason why, string msg = "规划失败") => KernelManualCommandHandler.QueuedText(new MoveResult(false, null, why, msg, Queued: true), 1012, "04-08-03");
    Check(Text(RouteFailReason.BlockedByFrozen) is var t && t.StartsWith("还没下发：车 1012") && t.Contains("04-08-03") && t.Contains("路被其他车占用或锁住") && !t.Contains("BlockedByFrozen"), "排队说明：写明还没下发和原因，不带英文代码");
    Check(Text(RouteFailReason.GoalOccupied).Contains("目标格被占用") && Text(RouteFailReason.None, "场地恢复中").Contains("场地恢复中"), "排队说明：目标被占用、其他原因照实写");
}
await JobRecordTests.RunAsync(Check);
await PickupTests.HandAsync(Check);
await PickupTests.CancelAsync(Check);
await PickupTests.CancelOrderAsync(Check);
await PickupTests.StartReportAsync(Check);
await PickupTests.RunAsync(Check);
await PickupTests.LaneAsync(Check);
await PickupTests.PortsAsync(Check);
await PickupTests.WalkAsync(Check);
await PickupTests.SwitchTwiceAsync(Check);
await PickupTests.FaultsAsync(Check, 1, 16, 0.3);
await PickupTests.Round63Async(Check);   // 第六轮第 3 轮
await PickupTests.Round64Async(Check);   // 第六轮第 4 轮
PortTests.Run(Check);
await RouteRestoreTests.Run(Check);
await LaneTests.RunAsync(Check);
await StartupTests.RunAsync(Check);
await ExecutorRuleTests.RunAsync(Check);
Console.WriteLine("人工命令检查通过。");

sealed class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
{
    private long _seq;
    public Dictionary<int, string> Invalidated { get; } = [];
    public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) => Task.CompletedTask;
    public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
    public Task InvalidateCommandsAsync(int rmsId, string requestId, bool offlineByHand, CancellationToken ct = default) { Invalidated[rmsId] = requestId; return Task.CompletedTask; }
    public void Report(int id, int cell) => PositionChanged?.Invoke(new(id, null, ++_seq, null, PositionSource.CellArrival, new Pose(0, cell, TravelAxis.Main)));
    public void GoOffline(int id) => Offline?.Invoke(new(id));
    public void ConfirmInvalidated(int id, int cell) => CommandsInvalidated?.Invoke(new(id, Invalidated[id], true, Cell: cell));
    public event Action<VehiclePositionEvent>? PositionChanged;
    public event Action<VehicleOffline>? Offline;
    public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;
#pragma warning disable CS0067
    public event Action<VehicleTaskProgress>? TaskProgress;
    public event Action<VehicleFaulted>? Faulted;
    public event Action<VehicleOnline>? Online;
    public event Action<VehicleTelemetry>? Telemetry;
#pragma warning restore CS0067
}
