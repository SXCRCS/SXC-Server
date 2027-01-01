using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>第六轮第 2 轮（算路、放行）的用例，参数 round6-2 单独跑</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> Round62Cases(Action<bool, string> check) =>
    [
        () => TwoLinesAsync(check), () => QuarantineUnderCarAsync(check), () => CancelWhilePlanningAsync(check), () => OverlapStopsTwoAsync(check), () => OverlapNotWaitedForAsync(check), () => UnseenCarAsync(check),
        () => ResendWhilePlanningAsync(check), () => CloseWhilePlanningAsync(check), () => CrossTickAsync(check), () => SlowPlanAsync(check), () => QueuedGoesOnAsync(check),
    ];

    /// <summary>车停着的格被人工隔离：车开得出来，出来以后谁也不能再进；派车也选得到它</summary>
    private static async Task QuarantineUnderCarAsync(Action<bool, string> check)
    {
        foreach (var (name, at) in new[] { ("轨道", At(8, 4)), ("货位", Down[0][0]) })
        {
            await using (var s = await Site.CreateAsync([]))
            {
                await s.AddAsync(1, at);
                await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(at, "测试"));
                var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[1][0], requestId: "GO");
                bool left = await s.UntilAsync(() => s.Completed(1, "GO"), 60);
                s.Visited.Clear();
                await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, at, requestId: "BACK");
                await s.UntilAsync(() => false, 30);
                check(left && !s.Visited.Contains((1, at)), $"{name}：车脚下的格被隔离，车能开走（{res.Message}），走了以后不能再开进去");
            }
            await using (var s = await Site.CreateAsync([]))
            {
                await s.AddAsync(1, at);
                await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(at, "测试"));
                var free = await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(at));
                bool open = !(await s.Runtime.QueryAsync()).Leases.Any(l => l.Status == LeaseStatus.Quarantined);
                check(free.Accepted && open, $"{name}：格上停着车，人也能解除隔离（{free.Message}）");
            }
            await using (var s = await Site.CreateAsync([]))
            {
                await s.AddAsync(1, at);
                s.ReportIdle = true;
                var (store, _) = s.StartDispatch(null);
                await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(at, "测试"));
                await s.JobAsync("J", Line[1], Down[1][4]);
                bool given = await s.RunAsync(() => store.Get("J")!.ClaimedBy == 1 && s.Cell(1) != at, 60);
                check(given, $"{name}：停在隔离格里的空闲车，照样派得到单、开得出来（单子 {store.Get("J")!.Status}，车在 {s.Cell(1)}）");
            }
        }
    }

    /// <summary>只做一次，在后台算路时做：前一次调用是内核循环里取依据时的，不算</summary>
    private static Action Once(Action act) { int n = 0; return () => { if (Interlocked.Increment(ref n) == 3) act(); }; }

    /// <summary>正在算路时人点了取消路线：算完不能再开出去</summary>
    private static async Task CancelWhilePlanningAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4), "bad");
        ManualResult? cancel = null;
        s.Planning = Once(() => cancel = s.Runtime.StartManualAsync(new ManualCommand.CancelRoute(1)).GetAwaiter().GetResult());
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => false, 20);
        check(s.Cell(1) == At(8, 4), $"算路时人点了取消路线（回“{cancel?.Message}”）：车不开出去（提交 {(res.Accepted ? "接下了" : "没接")}，车在 {s.Cell(1)}）");
    }

    /// <summary>正在算路时认领被关掉（解绑、取消作业）：算完作废，车不动</summary>
    private static async Task CloseWhilePlanningAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([], store: new InMemoryKernelStore());
        await s.AddAsync(1, At(8, 4), "bad");
        s.Planning = Once(() => s.Runtime.CloseClaimAsync("J", 1).GetAwaiter().GetResult());
        var res = await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J", requestId: "J-1", claimVersion: 1);
        await s.UntilAsync(() => false, 10);
        var st = (await s.Runtime.QueryRequestsAsync(["J-1"]))["J-1"];
        bool closed = await s.Runtime.CloseClaimAsync("J", 1);
        check(!res.Accepted && !res.Queued && s.Cell(1) == At(8, 4) && st.Outcome == RequestOutcome.Cancelled && closed, $"算路时认领关掉：结果作废、车不动，请求按已取消结束，认领关得掉（{res.Message}）");
        var again = await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J", requestId: "J-1", claimVersion: 1);
        check(!again.Accepted && !again.Queued, $"结束了的请求同号再来：拒绝，不会又开出去（{again.Message}）");
    }

    /// <summary>同一请求重发：算路途中、执行中、完成后，都只有一条路线</summary>
    private static async Task ResendWhilePlanningAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4), "bad");
        Task<MoveResult> Send(string hash = "A", int? goal = null) => s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, hash, Segment: 1), 1, goal ?? Down[0][4], jobId: "J", requestId: "J-1", claimVersion: 1);
        MoveResult? mid = null;
        s.Planning = Once(() => mid = Send().GetAwaiter().GetResult());
        var first = await Send();
        string? route = await s.RouteAsync(1);
        var running = await Send();
        var other = await Send("B");
        bool same = await s.RouteAsync(1) == route;
        bool done = await s.UntilAsync(() => s.Completed(1, "J-1"), 60);
        var after = await Send();
        check(first.Accepted && mid is { Outcome: CommitOutcome.InProgress } && running.Accepted && !other.Accepted && same && done && after is { Accepted: true, RouteId: null } && s.Idle(1),
            $"同一请求重发：算路途中回“还没结论”，执行中、完成后回原结果，内容变了的拒绝，路线始终一条（{mid?.Outcome}，{other.Message}）");
    }

    /// <summary>算路刚好跨过一拍：在内核里按现状重算一次，照样走得成</summary>
    private static async Task CrossTickAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4), "bad");
        s.Planning = Once(s.NextTick);
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        check(res is { Accepted: true, Outcome: CommitOutcome.Committed } && await s.UntilAsync(() => s.Completed(1, "GO"), 60), $"算路跨了一拍：重算一次就走成（{res.Message}）");
    }

    /// <summary>每次算路都超过一拍（1 秒）：一直排队、走不了，算得快了自己接着走。压测里算一次最长 73 毫秒，碰不到，只记事实</summary>
    private static async Task SlowPlanAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4), "bad");
        int calls = 0;
        s.Planning = () => { if (Interlocked.Increment(ref calls) % 20 == 0) s.NextTick(); };   // 算一条路要调几百次
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        for (int i = 0; i < 30; i++) { s.NextTick(); await s.Runtime.PumpAsync(); }
        bool moved = await s.RouteAsync(1) is not null;
        s.Planning = null;
        bool back = await s.UntilAsync(() => s.Completed(1, "GO"), 60);
        check(res.Queued && !moved && back, "【事实】每次算路都超过 1 秒：一直排着走不了；算得快了自己接着走，单子不丢");
    }

    /// <summary>目标被占着先排队，占的车走了自己接着走</summary>
    private static async Task QueuedGoesOnAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.PlanAsync([], [], pinned: [2]);
        await s.AddAsync(1, At(8, 4));
        await s.AddAsync(2, Down[0][4]);
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => false, 30);
        bool waits = res.Queued && s.Cell(1) == At(8, 4);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[2][4], requestId: "OUT");
        check(waits && await s.UntilAsync(() => s.Completed(1, "GO") && s.Completed(2, "OUT"), 100), $"终点有车先排队，那台走了自己接着走（{res.Message}）");
    }

    /// <summary>新连上来的车报的格，已经放行给别的车：只停这两台，别的车照常走、绕开它们；分开后自己恢复</summary>
    private static async Task OverlapStopsTwoAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(0, 4));
        await s.AddAsync(3, Down[3][4]);
        s.ReportIdle = true;
        var (store, co) = s.StartDispatch(null);
        co.DispatchPaused = true;
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(4, 4), requestId: "A");
        s.Hold.Add(1);   // 已放行到终点，前面顶着车，走不动
        await s.RunAsync(() => false, 2);
        int granted = s.Car(1).GrantedStep;
        await s.AddAsync(2, At(2, 4));
        await s.JobAsync("J", Line[1], Down[3][4]);
        await s.RunAsync(() => false, 2);
        async Task<List<Alarm>> Told() => (await s.Runtime.QueryAsync()).Alarms.Where(a => a.Kind == AlarmKind.InvariantViolated).ToList();
        var told = await Told();
        check(told is [{ Level: AlarmLevel.Critical } one] && one.Message.Contains("车1 ") && one.Message.Contains("车2 ") && one.Message.Contains($"Cell{At(2, 4)}"), $"两台车占了同一格：严重报警一条，写明哪两台、哪一格（{string.Join("；", told.Select(a => a.Message))}）");
        var hints = co.CarWaitsSnapshot();
        check(hints.GetValueOrDefault(1) is { Code: TaskWait.Overlap, RmsId: 2 } w1 && w1.Cell == At(2, 4) && hints.GetValueOrDefault(2) is { Code: TaskWait.Overlap, RmsId: 1 }, $"两台车上都提示和谁占了同一格（{hints.GetValueOrDefault(1)?.Code}、{hints.GetValueOrDefault(2)?.Code}）");

        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, At(8, 4), requestId: "C");
        bool far = await s.RunAsync(() => s.Completed(3, "C"), 60);
        check(far, $"离得远的第三台照常走（车 3 在 {s.Cell(3)}）");
        var move = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[1][4], requestId: "B");
        co.DispatchPaused = false;
        await s.RunAsync(() => store.Get("J")!.ClaimedBy is not null, 20);   // 车 1、2 离起点也通，但只能给车 3
        check(move.Queued && s.Cell(2) == At(2, 4) && s.Car(1).GrantedStep == granted && store.Get("J")!.ClaimedBy == 3, $"占着同一格的两台：不放行、不派单，移车先排队（{move.Message}；单子给了车 {store.Get("J")!.ClaimedBy}）");

        co.DispatchPaused = true;
        await s.RegisterAsync(2, Up[0][0]);   // 人核对后登记到真正的位置
        s.Hold.Remove(1);
        bool go = await s.RunAsync(() => s.Completed(1, "A"), 60);
        told = await Told();
        check(go && s.Car(1).Overlap is null && s.Car(2).Overlap is null && told is [_, { Level: AlarmLevel.Info }] && !co.CarWaitsSnapshot().ContainsKey(1), $"分开后自己恢复：车 1 接着走完，报警复位，提示消失（车 1 在 {s.Cell(1)}；{told[^1].Message}）");
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[1][4], requestId: "B2");
        check(await s.RunAsync(() => s.Completed(2, "B2"), 60), $"车 2 也接着能走（在 {s.Cell(2)}）");
    }

    /// <summary>停住的车计划上排在前面、还没走到的格：后面的车不用等它先过</summary>
    private static async Task OverlapNotWaitedForAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Up[0][0]);
        await s.AddAsync(3, At(8, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[3][4], requestId: "A");
        s.Hold.Add(1);
        await s.UntilAsync(() => false, 1);
        var route = (await s.Runtime.QueryAsync()).Routes.Single(r => r.RmsId == 1).Route;
        int granted = s.Car(1).GrantedStep;
        bool ahead = route.Poses.Skip(granted + 1).Any(p => p.CellIdx == At(5, 4));   // 路口还没放行给车 1
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, Line2[0], requestId: "C");
        await s.AddAsync(2, Up[0][1]);   // 占在放行给车 1 的格上
        bool done = await s.UntilAsync(() => s.Completed(3, "C"), 60);
        check(ahead && s.Car(1).Overlap is { RmsId: 2 } && s.Car(1).GrantedStep == granted && done, $"停住的车计划先过路口：后面的车不等它，照样走完（车 3 在 {s.Cell(3)}，车 1 放行到第 {granted} 步没变{(ahead ? "" : "，场景没摆好")}）");
    }

    /// <summary>R9-01：车 2 停在路上、一直没上报。程序照样放车 1 过去；人先隔离那一格能挡住</summary>
    private static async Task UnseenCarAsync(Action<bool, string> check)
    {
        int parked = At(4, 4);
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(8, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
            await s.UntilAsync(() => s.Completed(1, "GO"), 60);
            check(s.Visited.Contains((1, parked)), "【事实】没上报过的车停在路上：程序看不见，照样放别的车开过那一格");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(8, 4));
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(parked, "车 2 停在这里，没连上"));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
            await s.UntilAsync(() => false, 20);
            bool kept = !s.Visited.Contains((1, parked));
            await s.AddAsync(2, parked);   // 车 2 连上来了
            var free = await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(parked));
            check(kept, "【事实】人先把那一格隔离：别的车不会开过去");
            check(free.Accepted, $"那台车连上来以后，解除得了隔离（{free.Message}）");
        }
    }

    /// <summary>
    /// 两条层间线挨着，中间没有能停的格。车 1 在一条线里，要去另一条线；那条线里的车 2 刚做完，要出来。
    /// 车 1 等车 2 走，车 2 算路时又让着车 1 的计划：两台都在层间线里，堵车处理也不许动它们
    /// </summary>
    private static async Task TwoLinesAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        static MoveAdmission Work() => new(MoveAuthority.Business, Segment: 1, Service: true);
        await s.AddAsync(1, At(6, 4));
        await s.AddAsync(2, At(3, 4));
        // 车 1 停在自己的线里；车 2 正开往另一条线的里格时，车 1 接到去那条线外格的活（路线排在车 2 后面）
        await s.Runtime.SubmitMoveAsync(Work(), 1, Line[1], jobId: "A", requestId: "A-1", claimVersion: 1);
        await s.UntilAsync(() => s.Completed(1, "A-1"), 60);
        await s.Runtime.SubmitMoveAsync(Work(), 2, Line2[0], jobId: "B", requestId: "B-1", claimVersion: 1);
        await s.Runtime.CloseClaimAsync("A", 1);
        await s.Runtime.SubmitMoveAsync(Work(), 1, Line2[1], jobId: "C", requestId: "C-1", claimVersion: 1);
        await s.UntilAsync(() => s.Completed(2, "B-1"), 60);
        bool inside = s.Cell(1) == Line[1] && s.Cell(2) == Line2[0];
        await s.Runtime.CloseClaimAsync("B", 1);
        var res = await s.Runtime.SubmitMoveAsync(Work(), 2, Down[0][4], jobId: "D", requestId: "D-1", claimVersion: 1);
        bool done = await s.UntilAsync(() => s.Completed(1, "C-1") && s.Completed(2, "D-1"), 600);
        check(inside && done, $"两条层间线里的车，一台要去另一台那条线：另一台先出来，都走得成（开头 {(inside ? "都在线里" : "没摆好")}；车 2 {res.Message}；600 拍后车 1 在 {s.Cell(1)} 等车{s.Car(1).HoldBlocker?.BlockedByRmsId}，车 2 在 {s.Cell(2)}）");
    }
}
