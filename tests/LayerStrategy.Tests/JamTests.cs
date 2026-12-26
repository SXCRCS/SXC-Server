using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>堵车处理碰上库出错、断线、故障、取消、没有路走：不能停在那里没人管，也不能不说原因</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> JamCases(Action<bool, string> check) =>
    [
        () => NoWayBusyAsync(check), () => NoWayBackAsync(check), () => YieldNotSavedAsync(check), () => BlockerFrozenAsync(check), () => PutBackLaterAsync(check),
        () => QueuedBehindFaultAsync(check), () => RevokedBackAsync(check), () => WhoBlocksAsync(check), () => YieldLostAsync(check), () => YieldBrokenAsync(check), () => YieldCancelledAsync(check),
        () => BackNotSavedAsync(check), () => YieldRestartAsync(check), () => CarHintAsync(check), () => MouthAsync(check),
    ];

    /// <summary>头对头：车 1 去层间线里头，车 2 在层间线上等着出来，只能车 1 让。返回时车 1 已经出发</summary>
    private static async Task<Site> HeadOnAsync(IKernelStore? store = null)
    {
        var s = await Site.CreateAsync(Storage, store: store);
        await s.AddAsync(1, At(1, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
        await s.AddAsync(2, Line[1]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
        return s;
    }

    /// <summary>路上有一格封了，没有车挡着，路却算不出来。场上别的车一直在动，也要当场报给派车层，车不乱跑</summary>
    private static async Task NoWayBusyAsync(Action<bool, string> check)
    {
        foreach (bool busy in new[] { false, true })
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(7, 4));
            await s.AddAsync(2, Down[0][4]);
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(At(4, 4), "测试"));
            var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[1][4], requestId: "P");
            int trips = 0, ticks = 0;
            var jams = new List<JamReport>();
            await s.UntilAsync(() => jams.Count > 0, 30, async () =>
            {
                ticks++;
                if (busy && s.Idle(2)) await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, trips++ % 2 == 0 ? Up[1][0] : Down[0][4], requestId: $"T{trips}");
                jams.AddRange((await s.Runtime.TakeJamsAsync()).Where(j => j.Cars.Contains(1)));
            });
            check(res.Queued && jams is [{ Blockers.Count: 0 }, ..] && !s.Visited.Any(x => x.RmsId == 1),
                $"没有车挡、就是没有路，{(busy ? "场上别的车一直在动" : "场上没动静")}：第 {ticks} 拍报给派车层，车不乱跑（报了 {jams.Count} 次，车1 在 {s.Cell(1)}）");
        }
    }

    /// <summary>让完路要回去，路却被封了：一样要报给派车层，不能一直等</summary>
    private static async Task NoWayBackAsync(Action<bool, string> check)
    {
        await using var s = await HeadOnAsync();
        bool away = await s.UntilAsync(() => s.Away(1) && s.Completed(2, "OUT") || s.Away(1) && s.Cell(2) == At(6, 4), 60);
        await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(Line[1], "测试"));   // 车 2 出来了，车 1 还没回去
        await s.UntilAsync(() => s.Completed(2, "OUT") && s.Idle(1), 30);
        await s.Runtime.TakeJamsAsync();
        var jams = new List<JamReport>();
        await s.UntilAsync(() => jams.Count > 0, 40, async () => jams.AddRange((await s.Runtime.TakeJamsAsync()).Where(j => j.Cars.Contains(1))));
        check(away && s.Cell(2) == At(0, 4) && jams.Count > 0, $"让完路、回去的路封了：报给派车层（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，报了 {jams.Count} 次）");
        await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Line[1]));
        check(await s.UntilAsync(() => s.Completed(1, "IN"), 60), $"路放开以后：接着去原终点（车1 在 {s.Cell(1)}）");
    }

    /// <summary>让路的路线正好写不进库：库好了要接着让，场上没有别的动静也一样</summary>
    private static async Task YieldNotSavedAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await HeadOnAsync(port);
        await s.UntilAsync(() => s.Cell(1) == At(5, 4), 20);
        store.NoCommit = true;
        await s.UntilAsync(() => false, 15);
        bool stuck = !s.Completed(1, "IN") && !s.Completed(2, "OUT");
        store.NoCommit = false;
        bool done = await s.UntilAsync(() => s.Completed(1, "IN") && s.Completed(2, "OUT"), 80);
        check(stuck && done, $"两台顶住时，让路的路线写不进库：库好了接着让，两台都走到（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
    }

    /// <summary>挡路的空闲车正好在等库对账，叫不动；对账好了要再叫它让</summary>
    private static async Task BlockerFrozenAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port);
        await s.AddAsync(1, At(1, 4));
        await s.AddAsync(2, At(5, 4));
        store.BrokenCar = 2;
        await s.LoadAsync(2);   // 载货状态写不进：先冻结，等对账
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(8, 4), requestId: "GO");
        await s.UntilAsync(() => false, 20);
        bool stuck = !s.Completed(1, "GO") && s.Cell(2) == At(5, 4);
        store.BrokenCar = 0;
        check(await s.UntilAsync(() => s.Completed(1, "GO"), 60) && stuck, $"挡路的空闲车在等库对账、叫不动：对账好了就叫它让（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
    }

    /// <summary>去取货的路堵死，要放回时库正好读不出指令记录：库好了接着放回，不算进放回次数</summary>
    private static async Task PutBackLaterAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[2][4]]);
        await s.AddAsync(1, At(7, 4));
        var (store, co) = s.StartDispatch(null);
        await s.JobAsync("J1", Down[2][4], Line2[1]);
        await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 10);
        await s.AddAsync(2, At(4, 4));
        s.Break(2);
        s.TasksBroken = true;
        await s.RunAsync(() => false, 15);
        bool held = store.Get("J1")!.Status == JobStatus.Dispatched;
        s.TasksBroken = false;
        await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.New, 10);
        await s.RunAsync(() => false, 3);
        check(held && store.Get("J1")!.Status == JobStatus.New && co.WaitsSnapshot().GetValueOrDefault("J1") is { Code: TaskWait.CarFault, RmsId: 2 }, $"堵死要放回，指令记录读不出来：库好了就放回，提示被车 2 挡住（{store.Get("J1")!.Status}，{co.WaitsSnapshot().GetValueOrDefault("J1")}）");
    }

    /// <summary>后车取完货还在入口排队，前车在通道里故障：后车离开入口去空货位等，提示是哪台车、为什么；前车弄走后自动接着送</summary>
    private static async Task QueuedBehindFaultAsync(Action<bool, string> check)
    {
        int[] lane = Down[0][..4];
        await using var s = await Site.CreateAsync([], through: true, even: true);
        await s.AddAsync(1, Line[1]);
        await s.AddAsync(2, Line2[1]);
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("A", Line[1], lane[1]);
        await s.JobAsync("B", Line2[1], lane[2]);
        await s.RunAsync(() => store.All().Count(j => j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 30);
        await s.PickedUpAsync(1, "A");
        await s.RunAsync(() => s.Cell(1) == lane[1] && s.Idle(1), 60);
        await s.PickedUpAsync(2, "B");   // 前车停在紧挨着的货位上正要放货：后车算不出路，在入口排队
        await s.RunAsync(() => false, 5);
        bool queued = s.Cell(2) == Line2[1] && s.Car(2).PendingGoal == lane[2];
        var by = co.WaitsSnapshot().GetValueOrDefault("B");
        check(queued && by is { Code: TaskWait.Traffic, RmsId: 1 }, $"后车在入口排队等路：提示是哪台车挡着（{by?.Code} 车{by?.RmsId}）");
        s.Break(1);
        await s.RunAsync(() => s.Idle(2) && Storage.Contains(s.Cell(2)), 40);
        var w = co.WaitsSnapshot().GetValueOrDefault("B");
        check(queued && Storage.Contains(s.Cell(2)) && !lane.Contains(s.Cell(2)) && w is { Code: TaskWait.CarFault, RmsId: 1 }, $"后车还在入口排队，前车在通道里故障：后车让开入口，去空货位等，提示原因（车2 在 {s.Cell(2)}，提示 {w?.Code} 车{w?.RmsId}）");
        await s.DroppedAsync(1, "A");
        await s.RegisterAsync(1, Up[0][1]);   // 人处理好，车开走
        check(await s.RunAsync(() => s.Idle(2) && s.Cell(2) == lane[2], 100), $"前车弄走后：后车自动接着送（车2 在 {s.Cell(2)}）");
    }

    /// <summary>让完路停着等，请求撤销了，撤销时库正好写不进：不能再开回原终点</summary>
    private static async Task RevokedBackAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await HeadOnAsync(port);
        await s.UntilAsync(() => s.Away(1) && s.Cell(2) == At(6, 4), 60);
        await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(Line[1], "测试"));   // 先回不去，让它停着等
        await s.UntilAsync(() => s.Completed(2, "OUT") && s.Idle(1), 30);
        int at = s.Cell(1);
        bool waiting = s.Away(1);
        store.BrokenCar = 1;
        await s.Runtime.CancelRequestAsync("IN");
        store.BrokenCar = 0;
        await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Line[1]));
        await s.UntilAsync(() => false, 40);
        bool started = (await s.Runtime.QueryAsync()).Alarms.Any(a => a.Message.Contains("续程到原终点"));
        check(waiting && !started && s.Cell(1) == at && !s.Away(1) && s.Car(1) is { LastEndedRequestId: "IN", LastEndedOutcome: RequestOutcome.Cancelled }, $"让完路等着回去时撤销，库正好写不进：之后照样撤掉，不往原终点开（车1 停在 {at}，现在 {s.Cell(1)}，还要去 {s.Car(1).ContinuationGoal}）");
    }

    /// <summary>断线回来重算路的车：任务上写明是哪台车挡着</summary>
    private static async Task WhoBlocksAsync(Action<bool, string> check)
    {
        // 断线回来、剩下的路要重算，前面停着正在取货的车
        await using (var s = await Site.CreateAsync([Down[0][4]]))
        {
            await s.AddAsync(1, At(7, 4));
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("J1", Down[0][4], Line2[1]);
            await s.RunAsync(() => s.Cell(1) == At(6, 4), 20);
            s.Lose(1);
            await s.AddAsync(2, Down[0][3]);
            await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 2, Down[0][2], jobId: "OTHER", requestId: "O1", claimVersion: 1);
            await s.RunAsync(() => s.Cell(2) == Down[0][2] && s.Idle(2), 10);
            await s.BackAsync(1, s.Cell(1));
            await s.RunAsync(() => false, 20);
            var w = co.WaitsSnapshot().GetValueOrDefault("J1");
            check(store.Get("J1")!.ClaimedBy == 1 && s.Car(1).PendingGoal is not null && w is { Code: TaskWait.Traffic, RmsId: 2 }, $"断线回来、剩下的路算不出来：提示被哪台车挡着（{w?.Code} 车{w?.RmsId}，车1 在 {s.Cell(1)} 路线 {s.Car(1).RouteId} 排队去 {s.Car(1).PendingGoal}）");
        }
    }

    /// <summary>让路途中断线：占着的格不放；连回来先让完，再回原终点，只回一次</summary>
    private static async Task YieldLostAsync(Action<bool, string> check)
    {
        foreach (int seconds in new[] { 3, 60 })
        {
            await using var s = await HeadOnAsync();
            await s.UntilAsync(() => s.Away(1) && !s.Idle(1), 60);
            s.Lose(1);
            int at = s.Cell(1);
            await s.UntilAsync(() => false, seconds);
            bool kept = s.Cell(1) == at && s.Away(1);
            await s.BackAsync(1, at);
            bool done = await s.UntilAsync(() => s.Completed(1, "IN") && s.Completed(2, "OUT"), 120);
            var ends = await s.Runtime.QueryRequestsAsync(["IN", "OUT"]);
            check(kept && done && !s.Away(1), $"让路途中断线 {seconds} 秒再连回来：两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        }
    }

    /// <summary>让路途中故障：被让的车等它，提示原因；故障车没取货的单放回换车做，修好后接别的活</summary>
    private static async Task YieldBrokenAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync(Storage);
        await s.AddAsync(1, At(1, 4));
        var (store, co) = s.StartDispatch(null);
        await store.AddAsync(new JobRecord { JobId = "J1", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, Line[0]), Dropoff = new PoseGoal(1, Down[0][0]), OrderTimeUtc = new DateTime(2026, 12, 21) });
        await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 10);
        await s.AddAsync(2, Line[1]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
        bool away = await s.RunAsync(() => s.Away(1) && !s.Idle(1), 60);
        int at = s.Cell(1);
        s.Break(1);
        await s.RunAsync(() => false, 20);
        bool waits = s.Cell(1) == at && !s.Completed(2, "OUT");
        await s.RegisterAsync(1, Up[0][0]);
        s.ReportIdle = true;
        bool done = await s.RunAsync(() => s.Visited.Contains((2, At(0, 4))) && s.Cell(1) == Line[0], 120);
        check(away && waits && done && !s.Away(1), $"让路途中故障：别的车等它，人处理好以后两台都接着走，原来的单还做（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，J1 {store.Get("J1")!.Status} 车{store.Get("J1")!.ClaimedBy}）");
    }

    /// <summary>让路途中取消、改车：车停在让到的地方，不再回原终点；被让的车照常过去</summary>
    private static async Task YieldCancelledAsync(Action<bool, string> check)
    {
        foreach (bool reassign in new[] { false, true })
        {
            await using var s = await Site.CreateAsync(Storage);
            await s.AddAsync(1, At(1, 4));
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await store.AddAsync(new JobRecord { JobId = "J1", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, Line[0]), Dropoff = new PoseGoal(1, Down[0][0]), OrderTimeUtc = new DateTime(2026, 12, 21) });
            await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 10);
            await s.AddAsync(2, Line[1]);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
            await s.RunAsync(() => s.Away(1) && !s.Idle(1), 60);
            co.DispatchPaused = true;
            await co.CancelJobAsync("J1", 0, reassign, "测试");
            bool done = await s.RunAsync(() => s.Completed(2, "OUT") && s.Idle(1), 60);
            await s.RunAsync(() => false, 10);
            var j = store.Get("J1")!;
            check(done && !s.Away(1) && s.Cell(1) != Line[0] && j.Status == (reassign ? JobStatus.New : JobStatus.Cancelled), $"让路途中{(reassign ? "改车" : "取消")}：不再回原终点，被让的车照常过去（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，J1 {j.Status}）");
        }
    }

    /// <summary>断线回来那一刻库正好写不进：剩下的路照样要重算，不能停在半路没人管</summary>
    private static async Task BackNotSavedAsync(Action<bool, string> check)
    {
        foreach (int broken in new[] { 1, 5 })
        {
            var store = KernelTests.FlakyStore.Create(out var port);
            await using var s = await Site.CreateAsync([], store: port);
            await s.AddAsync(1, At(8, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
            await s.UntilAsync(() => s.Cell(1) == At(6, 4), 20);
            s.Lose(1);
            await s.UntilAsync(() => false, 5);
            store.BrokenCar = 1;
            await s.BackAsync(1, s.Cell(1));
            await s.UntilAsync(() => false, broken);
            store.BrokenCar = 0;
            check(await s.UntilAsync(() => s.Completed(1, "GO"), 60), $"断线回来那一刻库写不进（{broken} 拍）：库好了接着走到终点（车1 在 {s.Cell(1)}，路线 {s.Car(1).RouteId}，排队去 {s.Car(1).PendingGoal}）");
        }
    }

    /// <summary>让路时后端重启：让到一半的，车停稳后按实际位置登记，请求作废由派车重新提交；已经让到位、等着回去的，接着回原终点，只回一次</summary>
    private static async Task YieldRestartAsync(Action<bool, string> check)
    {
        foreach (bool halfway in new[] { true, false })
        {
            await using var s = await HeadOnAsync(new Kean.Domain.Kernel.Runtime.InMemoryKernelStore());
            await s.UntilAsync(() => s.Away(1) && (halfway ? s.Cell(1) != At(7, 4) : s.Cell(2) == At(6, 4)), 60);
            if (!halfway)
            {
                await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(Line[1], "测试"));   // 先回不去，让它停着等
                await s.UntilAsync(() => s.Completed(2, "OUT") && s.Idle(1), 30);
            }
            int at = s.Cell(1);
            bool away = s.Away(1);
            await s.RestartAsync(Storage);
            s.ReportIdle = true;
            if (halfway)
            {
                await s.UntilAsync(() => false, 30);
                bool one = s.Cell(1) == at && !s.Away(1) && s.Car(1) is { State: VehicleState.Idle, PendingGoal: null };
                await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN2");
                await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT2");
                bool done = await s.UntilAsync(() => s.Completed(1, "IN2") && s.Completed(2, "OUT2"), 120);
                check(away && one && done, $"让到一半后端重启：车停在原地变空闲，重新提交后两台照常走到（重启时车1 在 {at}，现在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
            }
            else
            {
                await s.UntilAsync(() => false, 10);
                bool kept = s.Cell(1) == at && s.Away(1);
                await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Line[1]));
                bool done = await s.UntilAsync(() => s.Completed(1, "IN"), 60);
                await s.UntilAsync(() => false, 20);
                check(away && kept && done && s.Cell(1) == Line[0] && s.Car(1) is { ContinuationGoal: null, PendingGoal: null }, $"让完停着等时后端重启：接着回原终点，只回一次（重启时车1 在 {at}，现在 {s.Cell(1)}）");
            }
        }
    }

    /// <summary>没有任务号可写的车（去充电、让位、人工移车）在路上被挡住：写在车上，是哪台车、为什么</summary>
    private static async Task CarHintAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(1, 4));
        await s.AddAsync(2, At(5, 4));
        s.Break(2);
        var (_, co) = s.StartDispatch(null);
        await s.JobAsync("X", Down[2][4], Line[1]);   // 桥接已经读过业务表
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(8, 4), requestId: "HAND");
        await s.RunAsync(() => false, 10);
        var w = co.CarWaitsSnapshot().GetValueOrDefault(1);
        check(w is { Code: TaskWait.CarFault, RmsId: 2 }, $"人工移车被故障车挡住：车上写明是哪台车、为什么（{w?.Code} 车{w?.RmsId}）");
        await s.RegisterAsync(2, Up[0][0]);
        await s.RunAsync(() => s.Completed(1, "HAND"), 40);
        await s.RunAsync(() => false, 2);
        check(!co.CarWaitsSnapshot().ContainsKey(1), $"挡路的车弄走了：接着走，车上的提示跟着消失（车1 在 {s.Cell(1)}）");
    }

    /// <summary>前车坏在通道口外的主轨道上、绕不过去：驮着货的后车提示是哪台车、为什么；坏车弄走后自动接着送</summary>
    private static async Task MouthAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Line[1]);
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("J1", Line[1], Down[0][4]);
        await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
        await s.AddAsync(2, At(1, 4));
        s.Break(2);
        await s.PickedUpAsync(1, "J1");
        bool away = await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 40);
        int at = s.Cell(1);
        s.Visited.Clear();
        await s.RunAsync(() => false, 40);
        var w = co.WaitsSnapshot().GetValueOrDefault("J1");
        check(w is { Code: TaskWait.CarFault, RmsId: 2 } && store.Get("J1") is { Status: JobStatus.PickedUp, ClaimedBy: 1 }, $"前车坏在通道口外的主轨道上：任务上提示是哪台车、为什么，货和车不解绑（车1 停在 {s.Cell(1)}，提示 {w?.Code} 车{w?.RmsId}）");
        check(away && s.Cell(1) == at && s.Visited.Count == 0, $"后车让开入口去空货位等，40 拍没有来回跑（车1 在 {s.Cell(1)}，走了 {s.Visited.Count} 格）");
        await s.RegisterAsync(2, Up[0][0]);
        check(await s.RunAsync(() => s.Idle(1) && s.Cell(1) == Down[0][4], 60), $"坏车弄走后：自动接着送（车1 在 {s.Cell(1)}）");
    }
}
