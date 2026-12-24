// dotnet run --project tests/GalaxisMonitor.Tests
// 使用真实驱动和监控广播队列，进程内生成心跳，不连设备、不写数据库。
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Infrastructure.Connection;
using Kean.Infrastructure.Utilities;
using Newtonsoft.Json.Linq;

var driver = new FourWayVehicleGalaxisDriver(null, null);
var monitor = new MonitorSocketConnection();
var moving = new GalaxisCodec.Status(
    SeqNo: 1, DeviceType: 1, DeviceNo: 1, TaskNo: 14, TaskResult: 1,
    CurX: 7, CurY: 8, CurZ: 1, Distance: 0, Barcode: GalaxisCodec.Barcode(0, 7, 8, 1),
    CarStatus: 2, PalletStatus: 0, ReserveStatus: 0x24, DriveDirection: 1, HasRack: 1,
    Electric: 87, Warnings: new byte[15], ComponentType: 0, Usage: 0);

await FaultHistoryTests.RunAsync(Check);

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

async Task<Data> Decode(GalaxisCodec.Status status, bool swapXY = true)
{
    var device = new WCSDEVICE { DeviceId = status.DeviceNo, Parameter = new JObject { ["swapXY"] = swapXY } };
    var bytes = GalaxisCodec.EncodeStatus(status, crcFilled: true);
    var data = await driver.DecodeInput(device, bytes);
    var ack = data.Value<byte[]>("ack");
    if (status.SeqNo == 0) Check(ack == null, "序号为零不回心跳");
    else Check(ack.Length == 25 && FrameFormat.Galaxis.Check(ack, strictCrc: true) == null
        && ack[4] == status.SeqNo && ack[5] == status.DeviceType && ack[6] == status.DeviceNo, "心跳应答保持原样");
    data.Remove("ack");
    return data;
}

// 按 1 号车任务 14 的路线生成 6 格反馈，X 从 7 减到 1，移动时逻辑坐标始终是起点。
for (int step = 0; step <= 6; step++)
{
    bool done = step == 6;
    int x = 7 - step;
    var status = moving with
    {
        SeqNo = step + 1, Barcode = GalaxisCodec.Barcode(0, x, 8, 1), Distance = 7575 * step / 6,
        CurX = done ? x : 7, CarStatus = done ? 1 : 2, TaskResult = done ? 0 : 1, DriveDirection = done ? 0 : 1
    };
    var data = await Decode(status);
    var pushed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    monitor.BroadcastHandler = json => { pushed.TrySetResult(json.ToString()); return Task.CompletedTask; };
    await monitor.Broadcast("1", data);
    var msg = JObject.Parse(await pushed.Task.WaitAsync(TimeSpan.FromSeconds(3)))["1"];
    var raw = msg["raw"];
    string cell = $"01-08-{x:D2}";
    Check(raw.Value<int>("curX") == status.CurX && raw.Value<long>("curBarcode") == status.Barcode
        && raw.Value<long>("distance") == status.Distance, "协议原值");
    Check(raw.Value<int>("Tier") == 1 && raw.Value<int>("Bay") == 8 && raw.Value<int>("Row") == x, "地图坐标");
    Check(raw.Value<string>("CurrentCell") == cell && raw.Value<string>("currentCell") == cell
        && raw.Value<string>("realCell") == cell, "地图和详情栏位置一致");
    Check(raw.Value<int>("TowardX") == 1 && raw.Value<int>("MotionStatus") == status.DriveDirection, "主轨轮系及停车");
    Check(msg.Value<string>("state") == (done ? "Idle" : "Running"), "车辆状态");
    Console.WriteLine($"协议 X={status.CurX}，监控位置 {cell}，已行驶 {status.Distance} mm");
}

