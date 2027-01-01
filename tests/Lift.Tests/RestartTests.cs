#nullable enable
using Kean.Domain;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Lifts;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Infrastructure.Connection.Lifts;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;
using System.Text.Json;

/// <summary>
/// 换层做到一半服务重启：停掉内核和车辆网关，用同一份库（内核库、设备任务、T_DEVICE_TASK）、同一辆车、同一台 PLC 重新起一套，看是否沿用原组号 / 任务号接着做完。
/// 地图 3 层，每层一行 8 格：x=0 提升机格，x=1、2 层间线，3~7 通道；车 1 从 1 层 x=5 去 2 层 x=5。
/// </summary>
static class RestartTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await World.LostGroupAsync(check);
        // 对照：不重启
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Arrived), "重启对照：不重启，换层做完" + w.Why());
            check(w.Plc.Text == "取车1,写5,送车2,写6", $"重启对照：PLC 命令顺序正确（{w.Plc.Text}）");
            check(w.Repo.LastDeleted == "Completed/Completed/Completed/Completed", $"换层做完：留痕里四步都是完成（{w.Repo.LastDeleted}）");
        }

        // 换层途中每条指令写库都先失败一次（一半其实写进去了）：重试后做完，不停在轿厢里
        foreach (bool late in new[] { false, true })
            await using (var w = await World.NewAsync())
            {
                w.FailTasksOnce(late);
                await w.SubmitAsync();
                check(await w.Until(() => w.Arrived), $"换层途中指令写库先失败一次（{(late ? "其实写进了" : "没写进")}）：重试后换层做完，不停在轿厢里" + w.Why());
                check(w.Plc.Text == "取车1,写5,送车2,写6", $"换层途中指令写库先失败一次：PLC 命令没有多写（{w.Plc.Text}）");
            }

        // 等提升机很久：不算停滞、不报空闲（报了空闲内核会取消任务并放掉提升机），到位后接着做完
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldPickup = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Plc.Text == "取车1"), "久等提升机：车停在层间线" + w.Why());
            await w.Steps(600);   // 5 分钟
            check(w.LiftHeld && w.Rows.Count == 4 && !(await w.AlarmsAsync()).Any(a => a.Kind == AlarmKind.VehicleStalled), "久等提升机：等 5 分钟不判停滞，任务和提升机都还在" + w.Why());
            w.Plc.ReleasePickup();
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "久等提升机：到位后换层做完，没有重来" + w.Why());
        }

        // 等提升机时车自己故障了一会又好了：不能一直卡在故障，写 6 放开提升机、车恢复可用，重新下单能做完
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldPickup = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Plc.Text == "取车1"), "等提升机时车故障：准备" + w.Why());
            w.Car.Faulty = true;
            await w.Steps(20);
            check(await w.StateAsync() == VehicleState.Fault && w.LiftHeld, "等提升机时车故障：内核冻结这台车，提升机还占着" + w.Why());
            w.Car.Faulty = false;
            bool freed = await w.Until(() => w.Rows.Count == 0 && !w.LiftHeld);
            await w.Steps(20);
            check(freed && w.Plc.Text == "取车1,写6" && await w.StateAsync() == VehicleState.Idle, "等提升机时车故障：好了以后写 6 放开提升机，车恢复空闲" + w.Why());
            w.Plc.ReleasePickup();   // 提升机把取消的那次取车跑完
            await w.SubmitAsync(requestId: "REQ-2");
            check(await w.Until(() => w.Arrived), "等提升机时车故障：重新下单能换层做完" + w.Why());
        }

        // 车停偏了报定位异常：内核停下这条路线、转故障；指令没结束时不能点自恢复；人用遥控开回码上复位后自动恢复
        await using (var w = await World.NewAsync())
        {
            w.Car.Hold = true;
            await w.SubmitAsync(World.G(1, 1));
            check(await w.Until(() => w.Car.Pending != null), "定位异常：准备" + w.Why());
            string? why = await w.SelfRecoverAsync();
            check(why?.Contains("没结束的指令") == true && w.Car.Pending!.Kind == VehicleCommandKind.Move, "自恢复：原指令没结束时被拒，车没收到（" + why + "）" + w.Why());
            w.Car.Lost = true;
            await w.Steps(20);
            check(await w.StateAsync() == VehicleState.Fault, "定位异常：车转故障，不再派车" + w.Why());
            await w.Steps(200);
            check(await w.StateAsync() == VehicleState.Fault && w.Car.Pending!.Kind == VehicleCommandKind.Move, "定位异常：内核不自己动车" + w.Why());
            check(w.Logs.ToArray().Count(l => l.Contains("设备故障 Relocate")) == 1, "定位异常：车一直没动，同一个故障只报一次" + w.Why());
            why = await w.SelfRecoverAsync();
            check(why == null && w.Car.Pending!.Kind == VehicleCommandKind.SelfRecover, "自恢复：原指令结束后可以下发（接口保留）" + why + w.Why());
        }
        await using (var w = await World.NewAsync())
        {
            w.Car.Hold = true;
            await w.SubmitAsync(World.G(1, 1));
            await w.Until(() => w.Car.Pending != null);
            w.Car.Lost = true;
            await w.Steps(60);
            w.Car.ResetAt(World.G(1, 3));
            await w.Steps(30);
            check(await w.StateAsync() == VehicleState.Idle, "定位异常：遥控开到码上复位后，内核自动登记位置并恢复空闲" + w.Why());
            await w.SubmitAsync(World.G(1, 1), "REQ-2");
            check(await w.Until(() => w.Car.Cell == World.G(1, 1)), "定位异常：恢复后能接新任务" + w.Why());
        }

        // 通信断一下，取车没写出去：恢复后自动再写，不用人重发
        await using (var w = await World.NewAsync())
        {
            w.Plc.Io.FailReads = w.Plc.Io.FailWrites = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Rows.Count == 4 && w.Rows[0].Error.Contains("自动重试")) && w.Rows[0].State == InstructionState.Created, "取车没写出去：任务上写明在重试，仍算没下发" + w.Why());
            await w.Steps(20);
            check(w.Car.Cell == World.G(1, 1), "取车没写出去：车停在层间线等" + w.Why());
            w.Plc.Io.FailReads = w.Plc.Io.FailWrites = false;
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "取车没写出去：恢复后自动下发，换层做完" + w.Why());
        }

        // 车进了轿厢、还没写 5 和送车时提升机报故障：复位后自动接着写
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.G(1, 0), () => w.Plc.Fault = w.Car.Pending?.ToCell == World.G(1, 0)), "送车前提升机故障：车进了轿厢" + w.Why());
            w.Plc.Fault = true;
            await w.Steps(10);
            check(w.Plc.Text == "取车1" && w.Rows[2].Error.Contains("故障"), "送车前提升机故障：先不写，任务上写明故障" + w.Why());
            w.Plc.Fault = false;
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "送车前提升机故障：复位后自动写 5、送车，换层做完" + w.Why());
        }

        // 写 6 时通信断一下：恢复后自动补写，提升机不会一直锁着
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.Goal, () => w.Plc.Io.FailWrites = World.LayerOf(w.Car.Cell) == 2 && w.Car.Cell != World.G(2, 0)), "写 6 失败：准备" + w.Why());
            await w.Steps(10);
            check(w.LiftHeld && w.Rows.Count == 4 && w.Plc.Text == "取车1,写5,送车2", "写 6 失败：提升机先不放给别的车" + w.Why());
            w.Plc.Io.FailWrites = false;
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "写 6 失败：恢复后自动补写，放开提升机" + w.Why());
        }

        // 重启后任务号从 1 重新取：避开提升机现在报的号，不然会把上一单的"完成"当成这一单的
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync(World.G(3, 5));
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Plc.Text == "取车1"), "任务号：准备" + w.Why());
            await w.StopAsync();
            w.ForgetKernel();
            w.Repo.Rows.Clear();
            await w.StartAsync();
            await w.Steps(8);
            await w.SubmitAsync(requestId: "REQ-2");
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,取车2,写5,送车3,写6", $"任务号：重启后不和提升机现在报的 1 重复（{w.Plc.Text}）" + w.Why());
        }

        await using (var w = await World.NewAsync())
        {
            string told = await w.ChargingReportsAsync(2, World.G(2, 6), VehicleRunState.Ready, VehicleRunState.Ready, VehicleRunState.Charging, VehicleRunState.Charging, VehicleRunState.Unknown, VehicleRunState.Ready);
            check(told == "说不清 False True 说不清 False", $"车报的“充电中”随遥测马上传给内核（{told}）");
        }

        // 人删残留的换层组：提升机正给别的车用，不能写 6 解锁；也不能连累这台车正在走的别的路线
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldSend = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), "删残留组：准备，车 1 在轿厢里" + w.Why());
            var (done, message) = await w.EndLiftOfOtherAsync(2, World.G(2, 6));
            check(done && w.Plc.Text == "取车1,写5,送车2", $"删残留组：提升机里有别的车，只删记录、不写 6（{message}）" + w.Why());
            w.Plc.ReleaseSend();
            check(await w.Until(() => w.Arrived), "删残留组：车 1 换层照常做完" + w.Why());
        }
        // 不是换层的路线要开进提升机格（轿厢不在这一层，是空井道）：执行器拦下
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync(World.G(1, 0));
            check(await w.Until(() => w.Logs.ToArray().Any(l => l.Contains("LiftCellBlocked"))), "开进提升机格：不是换层就拦下" + w.Why());
            await w.Steps(60);
            check(w.Car.Cell != World.G(1, 0) && w.Plc.Text == "", "开进提升机格：车没进去，也没叫提升机" + w.Why());
        }

        // 1 车在层间线等提升机时重启
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldPickup = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Plc.Text == "取车1"), "重启 1：取车已下发，车停在层间线等" + w.Why());
            int group = w.Rows[0].Task;
            await w.RestartAsync();
            await w.Steps(15);
            check(w.Rows.Count == 4 && w.Rows.All(r => r.Task == group) && w.Plc.Text == "取车1" && w.Car.Cell == World.G(1, 1) && w.LiftHeld,
                "重启 1：重启后沿用原组，不重发取车，车继续在层间线等，提升机仍占着" + w.Why());
            w.Plc.ReleasePickup();
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "重启 1：提升机到位后接着换层做完，没有换号" + w.Why());
        }

        // 2 车正开进轿厢时重启（重启期间车自己走完）：还没写 5、没送车
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Pending?.ToCell == World.G(1, 0), () => w.Car.Hold = w.Car.Cell == World.G(1, 1)), "重启 2：车收到进轿厢指令" + w.Why());
            await w.StopAsync();
            w.Car.Hold = false;
            w.Car.Step();
            check(w.Car.Cell == World.G(1, 0) && w.Plc.Text == "取车1", "重启 2：服务停着时车自己进了轿厢，送车没发过");
            await w.StartAsync();
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "重启 2：接着写 5、用原任务号送车，换层做完" + w.Why());
        }

        // 3 车在轿厢里、送车途中重启（连续重启两次）；同车另有一组更旧的残留
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldSend = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), "重启 3：送车已下发，车在轿厢里" + w.Why());
            w.Repo.AddGroup(900, 901, 1, 3, older: true);   // 开始换层以后才放进来：一开始就有的话，这次换层会先等它
            await w.RestartAsync();
            await w.Steps(15);
            await w.RestartAsync();
            await w.Steps(15);
            check(w.Plc.Text == "取车1,写5,送车2" && w.Car.Cell == World.G(1, 0) && w.LiftHeld, "重启 3：重启两次都不重发送车，车在轿厢里等" + w.Why());
            w.Plc.ReleaseSend();
            check(await w.Until(() => w.Car.Cell == World.Goal && w.Rows.Count == 4) && w.Plc.Text == "取车1,写5,送车2,写6", "重启 3：到层后接着出车，换层做完" + w.Why());
            check(w.Rows.All(r => r.Task == LiftChangeRows.GroupBase + 900 && r.State == InstructionState.Created), "重启 3：更旧的残留组不接着做、不改动，留给人处理");
        }

        // 4 车到目标层、坐标已设、还没驶出轿厢时重启（驶出指令车没收到）
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Dropped > 0, () => w.Car.Drop = w.Car.Cell == World.G(2, 0)), "重启 4：车在目标层轿厢里，驶出指令没收到" + w.Why());
            await w.StopAsync();
            w.Car.Drop = false;
            await w.StartAsync();
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "重启 4：确认出车门控后驶出，换层做完" + w.Why());
        }

        // 5 车已出轿厢、还没写 6 时重启：补写 6
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Pending is { Kind: VehicleCommandKind.Move } && w.Car.Cell == World.G(2, 0), () => w.Car.Hold = w.Car.Cell == World.G(2, 0)), "重启 5：车收到驶出指令" + w.Why());
            await w.StopAsync();
            w.Car.Hold = false;
            w.Car.Step();
            check(World.LayerOf(w.Car.Cell) == 2 && w.Car.Cell != World.G(2, 0) && w.Plc.Text == "取车1,写5,送车2", "重启 5：服务停着时车自己出了轿厢，6 没写");
            await w.StartAsync();
            check(await w.Until(() => w.Rows.Count == 0 && !w.LiftHeld) && w.Plc.Text == "取车1,写5,送车2,写6", "重启 5：补写 6，删组，释放提升机" + w.Why());
        }

        // 6 组已建、取车没发出去就重启：用原任务号补发
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldPickup = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Plc.Text == "取车1"), "重启 6：准备" + w.Why());
            await w.StopAsync();
            w.Repo.Rows[0].State = InstructionState.Created;   // 改成"组建了、取车没写给 PLC"的样子
            w.Plc.Forget();
            w.Plc.HoldPickup = false;
            await w.StartAsync();
            check(await w.Until(() => w.Arrived) && w.Plc.Text == "取车1,写5,送车2,写6", "重启 6：取车没发过，用原任务号补发后做完" + w.Why());
        }

        // 7 轿厢里，重新算的路线目标层与原组不一致：标错误、不动
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldSend = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), "重启 7：准备" + w.Why());
            await w.StopAsync();
            foreach (var r in w.Repo.Rows) r.Parameters = r.Parameters.Replace("\"to\":2", "\"to\":3");
            await w.StartAsync();
            await w.Steps(60);
            check(w.Plc.Text == "取车1,写5,送车2" && w.Car.Cell == World.G(1, 0) && w.Rows.Any(r => r.State == InstructionState.Error && r.Error.Contains("不一致")) && w.LiftHeld,
                "重启 7：目标层对不上，标错误、不动车、不写 PLC、提升机仍占着" + w.Why());
        }

        // 8 车在梯外，内核里已没有这条路线：等够时间按取消写 6
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldPickup = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Plc.Text == "取车1"), "重启 8：准备" + w.Why());
            await w.StopAsync();
            w.ForgetKernel();
            await w.StartAsync();
            await w.Steps(40);
            check(w.Plc.Text == "取车1" && w.Rows.Count == 4, "重启 8：没有路线先等着，不急着解锁" + w.Why());
            check(await w.Until(() => w.Rows.Count == 0) && w.Plc.Text == "取车1,写6" && w.Car.Cell == World.G(1, 1), "重启 8：等不到路线，写 6 解锁、删组，车不动" + w.Why());
        }

        // 9 重启后人先把这组删了：不再写 PLC
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldSend = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), "重启 9：准备" + w.Why());
            await w.StopAsync();
            w.ForgetKernel();
            await w.StartAsync();
            await w.Steps(5);
            w.Repo.Rows.Clear();
            await w.Steps(40);
            check(w.Plc.Text == "取车1,写5,送车2" && w.Car.Cell == World.G(1, 0), "重启 9：组已被人删除，不再接着做、不写 PLC" + w.Why());
        }
    }

    /// <summary>库、车、PLC 跨重启保留；内核和网关每次重启新建。时钟是假的：每步走 500 毫秒</summary>
    internal sealed class World : IAsyncDisposable
    {
        public const int W = 8;
        public static int G(int layer, int x) => (layer - 1) * W + x;
        public static int LayerOf(int cell) => cell / W + 1;
        public static readonly int Goal = G(2, 5);

        public readonly PlcSim Plc;
        public readonly CarSim Car;
        public readonly RepoFake Repo = new();
        public readonly List<string> Logs = [];
        private readonly FakeClock _clock = new();
        private readonly TaskStore _tasks = new();
        private InMemoryKernelStore _store = new();
        private bool _registered;
        private TcpVehicleGateway? _gateway;
        private SiteRuntime? _runtime;

        private World()
        {
            Car = new CarSim { Cell = G(1, 5) };
            Plc = new PlcSim(Car);
            Car.Plc = Plc;
        }

        /// <summary>建换层指令组时提交成功、回复丢了（R8-02）：不留没人管的组，别的车还能用这台提升机</summary>
        public static async Task LostGroupAsync(Action<bool, string> check)
        {
            var w = new World();
            var lifts = new LiftService(NullLogger.Instance, new Dictionary<string, LiftService.Unit>
            {
                ["15001"] = new("15001", new S7LiftChannel(w.Plc.Io, "S7 connection_1", "DB1.226,b,16", "DB2.226,b,16"), new Dictionary<int, uint> { [1] = 12031, [2] = 22031, [3] = 32031 }),
            }, pollMs: 2, resetGapMs: 0);
            var log = (await new LiftServiceProvider(lifts, w.Repo, NullLoggerFactory.Instance).CreateAsync([new LiftOptions { Id = 1, Code = "L1", DeviceId = 15001 }]))!.Log;
            w.Repo.LoseReply = true;
            bool told = false;
            try { await log.CreateAsync(1, 1, 1, 3); } catch (TimeoutException) { told = true; }
            int left = w.Rows.Count;
            var (group, busy) = await log.CreateAsync(2, 1, 2, 3);
            check(told && left == 0 && group != null && w.Rows.Count == 4, $"建换层组时提交了、回复丢了：照常报错，不留残组（{left} 行），别的车接着能建（{busy ?? "建成"}）");
        }

        public static async Task<World> NewAsync() { var w = new World(); await w.StartAsync(); await w.Steps(8); return w; }

        public IReadOnlyList<RepoFake.Row> Rows => Repo.Snapshot();
        /// <summary>每条指令（按任务号 + 发没发过车）第一次写库报错；late = 其实写进去了</summary>
        public void FailTasksOnce(bool late) => _tasks.Fail = (new(), late);
        public bool LiftHeld => _store.Leases.Values.ToList().Any(l => l.Resource.Kind == ResourceKind.Lift && l.Status == LeaseStatus.Held);
        public bool Arrived => Car.Cell == Goal && Rows.Count == 0 && !LiftHeld;

        // 真重启时进程内静态变量清零：换层任务号从头编（避开台账里在用的）
        private static readonly FieldInfo LastNo = typeof(LiftServiceProvider).Assembly.GetType("Kean.Infrastructure.Connection.Kernel.LiftTaskLog")!
            .GetField("_lastNo", BindingFlags.Static | BindingFlags.NonPublic)!;

        public async Task StartAsync()
        {
            LastNo.SetValue(null, 0);
            var map = new SiteMap(W, 1, Enumerable.Range(0, 3 * W).Select(i => new CellMeta(i, i % W, 0, CellType.Road)).ToArray(), Layers: [1, 2, 3],
                Config: KernelConfig.ForProduction(new KernelConfig(RecoveryTimeoutTicks: 2)),
                Facilities: [new FacilityResource(ResourceKind.Lift, 1, "L1", [new(1, 0), new(2, 0), new(3, 0)], 5, 5,
                    Approach: [new(1, 1), new(1, 2), new(2, 1), new(2, 2), new(3, 1), new(3, 2)])]);
            var lifts = new LiftService(NullLogger.Instance, new Dictionary<string, LiftService.Unit>
            {
                ["15001"] = new("15001", new S7LiftChannel(Plc.Io, "S7 connection_1", "DB1.226,b,16", "DB2.226,b,16"), new Dictionary<int, uint> { [1] = 12031, [2] = 22031, [3] = 32031 }),
            }, pollMs: 2, resetGapMs: 0);
            var binding = await new LiftServiceProvider(lifts, Repo, NullLoggerFactory.Instance).CreateAsync([new LiftOptions { Id = 1, Code = "L1", DeviceId = 15001 }]);
            var model = new FourWayModelAdapter("m");
            _gateway = new TcpVehicleGateway(map, model, new Codec(), Car, _tasks, _clock, new VehicleGatewayOptions { TimerMs = 3 }, binding,
                s => { lock (Logs) Logs.Add(s); }, s => { lock (Logs) Logs.Add("!" + s); });
            _gateway.AddVehicle(1);
            _runtime = new SiteRuntime(map, [model], _gateway, _gateway, _clock, _store);
            _gateway.AttachPermitPort(_runtime.PermitPort);
            await _runtime.RecoverAsync();
            await _gateway.RecoverAsync();
            if (!_registered) { await _runtime.RegisterVehicleAsync(1, "m", new Pose(LayerOf(Car.Cell), Car.Cell, TravelAxis.Main)); _registered = true; }
        }

        public async Task StopAsync()
        {
            if (_gateway != null) await _gateway.DisposeAsync();
            if (_runtime != null) await _runtime.DisposeAsync();
            _gateway = null; _runtime = null;
        }

        public async Task RestartAsync() { await StopAsync(); await StartAsync(); }

        /// <summary>内核库清空（车重新登记在当前格，没有路线、没有请求）</summary>
        public void ForgetKernel() { _store = new(); _registered = false; }

        public async Task<VehicleState> StateAsync() => (await _runtime!.QueryAsync()).Vehicles.Single(v => v.RmsId == 1).State;
        public VehicleExecutorView Executor => _gateway!.View(1)!;
        public async Task<IReadOnlyList<Alarm>> AlarmsAsync() => (await _runtime!.QueryAsync()).Alarms;

        /// <summary>另一台停在 cell 的车先后报这些状态，返回遥测里“是不是在充电”的变化</summary>
        public async Task<string> ChargingReportsAsync(int id, int cell, params VehicleRunState[] runs)
        {
            var seen = new List<bool?>();
            _gateway!.Telemetry += e => { if (e.RmsId == id && (seen.Count == 0 || seen[^1] != e.Charging)) seen.Add(e.Charging); };
            _gateway.AddVehicle(id);
            int seq = 0;
            foreach (var run in runs) { _gateway.PostStatus(id, new(++seq, 0, VehicleTaskResult.Success, cell, cell, run, false, LoadState.Empty, false, false, 80, [], 0, 1)); await StepAsync(); }
            return string.Join(" ", seen.Select(x => x?.ToString() ?? "说不清"));
        }

        /// <summary>另一台停在 cell 的车，人对它的换层组点删除</summary>
        public async Task<(bool Done, string Message)> EndLiftOfOtherAsync(int id, int cell)
        {
            _gateway!.AddVehicle(id);
            for (int i = 1; i <= 8; i++) { _gateway.PostStatus(id, new(i, 0, VehicleTaskResult.Success, cell, cell, VehicleRunState.Ready, false, LoadState.Empty, false, false, 80, [], 0, 1)); await StepAsync(); }
            return await _gateway.EndLiftAsync(id, 1);
        }

        /// <summary>取消作业（同派车执行器：撤销请求、关闭认领，每拍重试）。byHand = 人在界面上点的</summary>
        public async Task CancelAsync(string jobId, bool byHand)
        {
            if (byHand) _gateway!.DropLiftWait(1, jobId);
            await _runtime!.CancelRequestAsync("REQ-" + jobId);
        }

        /// <summary>人在任务中心删这台车的换层组：内核同意了才删行（同 LiftChangeManual）</summary>
        public async Task<(bool Done, string Message)> DeleteLiftAsync()
        {
            var end = _gateway!.EndLiftAsync(1, 1);
            for (int i = 0; i < 100 && !end.IsCompleted; i++) await Task.Delay(5);
            var r = await end;
            if (r.Done) lock (Repo.Rows) Repo.Rows.Clear();
            return r;
        }

        /// <summary>车断电：断线以后不再上报</summary>
        public void PowerOff() { Off = true; _gateway!.PostOffline(1); }
        public volatile bool Off;
        public Task<ManualResult> RegisterAsync(int cell) => _runtime!.ManualAsync(new ManualCommand.RegisterPosition(1, cell));
        public Task<ManualResult> ManualAsync(ManualCommand command) => _runtime!.ManualAsync(command);
        /// <summary>现在的样子（第六轮第 4 轮的用例说明用）</summary>
        public async Task<string> TextAsync() { var v = await CarViewAsync(); return $"车在 {Car.Cell}，{v.State}，路线 {v.RouteId ?? "无"}，放行到 {v.GrantedStep}，换层行 {Rows.Count}，占梯 {LiftHeld}，PLC [{Plc.Text}]"; }
        public void DropLiftWait(string jobId) => _gateway!.DropLiftWait(1, jobId);
        public async Task<VehicleView> CarViewAsync() => (await _runtime!.QueryAsync()).Vehicles.Single(v => v.RmsId == 1);

        public async Task SubmitAsync(int? goal = null, string requestId = "REQ-1", string? jobId = null)
        {
            var r = await _runtime!.SubmitMoveAsync(MoveAdmission.Manual, 1, goal ?? Goal, jobId: jobId, requestId: jobId is null ? requestId : "REQ-" + jobId);
            if (!r.Accepted && !r.Queued) throw new InvalidOperationException("移车没受理：" + r.Message);
        }

        /// <summary>点自恢复；返回被拒原因，null = 已下发</summary>
        public async Task<string?> SelfRecoverAsync()
        {
            try { await _gateway!.SendSelfRecoverAsync(1, 50); return null; }
            catch (InvalidOperationException ex) { return ex.Message; }
        }

        /// <summary>第二台车：收到指令先不走，Go2 以后才走完（第六轮第 4 轮用）</summary>
        private int? _cell2; private int _seq2;
        public volatile bool Go2;
        public async Task AddSecondAsync(int cell, int goal)
        {
            _gateway!.AddVehicle(2);
            await _runtime!.RegisterVehicleAsync(2, "m", new Pose(LayerOf(cell), cell, TravelAxis.Main));
            _cell2 = cell;
            await Steps(10);
            await _runtime!.SubmitMoveAsync(MoveAdmission.Manual, 2, goal, requestId: "REQ-CAR2");
            await Steps(6);
        }
        private VehicleStatus Second()
        {
            var c = Car.Second;
            bool busy = c != null && _cell2 != c.ToCell;
            if (busy && Go2) { _cell2 = c!.ToCell; busy = false; }
            return new(++_seq2, c?.TaskNo ?? 0, busy ? VehicleTaskResult.Received : VehicleTaskResult.Success, _cell2, _cell2, busy ? VehicleRunState.Busy : VehicleRunState.Ready, busy, LoadState.Empty, false, false, 80, [], 0, 1);
        }

        private async Task StepAsync()
        {
            _clock.Advance(500);
            Car.Step();
            Plc.Publish();
            if (!Off) _gateway!.PostStatus(1, Car.Status());
            if (_cell2 != null) _gateway!.PostStatus(2, Second());
            await _runtime!.PumpAsync();
            await Task.Delay(5);   // 让邮箱、提升机轮询这些后台任务跑一跑
        }

        public async Task Steps(int n) { for (int i = 0; i < n; i++) await StepAsync(); }

        public async Task<bool> Until(Func<bool> done, Action? each = null)
        {
            for (int i = 0; i < 500; i++)
            {
                each?.Invoke();
                if (done()) return true;
                await StepAsync();
            }
            return done();
        }

        /// <summary>现场说明（只在失败时有用）</summary>
        public string Why()
        {
            if (Environment.GetEnvironmentVariable("LIFT_TRACE") != "1") return "";
            lock (Logs) return $"\n    车 {Car.Cell}，PLC [{Plc.Text}]，行 [{string.Join(",", Rows.Select(r => $"{r.Task - LiftChangeRows.GroupBase}:{r.State}"))}]，占梯 {LiftHeld}\n      " + string.Join("\n      ", Logs.TakeLast(40));
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            if (Car.Violation != null) throw new InvalidOperationException("车的动作不安全：" + Car.Violation + Why());
        }
    }

    private sealed class FakeClock : IClock
    {
        private long _ticks = DateTime.UtcNow.Ticks;
        public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
        public void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);
    }

    private sealed class TaskStore : IDeviceTaskStore
    {
        private readonly Dictionary<long, DeviceTask> _rows = [];
        public (HashSet<(long, bool)> Seen, bool Late)? Fail;
        public Task SaveAsync(DeviceTask t)
        {
            lock (_rows)
            {
                bool bad = Fail is { } f && t.Status == DeviceTaskStatus.Sent && f.Seen.Add((t.TaskId, t.WireTaskNo is null));
                if (!bad || Fail!.Value.Late) _rows[t.TaskId] = t;
                return bad ? Task.FromException(new TimeoutException("测试：写指令台账超时")) : Task.CompletedTask;
            }
        }
        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.IsActive).ToList()); }
        public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.OrderByDescending(t => t.TaskId).Take(20).ToList()); }   // 只有一台车、一单一单做
    }

    private sealed class Codec : IVehicleCodec
    {
        public string Protocol => "test";
        public VehicleStatus? Decode(byte[] frame) => null;
        public Task<EncodedCommand> EncodeAsync(int rmsId, VehicleCommand c) => Task.FromResult(new EncodedCommand(JsonSerializer.SerializeToUtf8Bytes(c), []));
        public int NextTaskNo(int previous) => previous % 255 + 1;
    }

    /// <summary>假车：收到一条指令，下一步走完；Hold = 收到但不走，Drop = 没收到。顺带检查进出轿厢时提升机是不是真在这一层</summary>
    internal sealed class CarSim : IVehicleLink
    {
        private readonly object _lock = new();
        private int _seq, _taskNo;
        private VehicleTaskResult _result = VehicleTaskResult.Success;
        public PlcSim Plc = null!;
        public volatile int Cell;
        public volatile bool Hold, Drop, Faulty, Lost;   // Lost = 停偏了，读不到码，报定位异常
        public int Dropped;
        public volatile VehicleCommand? Second;   // 发给第二台车的最近一条指令
        public string? Violation;
        public VehicleCommand? Pending { get; private set; }
        public event Action<int, byte[]>? FrameReceived { add { } remove { } }
        public event Action<int>? Disconnected { add { } remove { } }

        public Task SendAsync(int rmsId, byte[] frame, CancellationToken ct = default)
        {
            var c = JsonSerializer.Deserialize<VehicleCommand>(frame)!;
            if (rmsId == 2) { Second = c; return Task.CompletedTask; }
            lock (_lock)
            {
                if (Drop) { Dropped++; return Task.CompletedTask; }
                if (c.TaskNo == _taskNo) return Task.CompletedTask;   // 重复
                Pending = c; _taskNo = c.TaskNo; _result = VehicleTaskResult.Received;
            }
            return Task.CompletedTask;
        }

        /// <summary>人用遥控开到某格的码上，在车上复位</summary>
        public void ResetAt(int cell) { lock (_lock) { Cell = cell; Pending = null; _taskNo = 0; _result = VehicleTaskResult.Success; Lost = Hold = false; } }

        public void Step()
        {
            lock (_lock)
            {
                if (Pending is not { } c || Hold) return;
                int from = World.LayerOf(Cell), to = World.LayerOf(c.ToCell);
                if (c.Kind == VehicleCommandKind.Move && to != from) Violation = $"行驶跨层 {Cell}→{c.ToCell}";
                if (c.Kind == VehicleCommandKind.Move && c.ToCell % World.W == 0 && !Plc.CanEnter(to)) Violation = $"提升机没在 {to} 层等车就进轿厢";
                if (c.Kind == VehicleCommandKind.Move && Cell % World.W == 0 && !Plc.CanLeave(from)) Violation = $"提升机不在 {from} 层就出轿厢";
                if (c.Kind == VehicleCommandKind.SetPosition && !Plc.CanLeave(to)) Violation = $"提升机没到 {to} 层就设坐标";
                Cell = c.ToCell; Pending = null; _result = VehicleTaskResult.Success;
            }
        }

        public VehicleStatus Status()
        {
            lock (_lock)
                return Lost ? new(++_seq, _taskNo, VehicleTaskResult.Relocate, null, Cell, VehicleRunState.Fault, false, LoadState.Empty, false, false, 80, [], 4, 5)
                    : new(++_seq, _taskNo, _result, Cell, Cell, Faulty ? VehicleRunState.Fault : Pending == null ? VehicleRunState.Ready : VehicleRunState.Busy, Pending != null,
                    LoadState.Empty, false, false, 80, Faulty ? [7] : [], 0, 1);
        }
    }

    /// <summary>假 PLC：记录收到的命令；HoldPickup / HoldSend = 命令收到但还在执行</summary>
    internal sealed class PlcSim
    {
        private readonly object _lock = new();
        private readonly CarSim _car;
        private readonly List<string> _log = [];
        private byte _state;
        private int _no, _layer = 3, _target, _cmd;
        private bool _enter, _exit;
        public readonly FakePlc Io = new(226);
        public volatile bool HoldPickup, HoldSend, Fault;

        public PlcSim(CarSim car)
        {
            _car = car;
            Io.OnWrite = (off, v) =>
            {
                lock (_lock)
                {
                    if (off == 8 && v == 5) _log.Add("写5");
                    else if (off == 9 && v == 6) { _log.Add("写6"); _enter = _exit = false; Io.Db1[8] = Io.Db1[9] = 0; }
                    else if (off == 0 && v == 2 && _state == 2) _state = 0;
                    else if (off == 0 && v == 1)
                    {
                        _cmd = Io.Db1[1]; _no = (Io.Db1[2] << 8) | Io.Db1[3];
                        _target = ((Io.Db1[4] << 24) | (Io.Db1[5] << 16) | (Io.Db1[6] << 8) | Io.Db1[7]) / 10000;
                        _log.Add((_cmd == 2 ? "取车" : "送车") + _no);
                        _state = 1; _enter = _exit = false;
                        if (_cmd == 2 ? !HoldPickup : !HoldSend && Io.Db1[8] == 5) Finish();
                    }
                }
                Publish();
            };
            Publish();
        }

        public string Text { get { lock (_lock) return string.Join(",", _log); } }
        public bool CanEnter(int layer) { lock (_lock) return _layer == layer && _enter; }
        public bool CanLeave(int layer) { lock (_lock) return _layer == layer && _exit; }
        public void ReleasePickup() { HoldPickup = false; lock (_lock) Finish(); Publish(); }
        public void ReleaseSend() { HoldSend = false; lock (_lock) Finish(); Publish(); }
        /// <summary>当作没收到过命令</summary>
        public void Forget() { lock (_lock) { _log.Clear(); _state = 0; _no = 0; _layer = 3; _enter = _exit = false; } Publish(); }
        private void Finish() { _layer = _target; _state = 2; _enter = _cmd == 2; _exit = _cmd == 3; }

        public void Publish()
        {
            lock (_lock)
                Io.SetDb2(Fault ? (byte)150 : _state, _no, _layer, (byte)((_car.Cell % World.W == 0 ? 1 : 0) | (_state != 1 ? 2 : 0) | (_enter ? 4 : 0) | (_exit ? 8 : 0)));
        }
    }

    /// <summary>内存里的 T_DEVICE_TASK：只实现换层台账用到的方法</summary>
    internal sealed class RepoFake : IBackgroundWorkUnit<IInstructionRepository>
    {
        private int _id;
        public readonly List<Row> Rows = [];
        /// <summary>最近删的那组，删时各步的状态（留痕按它记）</summary>
        public string LastDeleted = "";
        public sealed class Row : Instruction { public string Error = ""; }

        private IInstructionRepository Open()
        {
            var p = DispatchProxy.Create<IInstructionRepository, Proxy>();
            ((Proxy)(object)p).Owner = this;
            return p;
        }

        /// <summary>下一次写：提交成了，但回复丢了</summary>
        public bool LoseReply;
        /// <summary>接下来几次建换层行写库报错，没写进</summary>
        public int FailCreate;
        public async Task<T> Execute<T>(Func<IInstructionRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            var result = await work(Open());
            if (LoseReply) { LoseReply = false; throw new TimeoutException("测试：已经提交，回复丢了"); }
            return result;
        }
        public Task Execute(Func<IInstructionRepository, Task> work, bool replayable = false, CancellationToken cancellationToken = default) => work(Open());
        public T ExecuteSync<T>(Func<IInstructionRepository, Task<T>> work, bool replayable = false) => work(Open()).GetAwaiter().GetResult();
        public void ExecuteSync(Func<IInstructionRepository, Task> work, bool replayable = false) => work(Open()).GetAwaiter().GetResult();

        public IReadOnlyList<Row> Snapshot() { lock (Rows) return Rows.ToList(); }

        /// <summary>放进一组还没完成的换层；rows = 只放前几行，older = 比现有的都早</summary>
        public void AddGroup(int pickupNo, int sendNo, int from, int to, int rms = 1, int rows = 4, bool older = false)
        {
            for (int i = 0; i < rows; i++)
                Add(new Instruction
                {
                    Task = LiftChangeRows.GroupBase + pickupNo, Index = i, Type = LiftChangeRows.StepTypes[i], OriginalDevice = "15001", State = InstructionState.Created,
                    Parameters = $"{{\"rms\":{rms},\"lift\":1,\"from\":{from},\"to\":{to}}}", Number = i == 0 ? pickupNo : i == 2 ? sendNo : 0,
                }, older ? i - 100 : null);
        }

        private int Add(Instruction i, int? id = null)
        {
            lock (Rows)
            {
                Rows.Add(new Row { Id = id ?? ++_id, Task = i.Task, Index = i.Index, Type = i.Type, OriginalDevice = i.OriginalDevice, Number = i.Number, State = i.State, Parameters = i.Parameters });
                return _id;
            }
        }

        public class Proxy : DispatchProxy
        {
            internal RepoFake Owner = null!;
            protected override object? Invoke(MethodInfo? m, object?[]? a)
            {
                switch (m!.Name)
                {
                    case nameof(IInstructionRepository.GetInstructions):
                        var filter = ((string property, object value)[])a![0]!;
                        IEnumerable<Instruction> hit = Owner.Snapshot();
                        foreach (var (p, v) in filter) hit = hit.Where(r => Equals(typeof(Instruction).GetProperty(p)!.GetValue(r), v));
                        return Task.FromResult<IEnumerable<Instruction>>(hit.ToList());
                    case nameof(IInstructionRepository.CreateInstruction):
                        if (Owner.FailCreate > 0) { Owner.FailCreate--; return Task.FromException<int>(new TimeoutException("测试：建换层组写库超时")); }
                        return Task.FromResult(Owner.Add((Instruction)a![0]!));
                    case nameof(IInstructionRepository.UpdateState):
                        lock (Owner.Rows)
                        {
                            if (Owner.Rows.FirstOrDefault(r => r.Id == (int)a![0]!) is not { } row || !((InstructionState[])a![2]!).Contains(row.State)) return Task.FromResult(false);
                            row.State = (InstructionState)a[1]!; row.Error = (string?)a[3] ?? "";
                            return Task.FromResult(true);
                        }
                    case nameof(IInstructionRepository.DeleteInstruction):
                        lock (Owner.Rows)
                        {
                            Owner.LastDeleted = string.Join("/", Owner.Rows.Where(r => ((int[])a![0]!).Contains(r.Id)).OrderBy(r => r.Index).Select(r => r.State));
                            Owner.Rows.RemoveAll(r => ((int[])a![0]!).Contains(r.Id));
                        }
                        return Task.CompletedTask;
                    default:
                        throw new NotSupportedException(m.Name);
                }
            }
        }
    }
}
