#nullable enable
using Kean.Domain.Device.Lifts;
using Kean.Domain.Kernel.Enums;
using World = RestartTests.World;

/// <summary>
/// 换层的必守规则：一台提升机一次只做一个换层（残留的任务组也算），车在轿厢里、没有换层记录时系统不发驶出。
/// 真实内核、车辆网关、提升机服务和换层台账，地图同 RestartTests
/// </summary>
static class LiftRuleTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        // 提升机上还有没完成的换层组：别的车的、行不全的、这台车自己以前的，都要等它没了才换层
        foreach (var (what, rms, rows) in new[] { ("别的车残留的一组", 2, 4), ("行不全的一组", 2, 1), ("这台车以前残留的一组", 1, 4) })
            await using (var w = await World.NewAsync())
            {
                w.Repo.AddGroup(900, 901, 1, 3, rms, rows);
                await w.SubmitAsync();
                await w.Steps(150);
                check(w.Rows.Count == rows && w.Plc.Text == "" && w.Car.Cell == World.G(1, 5), $"{what}：不建新组、不叫提升机，车不往梯口走" + w.Why());
                check(w.Executor is { LiftBlocked: 1, LiftId: null }, $"{what}：视图写明在等哪台提升机" + w.Why());
                var told = w.Logs.ToArray().Where(l => l.Contains("还有没完成的换层指令组")).ToList();
                check(told is [var one] && one.Contains($"{LiftChangeRows.GroupBase + 900}") && one.Contains($"车 {rms}"), $"{what}：日志写明是哪一组、哪台车，只记一次" + w.Why());
                lock (w.Repo.Rows) w.Repo.Rows.Clear();   // 人在任务中心删掉
                check(await w.Until(() => w.Arrived) && w.Plc.Text.EndsWith("写6") && w.Executor.LiftBlocked is null, $"{what}：删掉以后自动接着换层做完" + w.Why());
            }

        // 等残留换层组时人工取消（用户 2026-12-26 同意）：车停在口外、没叫过梯的，马上取消，放掉提升机和已放行的格；不是人点的照旧等
        foreach (var (what, rms, rows) in new[] { ("别的车残留的一组", 2, 4), ("行不全的一组", 2, 1), ("这台车以前残留的一组", 1, 4) })
            await using (var w = await World.NewAsync())
            {
                w.Repo.AddGroup(900, 901, 1, 3, rms, rows);
                await w.SubmitAsync(jobId: "A");
                await w.Steps(60);
                bool waiting = w.LiftHeld && w.Executor.LiftBlocked == 1 && (await w.CarViewAsync()).OccupiedCells.Count > 1;
                await w.CancelAsync("A", byHand: false);
                await w.Steps(40);
                check(waiting && w.LiftHeld && (await w.CarViewAsync()).RouteId is not null, $"{what}：不是人点的取消，照旧等，不放提升机" + w.Why());
                await w.CancelAsync("A", byHand: true);
                await w.Until(() => !w.LiftHeld && w.StateAsync().Result == VehicleState.Idle);
                var v = await w.CarViewAsync();
                check(!w.LiftHeld && v is { State: VehicleState.Idle, RouteId: null, ManualRequired: false } && v.OccupiedCells.SequenceEqual([World.G(1, 5)]) && w.Executor.LiftBlocked is null,
                    $"{what}：人点了取消，车空出来，提升机和已放行的格都放掉（占 {string.Join(",", v.OccupiedCells)}，提升机{(w.LiftHeld ? "还占着" : "已放")}）" + w.Why());
                check(w.Rows.Count == rows && w.Plc.Text == "" && w.Car.Cell == World.G(1, 5), $"{what}：取消不动残留的那一组，也不写提升机" + w.Why());
                lock (w.Repo.Rows) w.Repo.Rows.Clear();
                await w.SubmitAsync(jobId: "B");
                check(await w.Until(() => w.Arrived), $"{what}：取消以后这台车照常换层" + w.Why());
            }
        // 取消记下了、还没执行就重启：重启后桥接接着问（业务行是 900），照样取消掉
        await using (var w = await World.NewAsync())
        {
            w.Repo.AddGroup(900, 901, 1, 3, 2, 4);
            await w.SubmitAsync(jobId: "A");
            await w.Steps(60);
            await w.CancelAsync("A", byHand: false);
            await w.RestartAsync();
            await w.Steps(60);
            bool waiting = w.LiftHeld;
            for (int i = 0; i < 100 && (w.LiftHeld || (await w.CarViewAsync()).RouteId is not null); i++) { await w.CancelAsync("A", byHand: true); await w.Steps(1); }
            var v = await w.CarViewAsync();
            check(!w.LiftHeld && v.RouteId is null && v.OccupiedCells.SequenceEqual([World.G(1, 5)]) && w.Plc.Text == "" && w.Rows.Count == 4, $"取消还没执行就重启：重启后照样取消掉，提升机和格都放掉（重启后{(waiting ? "还占着" : "没占")}提升机）" + w.Why());
        }
        // 真进了层间线的规则不变：停在层间线上等残留组的、已经叫了梯在层间线上等的，人点取消也要等它开出来
        await using (var w = await World.NewAsync())
        {
            await w.StopAsync();
            w.Car.Cell = World.G(1, 2);
            w.ForgetKernel();
            await w.StartAsync();
            await w.Steps(8);
            w.Repo.AddGroup(900, 901, 1, 3, 2, 4);
            await w.SubmitAsync(jobId: "A");
            await w.Steps(60);
            await w.CancelAsync("A", byHand: true);
            await w.Steps(40);
            check(w.Executor.LiftBlocked == 1 && w.LiftHeld && w.Car.Cell == World.G(1, 2), "停在层间线上等残留组：人点取消也不放，等它开出来" + w.Why());
        }
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldPickup = true;
            await w.SubmitAsync(jobId: "A");
            check(await w.Until(() => w.Car.Cell == World.G(1, 1)), "已经叫了梯：准备" + w.Why());
            await w.CancelAsync("A", byHand: true);
            await w.Steps(40);
            check(w.LiftHeld && w.Rows.Count == 4 && w.Car.Cell == World.G(1, 1), "已经叫了梯、在层间线上等：人点取消也不放，等它开出来" + w.Why());
            w.Plc.ReleasePickup();
            check(await w.Until(() => !w.LiftHeld && w.Rows.Count == 0 && w.Car.Cell / World.W == 1), "换完层开出来以后才取消，换层记录收干净" + w.Why());
        }

        // 同一台车刚换完又要换、重启后认领自己的旧组：都不会自己挡自己
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync();
            check(await w.Until(() => w.Arrived), "连着换层：第一次做完" + w.Why());
            await w.SubmitAsync(World.G(1, 5), "REQ-2");
            check(await w.Until(() => w.Car.Cell == World.G(1, 5) && w.Rows.Count == 0), "连着换层：马上换回来也做完" + w.Why());
            w.Plc.HoldPickup = true;
            await w.SubmitAsync(requestId: "REQ-3");
            check(await w.Until(() => w.Car.Cell == World.G(1, 1) && w.Rows.Count == 4), "连着换层：第三次，车在层间线等" + w.Why());
            await w.RestartAsync();
            await w.Steps(10);
            w.Plc.ReleasePickup();
            check(await w.Until(() => w.Arrived) && !w.Logs.ToArray().Any(l => l.Contains("还有没完成的换层指令组")), "连着换层、中间重启：都没有自己挡自己" + w.Why());
        }

        // 车坏在轿厢里（用户 2026-12-26 定）：好好的不让删；有故障、断电的让删，只删记录、不写 6，提升机占到车确实出来
        foreach (string how in new[] { "好车", "故障", "断电" })
            await using (var w = await World.NewAsync())
            {
                w.Plc.HoldSend = true;
                await w.SubmitAsync();
                check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), $"轿厢里的{how}：准备" + w.Why());
                if (how == "故障") w.Car.Faulty = true;
                if (how == "断电") w.PowerOff();
                await w.Steps(10);
                var (done, message) = await w.DeleteLiftAsync();
                await w.Steps(20);
                if (how == "好车")
                {
                    check(!done && message.Contains("在提升机轿厢里") && w.Rows.Count == 4, $"轿厢里的好车：不让删换层记录（{message}）" + w.Why());
                    w.Plc.ReleaseSend();
                    check(await w.Until(() => w.Arrived) && w.Plc.Text.EndsWith("写6"), "轿厢里的好车：换层照常做完，写 6" + w.Why());
                    continue;
                }
                check(done && w.LiftHeld && w.Plc.Text == "取车1,写5,送车2", $"轿厢里{how}的车：只删记录、不写 6，提升机继续占着（{message}）" + w.Why());
                if (how == "断电")
                {
                    await w.RegisterAsync(World.G(1, 3));   // 人把车拖出来，登记位置
                    check(await w.Until(() => !w.LiftHeld) && w.Plc.Text == "取车1,写5,送车2", "断电的车拖出来、人登记了位置：放开提升机，不写 6" + w.Why());
                    continue;
                }
                w.Car.Faulty = false;
                await w.Steps(30);
                check(w.LiftHeld, "车好了但还在轿厢里：提升机继续占着" + w.Why());
                w.Car.ResetAt(World.G(1, 3));
                check(await w.Until(() => !w.LiftHeld && w.StateAsync().Result == VehicleState.Idle) && w.Plc.Text == "取车1,写5,送车2", "遥控开出来停稳：放开提升机，不写 6" + w.Why());
                w.Plc.ReleaseSend();
                await w.SubmitAsync(requestId: "REQ-2");
                check(await w.Until(() => w.Arrived) && w.Plc.Text.EndsWith("写6"), "放开以后：再换层照常做完" + w.Why());
            }
        // R9-04 断电的车给不了“命令已作废”的确认：人登记位置就算数。换层记录还在的除外，要先删记录，不能提前放掉提升机
        await using (var w = await World.NewAsync())
        {
            await w.SubmitAsync(World.G(1, 2));
            await w.Until(() => w.Car.Cell != World.G(1, 5));
            bool under = (await w.CarViewAsync()).RouteId is not null;
            w.PowerOff();
            await w.Steps(5);
            await w.RegisterAsync(World.G(1, 6));
            await w.Steps(10);
            var car = await w.CarViewAsync();
            check(under && car.LastConfirmed.CellIdx == World.G(1, 6) && car.RouteId is null && car.OccupiedCells.SequenceEqual([World.G(1, 6)]), $"路上断电、被人推走：登记以后原来占的格都放开（占着 {string.Join("、", car.OccupiedCells)}）" + w.Why());
            w.Car.ResetAt(World.G(1, 6));
            w.Off = false;
            check(await w.Until(() => w.StateAsync().Result == VehicleState.Idle) && (await w.CarViewAsync()).LastConfirmed.CellIdx == World.G(1, 6), "推走的车重新上电：按上报的位置核对，回到空闲" + w.Why());
            await w.SubmitAsync(requestId: "REQ-2");
            check(await w.Until(() => w.Arrived), "推走的车重新上电以后：照常干活" + w.Why());
        }
        foreach (bool cabin in new[] { false, true })
            await using (var w = await World.NewAsync())
            {
                w.Plc.HoldPickup = !cabin;
                w.Plc.HoldSend = true;
                await w.SubmitAsync();
                string where = cabin ? "轿厢里" : "层间线上";
                check(await w.Until(() => cabin ? w.Plc.Text == "取车1,写5,送车2" : w.Car.Cell == World.G(1, 1) && w.Rows.Count == 4), $"{where}断电：准备" + w.Why());
                w.PowerOff();
                await w.Steps(5);
                await w.RegisterAsync(World.G(1, 4));
                await w.Steps(5);
                bool told = (await w.AlarmsAsync()).Any(a => a.Message.Contains("先在任务中心删除这次换层"));
                await w.Steps(30);
                check(told && w.LiftHeld && (await w.CarViewAsync()).LastConfirmed.CellIdx != World.G(1, 4), $"{where}断电、换层记录还在：不让登记，马上写明先删记录，提升机照旧占着" + w.Why());
                var (done, _) = await w.DeleteLiftAsync();
                await w.RegisterAsync(World.G(1, 4));
                check(done && await w.Until(() => !w.LiftHeld) && !w.Plc.Text.Contains("写6"), $"{where}断电：删了记录再登记，放开提升机，不写 6" + w.Why());
            }
        // 车坏在轿厢里，没删记录，人直接用遥控开出来：不写 6，自动删组、放开提升机；报着故障停在层间线上的先不收尾
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldSend = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), "坏车开出来：准备" + w.Why());
            w.Car.Faulty = true;
            await w.Steps(10);
            w.Car.ResetAt(World.G(1, 1));
            await w.Steps(40);
            check(w.LiftHeld && w.Rows.Count == 4, "坏车停在层间线上、还报着故障：先不收尾，提升机占着" + w.Why());
            w.Car.Faulty = false;
            check(await w.Until(() => w.Rows.Count == 0 && !w.LiftHeld) && w.Plc.Text == "取车1,写5,送车2", "坏车好了、停在外面：不写 6，删组、放开提升机" + w.Why());
        }
        // 车在轿厢里，换层记录被人删了：提升机不在这一层，同层移车不能让它开出去；用遥控开出来以后自动恢复
        await using (var w = await World.NewAsync())
        {
            w.Plc.HoldSend = true;
            await w.SubmitAsync();
            check(await w.Until(() => w.Plc.Text == "取车1,写5,送车2"), "轿厢里没有换层记录：准备" + w.Why());
            await w.StopAsync();
            w.ForgetKernel();
            w.Repo.Rows.Clear();
            await w.StartAsync();
            await w.Steps(8);
            await w.SubmitAsync(World.G(1, 5), "REQ-2");
            await w.Steps(40);
            check(w.Car.Cell == World.G(1, 0) && w.Car.Violation is null && w.Logs.ToArray().Any(l => l.Contains("没有换层记录") && l.Contains("遥控")), "轿厢里没有换层记录：不发驶出，写明原因" + w.Why());
            w.Car.ResetAt(World.G(1, 3));
            check(await w.Until(() => w.StateAsync().Result == VehicleState.Idle), "轿厢里没有换层记录：用遥控开出来后自动登记、恢复空闲" + w.Why());
        }
    }
}