var next = moving with { TaskNo = 15, Barcode = GalaxisCodec.Barcode(128, 6, 8, 2), ReserveStatus = 0x13, DriveDirection = 4 };
var first = await Decode(next);
Check((string)first.Raw["currentCell"] == "02-08-06" && (int)first.Raw["TowardX"] == 0, "非零属性、条码层和子轨");
var other = await Decode(next with { DeviceNo = 2 }, swapXY: false);
Check((string)other.Raw["currentCell"] == "02-06-08", "不换轴");
var lost = next with { Barcode = 0 };
var held = await Decode(lost);
Check((string)held.Raw["currentCell"] == "02-08-06" && (long)held.Raw["curBarcode"] == 0, "同车漏码不回跳、不改协议值");
var fault = await Decode(lost with { DriveDirection = 0, CarStatus = 5, TaskResult = 4 });
Check((string)fault.Raw["currentCell"] == "02-08-06", "定位异常保留最后扫码格");
var fresh = await Decode(lost with { TaskNo = 16 });
Check((string)fresh.Raw["currentCell"] == "01-08-07", "新任务首帧漏码使用逻辑坐标");
var idle = await Decode(lost with { DriveDirection = 0, CarStatus = 1, CurX = 3, TaskResult = 0 });
Check((string)idle.Raw["currentCell"] == "01-08-03" && (int)idle.Raw["TowardX"] == 0, "静止无条码回退到终点、保留轮系");
var empty = await Decode(next with { PalletStatus = 1, HasRack = 1 });
Check((int)empty.Raw["HighStatus"] == 3 && empty.Loaded == 0, "空顶");
var full = await Decode(next with { PalletStatus = 1, HasRack = 0, SeqNo = 0 });
Check((int)full.Raw["PalletState"] == 1 && full.Loaded == 1, "载货");
var lowered = await Decode(next with { PalletStatus = 0, DriveDirection = 0, CarStatus = 3 });
Check((int)lowered.Raw["HighStatus"] == 1 && (int)lowered.Raw["ChargeStatus"] == 1 && (int)lowered.Raw["BatteryStatus"] == 87, "落下、充电、电量");
var abnormal = await Decode(next with { PalletStatus = 2, ReserveStatus = 0 });
Check(abnormal.Raw["HighStatus"] == null && abnormal.Raw["TowardX"] == null, "异常值不触发错误动画");
Check(await driver.DecodeInput(new WCSDEVICE(), new byte[50]) == null, "拒绝错误长度");
// 网页收得慢、一直没收完：车的报文照常处理，不能等推送；收完以后补发每台车最新的状态
{
    var slow = new MonitorSocketConnection();
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var sent = new List<JObject>();
    slow.BroadcastHandler = json => { lock (sent) sent.Add((JObject)json.DeepClone()); return gate.Task; };
    await slow.Broadcast("1001", new JObject { ["n"] = -1 });
    for (int i = 0; i < 40 && sent.Count == 0; i++) await Task.Delay(50);
    Check(sent.Count == 1, "第一条马上推送");
    var frames = Enumerable.Range(1001, 13).Select(car => Task.Run(async () => { for (int n = 0; n < 20; n++) await slow.Broadcast(car.ToString(), new JObject { ["n"] = n, ["bytes"] = new JArray(n) }); })).ToArray();
    await Task.WhenAny(Task.WhenAll(frames), Task.Delay(3000));
    Check(frames.All(t => t.IsCompleted), "推送卡住时，13 台车的报文处理不能跟着卡住");
    lock (sent) Check(sent.Count == 1, "上一次没发完，不重复发");
    gate.SetResult();
    for (int i = 0; i < 60 && sent.Count < 2; i++) await Task.Delay(50);
    lock (sent) Check(sent.Count == 2 && sent[1].Count == 13 && sent[1].Properties().All(p => (int)p.Value["n"] == 19 && p.Value["bytes"] is JArray { Count: 1 }), "恢复后一次补发，每台车只留最新状态");
    Console.WriteLine("网页收得慢时不拖住车的通信，检查通过。");
}
Console.WriteLine("Galaxis 监控推送检查通过。");
