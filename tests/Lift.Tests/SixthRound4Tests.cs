#nullable enable
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using World = RestartTests.World;

/// <summary>第六轮第 4 轮（换层）的用例，已并进全套；参数 round6-4 单独跑</summary>
static class SixthRound4Tests
{
    public static IEnumerable<Func<Task>> Cases(Action<bool, string> check) => [() => FaultInCabinAsync(check), () => OutAfterRegisterAsync(check), () => CreateFailsAsync(check),
        () => StoppedInCabinAsync(check), () => RideAgainAsync(check), () => StoppedWhileRidingAsync(check), () => LiftStoppedAsync(check), () => WaitHintAsync(check), () => CreateKeepsFailingAsync(check)];

    /// <summary>车乘到目标层，层间线上有别的车，停在轿厢里等；这时短暂报一下故障又好了，或者人停用它又启用</summary>
    private static async Task<World> WaitInCabinAsync(bool stop = false, bool clear = true)
    {
        var w = await World.NewAsync();
        await w.AddSecondAsync(World.G(2, 1), World.G(2, 7));
        await w.SubmitAsync(jobId: "A");
        await w.Until(() => w.Car.Cell == World.G(2, 0));
        await w.Steps(20);
        if (stop) await w.ManualAsync(new ManualCommand.EnterMaintenance(1, "人工停用", "测试")); else w.Car.Faulty = true;
        await w.Steps(4);
        if (stop) await w.ManualAsync(new ManualCommand.ExitMaintenance(1, "测试")); else w.Car.Faulty = false;
        await w.Steps(10);
        w.Go2 = clear;
        return w;
    }

    /// <summary>人停用再启用：和闪故障一样自己恢复，不用登记位置；之后按系统路线开出来，写 6</summary>
    private static async Task StoppedInCabinAsync(Action<bool, string> check)
    {
        await using var w = await WaitInCabinAsync(stop: true);
        await w.Steps(60);
        bool idle = await w.StateAsync() == VehicleState.Idle;
        if (idle) await w.SubmitAsync(jobId: "B");
        bool there = idle && await w.Until(() => w.Arrived);
        check(there && w.Plc.Text == "取车1,写5,送车2,写6", $"停在目标层轿厢里时停用、再启用：自动恢复，派了新路线就自己开出来，写 6（{await w.TextAsync()}）" + w.Why());
    }

    /// <summary>在轿厢里恢复以后，新路线又从这里乘同一台提升机去别的层：上一次的记录收掉，不写 6，接着送</summary>
    private static async Task RideAgainAsync(Action<bool, string> check)
    {
        await using var w = await WaitInCabinAsync(clear: false);
        await w.Until(() => w.StateAsync().Result == VehicleState.Idle);
        await w.SubmitAsync(World.G(1, 5), jobId: "B");
        bool there = await w.Until(() => w.Car.Cell == World.G(1, 5) && w.Rows.Count == 0 && !w.LiftHeld);
        check(there && w.Plc.Text is "取车1,写5,送车2,写5,送车4,写6" or "取车1,写5,送车2,写5,送车3,写6", $"在轿厢里恢复以后，又派它去别的层：不用先出轿厢，接着送，出来只写一次 6（{await w.TextAsync()}）" + w.Why());
    }

    /// <summary>换层途中停用：走完已放行的路，开出来就放掉提升机和走过的格，车还停用着；启用以后接着走到终点</summary>
    private static async Task StoppedWhileRidingAsync(Action<bool, string> check)
    {
        foreach (bool restart in new[] { false, true })
        {
            await using var w = await World.NewAsync();
            w.Plc.HoldSend = true;
            await w.SubmitAsync(jobId: "A");
            await w.Until(() => w.Plc.Text.Contains("送车"));
            await w.ManualAsync(new ManualCommand.EnterMaintenance(1, "人工停用", "测试"));
            w.Plc.ReleaseSend();
            bool released = await w.Until(() => w.Plc.Text.EndsWith("写6") && !w.LiftHeld && w.Rows.Count == 0);
            await w.Steps(4);
            if (restart) { await w.RestartAsync(); await w.Steps(8); }
            var v = await w.CarViewAsync();
            bool behind = v.OccupiedCells.All(c => World.LayerOf(c) == 2) && v.LastConfirmed.CellIdx == w.Car.Cell;
            await w.ManualAsync(new ManualCommand.ExitMaintenance(1, "测试"));
            await w.Steps(20);
            if (w.Car.Cell != World.Goal && await w.StateAsync() == VehicleState.Idle && (await w.CarViewAsync()).PendingGoal is null) await w.SubmitAsync(jobId: "B");
            check(released && behind && v.State == VehicleState.Maintenance && await w.Until(() => w.Arrived),
                $"换层途中停用{(restart ? "，开出来后重启" : "")}：开出来就放掉提升机和走过的格（放了 {released}，当时占着 {string.Join("、", v.OccupiedCells)}，{v.State}），启用后照常走到终点（{await w.TextAsync()}）" + w.Why());
        }
    }

