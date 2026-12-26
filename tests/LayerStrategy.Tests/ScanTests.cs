using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>格码漏扫、误读，车短暂离线：不误判、不误报，自己接着做；真有问题的照样报</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> ScanCases(Action<bool, string> check) =>
    [
        () => MovingNoCodeAsync(check), () => MisreadAsync(check), () => ReallyOutAsync(check), () => OutOnOtherCarAsync(check), () => LostBrieflyAsync(check), () => LostLongAsync(check),
    ];

    /// <summary>车在走、连着几格没扫到码：不算停滞，后车不绕路、单子不放回；一直没有新格码的，30 秒后照样算；车没在走的，还按原来的时间算</summary>
    private static async Task MovingNoCodeAsync(Action<bool, string> check)
    {
        foreach (bool moving in new[] { true, false })
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(8, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
            await s.UntilAsync(() => s.Cell(1) == At(7, 4), 10);
            s.Hold.Add(1);   // 不再报新格
            int at = -1, tick = 0;
            async Task Look() { tick++; if (at < 0 && s.Car(1).Stalled) at = tick; if (moving) s.Moving(1, true); await Task.CompletedTask; }
            await s.UntilAsync(() => at > 0, 60, Look);
            check(moving ? at is > 25 and < 40 : at is > 3 and < 12, $"有路可走、一直没有新格码，车{(moving ? "报自己在走" : "没在走")}：第 {at} 秒才算停滞");
            if (moving)
            {
                s.Hold.Remove(1);
                check(await s.UntilAsync(() => s.Completed(1, "GO"), 60, () => { s.Moving(1, true); return Task.CompletedTask; }) && !s.Car(1).Stalled, $"又扫到码：停滞自动消除，接着走到（车1 在 {s.Cell(1)}）");
            }
        }
        // 没动被算成停滞，后来又动起来、只是还没扫到码：当场消除
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(8, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
            await s.UntilAsync(() => s.Cell(1) == At(7, 4), 10);
            s.Hold.Add(1);
            bool stalled = await s.UntilAsync(() => s.Car(1).Stalled, 20);
            s.Moving(1, true);
            await s.UntilAsync(() => false, 1);
            check(stalled && !s.Car(1).Stalled, "停滞以后车又动起来、还没扫到码：停滞当场消除");
        }
    }

    /// <summary>路上误读，错码报一次、连着报几次都一样：不转故障，先占着误读的格、不放行；又读对了就放开，接着走到</summary>
    private static async Task MisreadAsync(Action<bool, string> check)
    {
        foreach (int times in new[] { 1, 3, 20 })   // 错码连着报几秒才又读到对的
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(8, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
            await s.UntilAsync(() => s.Cell(1) == At(6, 4), 20);
            int wrong = Down[2][2], granted = s.Car(1).GrantedStep;
            s.Hold.Add(1);
            for (int i = 0; i < times; i++) { s.Read(1, wrong); await s.UntilAsync(() => false, 1); }
            var v = s.Car(1);
            bool guarded = v.State == VehicleState.Working && v.GrantedStep == granted && v.OffRouteCell == wrong && v.OccupiedCells.Contains(wrong);
            s.Hold.Remove(1);
            bool done = await s.UntilAsync(() => s.Completed(1, "GO"), 60);
            int bad = (await s.AlarmsAsync(1, AlarmLevel.Critical)).Count + (await s.AlarmsAsync(1, AlarmLevel.Warning)).Count;
            check(guarded && done && bad == 0 && s.Car(1).OffRouteCell is null && !s.Car(1).OccupiedCells.Contains(wrong), $"误读，错码连着报 {times} 秒：不转故障、不报警，先占着误读的格、不放行，又读对了接着走到（车1 在 {s.Cell(1)}，报警 {bad} 条）");
        }
    }

    /// <summary>车真的开到了路线外面：不转故障、不报警，车上提示报的是哪一格；读到的格都占住；停稳后按它报的格登记，接着能派</summary>
    private static async Task ReallyOutAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4));
        var (_, co) = s.StartDispatch(null);
        co.DispatchPaused = true;
        await s.JobAsync("X", Down[0][4], Line[1]);   // 桥接已经读过业务表，才写提示
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
        await s.RunAsync(() => s.Cell(1) == At(6, 4), 20);
        s.Hold.Add(1);
        int granted = s.Car(1).GrantedStep;
        s.Read(1, Down[2][2]);
        await s.RunAsync(() => false, 2);
        s.Read(1, Down[2][3]);
        await s.RunAsync(() => false, 10);
        var v = s.Car(1);
        var hint = co.CarWaitsSnapshot().GetValueOrDefault(1);
        check(v.State == VehicleState.Working && v.GrantedStep == granted && new[] { At(6, 4), Down[2][2], Down[2][3] }.All(v.OccupiedCells.Contains) && hint is { Code: TaskWait.OffRoute, RmsId: null } && hint.Cell == Down[2][3],
            $"真的开到路线外面：不转故障、不放行，原来的格和读到的格都占住，车上提示 {hint?.Code} {hint?.Cell}");
        s.Hold.Remove(1);
        s.Stopped(1, Down[2][3]);
        await s.RunAsync(() => false, 1);
        s.Read(1, Down[2][3]);
        await s.RunAsync(() => false, 2);
        int bad = (await s.AlarmsAsync(1, AlarmLevel.Critical)).Count + (await s.AlarmsAsync(1, AlarmLevel.Warning)).Count;
        check(s.Idle(1) && s.Cell(1) == Down[2][3] && s.Car(1).OccupiedCells.SequenceEqual([Down[2][3]]) && bad == 0 && !co.CarWaitsSnapshot().ContainsKey(1), $"停稳后按车报的格登记：别的格都放开，提示消失，没有报警（车1 在 {s.Cell(1)}，占 {string.Join(",", s.Car(1).OccupiedCells)}，报警 {bad} 条）");
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "AGAIN");
        check(await s.RunAsync(() => s.Completed(1, "AGAIN"), 60), $"登记以后接着能走（车1 在 {s.Cell(1)}）");
    }

    /// <summary>报的那一格停着别的车：不登记、不报警，车上提示是哪台车，过路的车不等它；那台车开走了就登记</summary>
    private static async Task OutOnOtherCarAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4));
        await s.AddAsync(2, Down[2][0]);
        var (_, co) = s.StartDispatch(null);
        co.DispatchPaused = true;
        await s.JobAsync("X", Down[0][4], Line[1]);   // 桥接已经读过业务表，才写提示
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
        await s.RunAsync(() => s.Cell(1) == At(6, 4), 20);
        s.Hold.Add(1);
        s.Read(1, Down[2][0]);
        for (int i = 0; i < 5; i++) { s.Stopped(1, Down[2][0]); await s.RunAsync(() => false, 1); }
        var hint = co.CarWaitsSnapshot().GetValueOrDefault(1);
        var v = s.Car(1);
        int bad = (await s.AlarmsAsync(1, AlarmLevel.Critical)).Count + (await s.AlarmsAsync(1, AlarmLevel.Warning)).Count;
        check(v.State == VehicleState.Working && v.Stalled && v.LastConfirmed.CellIdx == At(6, 4) && hint is { Code: TaskWait.OffRouteTaken, RmsId: 2 } && s.Cell(2) == Down[2][0] && bad == 0, $"报的格停着车 2：不登记、不报警，提示 {hint?.Code} 车{hint?.RmsId}（报警 {bad} 条）");
        await s.RegisterAsync(2, Up[2][0]);
        s.Hold.Remove(1);
        s.Stopped(1, Down[2][0]);
        await s.RunAsync(() => false, 1);
        s.Read(1, Down[2][0]);
        await s.RunAsync(() => false, 2);
        check(s.Idle(1) && s.Cell(1) == Down[2][0], $"车 2 挪走以后：按车报的格登记（车1 在 {s.Cell(1)}）");
    }

    /// <summary>离线几十秒又连回来：任务上当场提示，但不报警；连回来接着跑完</summary>
    private static async Task LostBrieflyAsync(Action<bool, string> check)
    {
        foreach (int seconds in new[] { 5, 170 })
        {
            await using var s = await Site.CreateAsync([Down[0][4]]);
            await s.AddAsync(1, At(7, 4));
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("J1", Down[0][4], Line2[1]);
            await s.RunAsync(() => s.Cell(1) == At(6, 4), 20);
            await s.AddAsync(2, At(8, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "BEHIND");   // 后车被它挡住
            s.Lose(1);
            await s.RunAsync(() => false, seconds);
            var hint = co.CarWaitsSnapshot().GetValueOrDefault(2);
            int told = (await s.AlarmsAsync(1, AlarmLevel.Warning)).Count + s.Alarms(co, "请人工处理");
            await s.BackAsync(1, s.Cell(1));
            bool done = await s.RunAsync(() => s.Cell(1) == Down[0][4] && s.Idle(1), 60);
            check(told == 0 && done && store.Get("J1")!.ClaimedBy == 1 && (seconds < 10 || hint is { Code: TaskWait.CarOffline, RmsId: 1 }), $"离线 {seconds} 秒又连回来：没有报警（{told} 条），被挡的车上提示 {hint?.Code} 车{hint?.RmsId}，连回来接着去取货（车1 在 {s.Cell(1)}）");
        }
    }

    /// <summary>离线满 3 分钟：失联报一条、挡住任务报一条，之后不重复；连回来又断，重新计 3 分钟</summary>
    private static async Task LostLongAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[0][4]], config: new KernelConfig(OfflineMaintenanceTicks: 0));   // 同现场：离线不转维护
        await s.AddAsync(1, At(6, 4));
        await s.AddAsync(2, Down[0][1]);
        var (store, co) = s.StartDispatch(null);
        s.Lose(2);
        await s.JobAsync("J1", Down[0][4], Line[1]);
        async Task<(int Lost, int Blocking)> Told() => ((await s.AlarmsAsync(2, AlarmLevel.Warning)).Count(a => a.Kind == AlarmKind.VehicleOffline), s.Alarms(co, "车 2（离线）挡住任务 J1"));
        await s.RunAsync(() => false, 178);
        var before = await Told();
        await s.RunAsync(() => false, 5);
        var after = await Told();
        await s.RunAsync(() => false, 200);
        var later = await Told();
        check(before == (0, 0) && after == (1, 1) && later == (1, 1), $"离线满 3 分钟才报警：不到 3 分钟 {before}，刚满 {after}，再过 200 秒不重复 {later}（失联, 挡住任务）");
        await s.BackAsync(2, Down[0][1]);
        await s.RunAsync(() => false, 5);
        s.Lose(2);
        await s.RunAsync(() => false, 100);
        var again = await Told();
        await s.RunAsync(() => false, 90);
        check(again.Lost == 1 && (await Told()).Lost == 2, $"连回来又断：重新计 3 分钟（100 秒时 {again}，190 秒时 {await Told()}）");
    }
}
