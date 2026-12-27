using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>一台车、一张单出错，别的车照走、别的单照派；没有路的驮货车不堵在入口</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> IsolationCases(Action<bool, string> check) =>
    [
        () => OneCarStoreAsync(check), () => OneCarThrowsAsync(check), () => OneCarHangsAsync(check), () => UnknownNotSavedAsync(check), () => OneOrderAsync(check),
        () => ClosingLostAsync(check), () => LoadedNoWayAsync(check), () => KernelTests.LiftDisabledAsync(check), () => CrashMidWriteAsync(check),
    ];

    /// <summary>逐个写库接口试：只有车 1（正要给车 2 让路）写不进，车 3 一直来回跑，一拍也不能停；库好了车 1、车 2 都走到</summary>
    private static async Task OneCarStoreAsync(Action<bool, string> check)
    {
        string[] writes = [nameof(IKernelStore.SaveVehicleAsync), "全部"];
        foreach (string write in writes)
            foreach (bool badDispatch in new[] { false, true })
                foreach (int from in new[] { 0, 4, 8 })
                {
                    var store = KernelTests.FlakyStore.Create(out var port);
                    await using var s = await HeadOnAsync(port);
                    await s.AddAsync(3, Down[3][4]);
                    int tick = 0, trips = 0, still = 0, worst = 0, last = -1;
                    async Task Third()
                    {
                        tick++;
                        bool bad = tick >= from && tick < from + 25;
                        store.Fault = bad ? (m, car) => car == 1 && (write == "全部" || m == write) ? Task.FromException(new TimeoutException("测试：库写不进")) : null : null;
                        s.BadDispatch = bad && badDispatch ? 1 : 0;
                        if (s.Idle(3)) await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, trips++ % 2 == 0 ? Down[3][1] : Down[3][4], requestId: $"T{trips}");
                        still = s.Cell(3) == last ? still + 1 : 0;
                        last = s.Cell(3);
                        worst = Math.Max(worst, still);
                    }
                    await s.UntilAsync(() => tick >= from + 25, 60, Third);
                    int during = trips;
                    bool done = await s.UntilAsync(() => s.Completed(1, "IN") && s.Completed(2, "OUT"), 200, Third);
                    check(worst <= 3 && during >= 4 && done, $"只有车 1 {write} 写不进{(badDispatch ? "、下发也出错" : "")}（第 {from} 拍起 25 拍）：车 3 照跑（{during} 趟，最久 {worst} 拍没动），库好了车 1、车 2 都走到");
                }
    }

    /// <summary>车 1 停在半路，每拍检查它都抛错：排在后面的“重试排队”照做，车 3 等的路一通就走；车 1 连续出错满 1 分钟报警一次</summary>
    private static async Task OneCarThrowsAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4), "bad");
        await s.AddAsync(3, Down[1][4]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(4, 4), requestId: "GO");
        await s.UntilAsync(() => s.Cell(1) == At(7, 4), 10);
        s.Hold.Add(1);   // 有放行的格没走完，每拍都要检查它停没停滞
        await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(Down[1][2], "测试"));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, Down[1][0], requestId: "OUT");
        await s.UntilAsync(() => false, 2);
        s.ModelBroken = true;
        await s.UntilAsync(() => false, 3);
        await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Down[1][2]));
        int ticks = 0;
        bool went = await s.UntilAsync(() => s.Completed(3, "OUT"), 40, () => { ticks++; return Task.CompletedTask; });
        await s.UntilAsync(() => false, 90);
        var told = (await s.Runtime.QueryAsync()).Alarms.Where(a => a.Level == AlarmLevel.Warning && a.Message.Contains("一直出错")).ToList();
        s.ModelBroken = false;
        s.Hold.Remove(1);
        bool back = await s.UntilAsync(() => s.Completed(1, "GO"), 60);
        check(went && s.PumpErrors == 0 && told is [{ RmsId: 1 }] && back, $"每拍检查车 1 都抛错：车 3 等的路一通，{ticks} 拍就走到（{(went ? "到了" : "没到")}），整拍中断 {s.PumpErrors} 次，报警 {told.Count} 次，车 1 好了接着走到（{told.FirstOrDefault()?.Message}）");
    }

    /// <summary>车 1 的行在库里锁住，写库一直不返回：别的车一拍也不等，照走；车 1 没写进库的放行不能发给它；提示是哪台车；解锁后接着走到</summary>
    private static async Task OneCarHangsAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port, config: new KernelConfig(StoreTimeoutMs: 2000));
        await s.AddAsync(1, At(8, 4));
        await s.AddAsync(3, Down[3][4]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => s.Cell(1) != At(8, 4), 10);
        var locked = new TaskCompletionSource();
        store.Fault = (m, car) => car == 1 ? locked.Task : null;
        int trips = 0, early = 0;
        s.Runtime.PermitAvailable += p => { if (p.RmsId == 1 && !locked.Task.IsCompleted && store.Inner.Vehicles[1].Granted?.Step < p.GrantedToStep) early++; };
        async Task Third() { if (s.Idle(3)) await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, trips++ % 2 == 0 ? Down[3][1] : Down[3][4], requestId: $"T{trips}"); }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await s.UntilAsync(() => false, 40, Third);
        double blocked = sw.Elapsed.TotalSeconds;
        int during = trips;
        bool told = (await s.Runtime.QueryAsync()).Alarms.Any(a => a.RmsId == 1 && a.Message.Contains("写库"));
        store.Fault = null;
        locked.SetResult();
        bool done = await s.UntilAsync(() => s.Completed(1, "GO"), 60, Third);
        check(blocked < 2 && during >= 6 && early == 0 && told && done, $"车 1 的行锁在库里 40 拍、写库一直不返回：全场没有多等（{blocked:F1} 秒，一拍最长 {s.MaxPumpMs / 1000:F1} 秒），车 3 跑了 {during} 趟，车 1 没写成的放行提前发出去 {early} 次，提示了哪台车（{told}），解锁后车 1 接着走到（{done}）");
    }

    /// <summary>四台车随机跑，写库随机卡住 1~8 拍；每隔几拍当作断电，按库里的重建一次：告诉过车能走的格、那些格所在的通道，占用一处都不能少</summary>
    private static async Task CrashMidWriteAsync(Action<bool, string> check)
    {
        int stuck = 0, crashes = 0, ahead = 0;
        var missing = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var runs = await Task.WhenAll(Enumerable.Range(1, 12).Select(seed => Task.Run(async () =>
        {
            var rnd = new Random(seed);
            var store = KernelTests.FlakyStore.Create(out var port);
            await using var s = await Site.CreateAsync([], store: port);
            s.OnlyTold = true;
            int now = 0, trips = 0;
            for (int id = 1; id <= 4; id++) await s.AddAsync(id, At(2 * id - 1, 4));
            var hung = new List<(int Until, TaskCompletionSource Free)>();
            store.Fault = (_, _) =>
            {
                lock (hung)
                {
                    if (rnd.NextDouble() > 0.15) return null;
                    Interlocked.Increment(ref stuck);
                    hung.Add((now + rnd.Next(1, 9), new()));
                    return hung[^1].Free.Task;
                }
            };
            List<(int Until, TaskCompletionSource Free)> Take(Func<int, bool> which) { lock (hung) { var due = hung.Where(h => which(h.Until)).ToList(); hung.RemoveAll(due.Contains); return due; } }
            int[] goals = [.. Storage];
            await s.UntilAsync(() => false, 250, async () =>
            {
                now++;
                Take(until => until <= now).ForEach(h => h.Free.SetResult());
                for (int id = 1; id <= 4; id++)
                    if (s.Idle(id)) { trips++; _ = s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, id, goals[rnd.Next(goals.Length)], requestId: $"T{now}-{id}"); }
                if (now % 4 != 0) return;
                await s.Runtime.QueryAsync();
                Interlocked.Increment(ref crashes);
                var told = Enumerable.Range(1, 4).ToDictionary(id => id, s.ToldCells);   // 先记下告诉过车的，再看库里
                await using var back = await s.RebuildAsync(store.Inner);
                var saved = await back.QueryAsync();
                foreach (var v in saved.Vehicles)
                {
                    var need = told[v.RmsId];
                    if (need.Count > 1) Interlocked.Increment(ref ahead);
                    if (need.Except(v.OccupiedCells).ToList() is { Count: > 0 } less) missing.Enqueue($"种子{seed} 第{now}拍 车{v.RmsId} 少了格 {string.Join(",", less)}");
                    foreach (int lane in need.Skip(1).Select(s.LaneIdOf).OfType<int>().Distinct())
                        if (!saved.Leases.Any(l => l.OwnerRmsId == v.RmsId && l.Status != LeaseStatus.Released && l.Resource == Resource.Lane(lane))) missing.Enqueue($"种子{seed} 第{now}拍 车{v.RmsId} 少了通道 {lane}");
                }
            });
            store.Fault = null;
            Take(_ => true).ForEach(h => h.Free.SetResult());
            return trips;
        })));
        check(missing.IsEmpty && stuck > 200 && ahead > 200 && runs.Min() > 8, $"写到一半断电重启：写库卡住 {stuck} 次，断电 {crashes} 次（车还有路要走的 {ahead} 台次），占用一处没少{(missing.IsEmpty ? "" : $"——少了 {missing.Count} 处：" + string.Join("；", missing.Take(5)))}，每组跑了 {string.Join("、", runs)} 趟");
    }

    /// <summary>下发出错，记“结果未知”又写不进库：提交不算失败，之后同一条路线重发，照样走到</summary>
    private static async Task UnknownNotSavedAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port);
        await s.AddAsync(1, At(7, 4));
        s.BadDispatch = 1;
        store.Fault = (m, car) => m == nameof(IKernelStore.SaveVehicleAsync) && car == 1 ? Task.FromException(new TimeoutException("测试：库写不进")) : null;
        string? error = null;
        try { await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 4), requestId: "GO"); } catch (Exception ex) { error = ex.Message; }
        await s.UntilAsync(() => false, 5);
        s.BadDispatch = 0;
        store.Fault = null;
        check(error is null && await s.UntilAsync(() => s.Completed(1, "GO"), 60), $"下发出错、“结果未知”又写不进库：不当成提交失败，好了接着走到（{error ?? "没抛错"}，车1 在 {s.Cell(1)}）");
    }

    /// <summary>一轮里派两单，头一单提交时出错：另一单当轮照派</summary>
    private static async Task OneOrderAsync(Action<bool, string> check)
    {
        foreach (int bad in new[] { 1, 2 })
        {
            await using var s = await Site.CreateAsync([Down[0][4], Down[2][4]]);
            await s.AddAsync(1, At(1, 4));
            await s.AddAsync(2, At(3, 4));
            bool on = true;
            var (store, co) = s.StartDispatch(null, boom: (m, a) => on && m == nameof(Kean.Domain.Kernel.Strategies.Execution.IMoveGateway.SubmitAsync) && ((Kean.Domain.Kernel.Strategies.Execution.MoveRequest)a[0]!).RmsId == bad);
            await s.JobAsync("A", Down[0][4], Up[0][0]);
            await s.JobAsync("B", Down[2][4], Up[2][0]);
            await s.RunAsync(() => false, 1);
            int paired = co.ReportsSnapshot().Select(r => r.Dispatch?.Assignments.Count ?? 0).FirstOrDefault();
            var good = store.All().Where(j => j is { Kind: IntentKind.Transport, Status: JobStatus.Dispatched }).ToList();
            bool alone = paired == 2 && good is [{ ClaimedBy: int r }] && r != bad;
            on = false;
            bool both = await s.RunAsync(() => store.All().Count(j => j is { Kind: IntentKind.Transport, Status: JobStatus.Dispatched }) == 2, 30);
            check(alone && both, $"一轮配了 {paired} 单，给车 {bad} 的那单出错：另一单当轮照派（{string.Join("，", good.Select(j => $"{j.JobId} 车{j.ClaimedBy}"))}），好了那单也派出去（{string.Join("，", store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}"))}）");
        }
    }

    /// <summary>改车时车还没停稳就断线：没取货的单马上放回，换别的车做，不陪着断线的车等</summary>
    private static async Task ClosingLostAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[0][4]]);
        await s.AddAsync(1, At(7, 4));
        var (store, co) = s.StartDispatch(null);
        await s.JobAsync("J1", Down[0][4], Line2[1]);
        await s.RunAsync(() => s.Cell(1) == At(6, 4), 20);
        s.Hold.Add(1);   // 停不下来，收不了尾
        co.DispatchPaused = true;
        await co.CancelJobAsync("J1", 0, true, "测试");
        await s.RunAsync(() => false, 2);
        bool closing = store.Get("J1")!.Status == JobStatus.Closing;
        s.Lose(1);
        await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.New, 6);
        check(closing && store.Get("J1") is { Status: JobStatus.New, ClaimedBy: null }, $"改车收尾时车断线：没取货的单先放回（{store.Get("J1")!.Status}）");
        // 断线的车占着已放行的格，别的车过不去；人把它挪走以后，单子不用等它恢复，马上有车做
        await s.AddAsync(2, Up[1][0]);
        co.DispatchPaused = false;
        s.Hold.Remove(1);
        await s.RegisterAsync(1, Up[2][0]);
        check(await s.RunAsync(() => store.Get("J1") is { ClaimedBy: not null, Status: JobStatus.Dispatched }, 30), $"断线的车挪走以后：单子接着派（{store.Get("J1")!.Status} 车{store.Get("J1")!.ClaimedBy}）");
    }

    /// <summary>驮着货、还停在入口，路上有格隔离、没有路：离开入口去空货位等，只去一次；解除隔离后自动接着送</summary>
    private static async Task LoadedNoWayAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Line[1]);
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("J1", Line[1], Down[0][4]);
        await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
        await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(At(1, 4), "测试"));
        await s.PickedUpAsync(1, "J1");
        bool away = await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 40);
        int at = s.Cell(1);
        s.Visited.Clear();
        await s.RunAsync(() => false, 40);
        var w = co.WaitsSnapshot().GetValueOrDefault("J1");
        check(away && s.Visited.Count == 0 && s.Cell(1) == at && w is { Code: TaskWait.NoWay } && store.Get("J1") is { Status: JobStatus.PickedUp, ClaimedBy: 1 },
            $"驮着货在入口、路不通：去空货位等，40 拍没有来回跑，提示路不通（车1 在 {s.Cell(1)}，走了 {s.Visited.Count} 格，{w?.Code}）");
        await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(At(1, 4)));
        check(await s.RunAsync(() => s.Idle(1) && s.Cell(1) == Down[0][4], 60), $"解除隔离：自动接着送（车1 在 {s.Cell(1)}）");
    }

}