    /// <summary>提升机停用时车正在轿厢里：照常送到、开出来、写 6，重启也一样；以后不再派车去乘，启用了才行</summary>
    private static async Task LiftStoppedAsync(Action<bool, string> check)
    {
        foreach (bool restart in new[] { false, true })
        {
            await using var w = await World.NewAsync();
            w.Plc.HoldSend = true;
            await w.SubmitAsync(jobId: "A");
            await w.Until(() => w.Plc.Text.Contains("送车"));
            await w.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(1), "页面停用提升机"));
            if (restart) { await w.RestartAsync(); await w.Steps(10); }
            w.Plc.ReleaseSend();
            bool there = await w.Until(() => w.Arrived);
            string plc = w.Plc.Text;
            string back = "受理了";
            try { await w.SubmitAsync(World.G(1, 5), jobId: "B"); } catch (InvalidOperationException ex) { back = ex.Message; }
            await w.Steps(40);
            bool stays = w.Car.Cell == World.Goal && w.Plc.Text == plc;
            await w.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(Resource.Lift(1)));
            if (back != "受理了") await w.SubmitAsync(World.G(1, 5), jobId: "C");
            bool again = await w.Until(() => w.Car.Cell == World.G(1, 5) && w.Rows.Count == 0);
            check(there && plc == "取车1,写5,送车2,写6" && stays && again, $"车在轿厢里时停用提升机{(restart ? "、再重启" : "")}：照常开出来写 6（{plc}），停用着不再去乘（{back}），启用后照常乘（到了 {again}）" + w.Why());
        }
    }

    /// <summary>车停着等提升机：视图写明哪台、故障码；不等了就没有</summary>
    private static async Task WaitHintAsync(Action<bool, string> check)
    {
        await using var w = await World.NewAsync();
        w.Plc.HoldPickup = true;
        await w.SubmitAsync(jobId: "A");
        await w.Until(() => w.Plc.Text.Contains("取车"));
        await w.Steps(10);
        var come = w.Executor.LiftWait;
        w.Plc.Fault = true;
        await w.Steps(10);
        var bad = w.Executor.LiftWait;
        w.Plc.Fault = false;
        w.Plc.HoldSend = true;
        w.Plc.ReleasePickup();
        await w.Until(() => w.Plc.Text.Contains("送车"));
        await w.Steps(6);
        var send = w.Executor.LiftWait;
        w.Plc.ReleaseSend();
        check(await w.Until(() => w.Arrived) && come == (1, 0) && bad == (1, 150) && send == (1, 0) && w.Executor.LiftWait is null,
            $"停着等提升机：等它过来 {come}，它报故障 {bad}，等它送到 {send}，做完 {w.Executor.LiftWait?.ToString() ?? "没有了"}" + w.Why());
    }

    /// <summary>建换层指令组一直写不进：满 1 分钟才报故障、结束路线；没满的时候只等着</summary>
    private static async Task CreateKeepsFailingAsync(Action<bool, string> check)
    {
        await using var w = await World.NewAsync();
        w.Repo.FailCreate = int.MaxValue;
        await w.SubmitAsync(jobId: "A");
        await w.Until(() => w.Executor.LiftWait is not null);
        await Task.Delay(1100);   // 重试按真实时间隔 1 秒
        await w.Steps(60);        // 场上时间 30 秒
        await Task.Delay(1100);
        bool early = (await w.AlarmsAsync()).Any(a => a.Level == AlarmLevel.Critical);
        await w.Steps(80);
        await Task.Delay(1200);
        await w.Steps(10);
        var bad = (await w.AlarmsAsync()).FirstOrDefault(a => a.Level == AlarmLevel.Critical);
        check(!early && bad?.Message.Contains("换层指令组建不起来") == true && w.Plc.Text == "", $"建换层指令组一直写不进：30 秒时不报（{(early ? "报了" : "没报")}），满 1 分钟报故障（{bad?.Message ?? "没报"}）" + w.Why());
    }

    private static async Task FaultInCabinAsync(Action<bool, string> check)
    {
        await using var w = await WaitInCabinAsync();
        await w.Steps(600);   // 5 分钟
        check(await w.StateAsync() == VehicleState.Idle, $"停在目标层轿厢里等层间线空出来时，闪了 2 秒故障：好了以后自动恢复，不用人登记位置（5 分钟后 {await w.TextAsync()}）" + w.Why());
    }

    /// <summary>人登记了位置，车按新路线自己开出轿厢、离开层间线：换层正常做完了，要写 6，不然提升机一直锁着</summary>
    private static async Task OutAfterRegisterAsync(Action<bool, string> check)
    {
        await using var w = await WaitInCabinAsync();
        await w.Steps(10);
        if (await w.StateAsync() != VehicleState.Idle) await w.RegisterAsync(w.Car.Cell);
        await w.Steps(20);
        await w.SubmitAsync(jobId: "B");
        bool there = await w.Until(() => w.Arrived);
        check(there && w.Plc.Text == "取车1,写5,送车2,写6", $"在轿厢里恢复以后，车按新路线自己开出来：写 6 放开提升机（{await w.TextAsync()}）" + w.Why());
    }

    /// <summary>建换层指令组写库出错一次：自己重试，不转故障、不报警</summary>
    private static async Task CreateFailsAsync(Action<bool, string> check)
    {
        await using var w = await World.NewAsync();
        w.Repo.FailCreate = 1;
        await w.SubmitAsync(jobId: "A");
        bool there = false;
        for (int i = 0; i < 60 && !there; i++) { await w.Steps(10); await Task.Delay(50); there = w.Arrived; }   // 重试按真实时间隔 1 秒
        var bad = (await w.AlarmsAsync()).FirstOrDefault(a => a.Level == AlarmLevel.Critical);
        check(there && bad is null, $"建换层指令组写库只出错一次：自动重试，换层照常做完，不报警（到了 {there}；{bad?.Message ?? "没有报警"}）" + w.Why());
    }
}
