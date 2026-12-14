// dotnet run --project tests/ManualCommand.Tests
// 用真实内核和内存存储验证人工命令，不连设备、不写数据库。
using Kean.Domain.Kernel.CommandHandlers;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Infrastructure.Connection.Kernel.FourWay;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过 " + what);
    Console.WriteLine("通过 " + what);
}

// ---------- 取货 / 放货的货位判据 ----------
VehicleView Car(LoadState load, bool idle, bool? carrying) =>
    new(1, "m", VehicleState.Idle, new Pose(0, 0, TravelAxis.Main), null, -1, -1, [0], null, 0, 0, Load: load, IdleConfirmed: idle, Carrying: carrying);
Check(!ManualCargo.IsCarrying(Car(LoadState.Loaded, true, false)), "空车停在货物下方不算带货");
Check(ManualCargo.IsCarrying(Car(LoadState.Loaded, false, null)) && ManualCargo.IsCarrying(Car(LoadState.Loaded, true, true)), "带货车识别为带货");
Check(ManualCargo.RejectReason(true, true) != null && ManualCargo.RejectReason(true, false) == null && ManualCargo.RejectReason(false, true) == null, "已带货时拒绝再取货");
Check(ManualCargo.CellLoadedAfter(true, false, LoadState.Loaded) == false, "取到货后该格改为无货");
Check(ManualCargo.CellLoadedAfter(true, false, LoadState.Empty) == null, "空顶不改货位");
Check(ManualCargo.CellLoadedAfter(false, true, LoadState.Empty) == true, "放货后该格改为有货");
Check(ManualCargo.CellLoadedAfter(false, false, LoadState.Empty) == null, "空放不改货位");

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
await rt.ManualAsync(new ManualCommand.CancelRoute(6, CancelMode.FinishCurrentSegment));
Check((await View(5)).State == VehicleState.Maintenance, "5 号车位置不自洽，转维护");
string route3 = (await View(3)).RouteId!;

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
Console.WriteLine("人工命令检查通过。");

sealed class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
{
    private long _seq;
    public Dictionary<int, string> Invalidated { get; } = [];
    public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) => Task.CompletedTask;
    public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
    public Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) { Invalidated[rmsId] = requestId; return Task.CompletedTask; }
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
