using System.Reflection;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>内核运行时的规则：一条层间线一台车、层间线口对着的格不停车、取消和换路、登记和提升机、重启后接着守住取放货的车</summary>
static class RuntimeRuleTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var run in StandoffTests.RuntimeCases(check).Concat(EvasionTests.RuntimeCases(check))) await run();
        await OutboxAsync(check);
        await SinkDownAsync(check);
    }

    /// <summary>库断了一阵：告警、复位留着，下一条来时按原来的次序补上；审计丢掉，不越积越多</summary>
    private static async Task SinkDownAsync(Action<bool, string> check)
    {
        var sink = new SlowSink { Down = true };
        sink.Gate.SetResult();
        int faults = 0;
        var type = typeof(SiteRuntime).Assembly.GetType("Kean.Domain.Kernel.Runtime.HostOutbox")!;
        var box = Activator.CreateInstance(type, sink, (Action<PermitPush>)(_ => { }), (Action<object, int?, string>)((_, _, _) => faults++))!;
        Call(box, "Start", false);
        Call(box, "EmitAudit", new TestAudit(1));
        Call(box, "EmitAlarm", new Alarm(DateTime.UtcNow, AlarmLevel.Warning, AlarmKind.InvariantViolated, 1, "测试"));
        Call(box, "EmitAlarmClear", 1, null, DateTime.UtcNow);
        await UntilAsync(() => sink.Tries >= 3);
        await Task.Delay(50);
        sink.Down = false;
        Call(box, "EmitAudit", new TestAudit(2));
        await UntilAsync(() => sink.Done.Count == 3);
        check(sink.Done.SequenceEqual(["告警1", "复位1", "审计2"]) && faults == 1, $"库断了一阵：告警、复位没丢，恢复后先补上（{string.Join("，", sink.Done)}，提示 {faults} 次）");
        sink.Down = true;
        Call(box, "EmitAlarmClear", 2, null, DateTime.UtcNow);
        int tries = sink.Tries;
        await UntilAsync(() => sink.Tries > tries);
        sink.Down = false;
        Call(box, "Complete");
        await UntilAsync(() => sink.Done.Count == 4);
        check(sink.Done[^1] == "复位2", "停机前没写进去的：停的时候再补一次");
    }

    /// <summary>写审计卡住，放行照样马上推给车；推送、审计各自的先后不乱，关闭时排队的都发完</summary>
    private static async Task OutboxAsync(Action<bool, string> check)
    {
        var sink = new SlowSink();
        var pushed = new List<int>();
        var type = typeof(SiteRuntime).Assembly.GetType("Kean.Domain.Kernel.Runtime.HostOutbox")!;
        var box = Activator.CreateInstance(type, sink, (Action<PermitPush>)(p => { lock (pushed) pushed.Add(p.GrantedToStep); }), (Action<object, int?, string>)((_, _, _) => { }))!;
        int Pushed() { lock (pushed) return pushed.Count; }
        int Written() { lock (sink.Done) return sink.Done.Count; }
        Alarm Alarm(int i) => new(DateTime.UtcNow, AlarmLevel.Warning, AlarmKind.InvariantViolated, i, "测试");
        Call(box, "Start", true);
        for (int i = 0; i < 20; i++)
        {
            Call(box, "EmitAudit", new TestAudit(i));
            Call(box, "EmitAlarm", Alarm(i));
            Call(box, "EmitAlarmClear", i, null, DateTime.UtcNow);
            Call(box, "EnqueuePushes", new List<PermitPush> { new(1, "R", i) });
        }
        await UntilAsync(() => Pushed() == 20);
        check(Pushed() == 20 && Written() == 0, $"写审计一直卡着：放行照样推给车（推了 {Pushed()} 条，审计写了 {Written()} 条）");
        Call(box, "Complete");
        sink.Gate.SetResult();
        await UntilAsync(() => Written() == 60);
        check(pushed.SequenceEqual(Enumerable.Range(0, 20)), "放行按产生的先后推");
        check(sink.Done.SequenceEqual(Enumerable.Range(0, 20).SelectMany(i => new[] { $"审计{i}", $"告警{i}", $"复位{i}" })), $"审计、告警、复位按产生的先后写，复位不会跑到告警前面，关闭时排队的都写完（{Written()} 条）");
    }

    private static async Task UntilAsync(Func<bool> done) { for (int i = 0; i < 200 && !done(); i++) await Task.Delay(10); }
    private sealed record TestAudit(int No) : KernelAuditEvent(No, 1, DateTime.UtcNow, 1);

    /// <summary>放开 Gate 之前一直卡着的审计端口</summary>
    private sealed class SlowSink : IKernelAuditSink
    {
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Done = [];
        public Func<int, string?>? CodeOf { set { } }
        public volatile bool Down;
        public volatile int Tries;
        private async Task WriteAsync(string what) { await Gate.Task; bool down = Down; Tries++; if (down) throw new TimeoutException("库断了"); lock (Done) Done.Add(what); }
        public Task WriteAuditAsync(KernelAuditEvent e) => WriteAsync($"审计{e.Seq}");
        public Task WriteAlarmAsync(Alarm a) => WriteAsync($"告警{a.RmsId}");
        public Task ClearAlarmsAsync(int? rmsId, AlarmKind? kind, DateTime utc) => WriteAsync($"复位{rmsId}");
    }

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    /// <summary>取内核里的私有对象、调内部方法：场上凑不出来的判据直接问</summary>
    public static object Field(object of, string name) => of.GetType().GetField(name, Any)!.GetValue(of)!;
    public static object? Call(object of, string method, params object?[] args)
    {
        var m = of.GetType().GetMethods(Any).Single(x => x.Name == method && x.GetParameters().Length >= args.Length && x.GetParameters().Zip(args).All(p => p.Second is null || p.First.ParameterType.IsInstanceOfType(p.Second) || Nullable.GetUnderlyingType(p.First.ParameterType) == p.Second.GetType()));
        return m.Invoke(of, [.. args, .. m.GetParameters().Skip(args.Length).Select(p => p.HasDefaultValue ? p.DefaultValue : null)]);
    }
    public static object Car(SiteRuntime rt, int id) => ((System.Collections.IDictionary)Field(rt, "_vehicles"))[id]!;
}

static partial class StandoffTests
{
    public static IEnumerable<Func<Task>> RuntimeCases(Action<bool, string> check) =>
        [() => MouthGoalAsync(check), () => OneOnLineAsync(check), () => OtherLayerAsync(check), () => RegisterKeepsLiftAsync(check)];

    private sealed partial class Site
    {
        public void Lose(int id) => _cars.Lose(id);
        public void Break(int id) => _cars.Break(id);
        public VehicleView Car(int id) => _snap.Vehicles.Single(v => v.RmsId == id);
    }

    private sealed partial class FakeVehicles
    {
        public void Lose(int id) => Offline?.Invoke(new(id));
        public void Break(int id) => Faulted?.Invoke(new(id, "T1", "测试故障"));
    }

    /// <summary>人工移车不能停在层间线口对着的格；车真的在那里时照样能登记</summary>
    private static async Task MouthGoalAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync();
        await s.AddAsync(1, At(1, 9, 3));
        int mouth = At(1, 2, 3);
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, mouth, requestId: "M");
        check(res is { Accepted: false, Queued: false } && res.Message.Contains("层间线口"), $"人工移车到层间线口对着的格：拒绝并说明原因（{res.Message}）");
        check((await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 6, 1), requestId: "N")).Accepted, "移到别的格照常接");
        await s.PlaceAsync(1, mouth);
        check(s.Cell(1) == mouth, "车停在口对着的格：登记位置不拦");
    }

    /// <summary>一条层间线一台车。这张图的层间线没有配成通道，两格上本来能停下两台</summary>
    private static async Task OneOnLineAsync(Action<bool, string> check)
    {
        int[] line = [At(1, 2, 1), At(1, 2, 2)];
        // 里头停着故障车：来车在外面等，记的是哪台车；弄走了才进
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, line[0]);
            s.Break(1);
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, line[1], requestId: "IN");
            await s.UntilAsync(() => line.Contains(s.Cell(2)), 40);
            check(!line.Contains(s.Cell(2)) && s.Car(2).HoldBlocker is { BlockedByRmsId: 1, Reason: WaitReason.Occupied }, $"层间线里格停着故障车：来车不进外格，写明是哪台车挡着（车2 在 {s.Cell(2)}，{s.Car(2).HoldBlocker?.Reason} 车{s.Car(2).HoldBlocker?.BlockedByRmsId}）");
            await s.PlaceAsync(1, At(2, 9, 3));
            check(await s.UntilAsync(() => s.Cell(2) == line[1], 40), $"故障车弄走：来车接着进（车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
        // 停着没事的空闲车：内核叫它出来，来车再进，不会都等着
        await using (var s = await Site.CreateAsync(end: true))
        {
            await s.AddAsync(1, line[0]);
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, line[1], requestId: "IN");
            bool both = false;
            bool done = await s.UntilAsync(() => { both |= Both(s, line); return s.Cell(2) == line[1]; }, 80);
            check(done && !both && !line.Contains(s.Cell(1)), $"层间线里停着没事的空闲车：叫它出来，来车再进，两台没有同时在线上（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
        // 两台先后去同一条线：先进的出来，另一台才进
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 6, 1));
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, line[0], requestId: "A");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, line[1], requestId: "B");
            bool both = false;
            await s.UntilAsync(() => { both |= Both(s, line); return s.Cell(1) == line[0]; }, 60);
            await s.UntilAsync(() => { both |= Both(s, line); return false; }, 20);
            bool waits = s.Cell(1) == line[0] && !line.Contains(s.Cell(2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            bool done = await s.UntilAsync(() => { both |= Both(s, line); return s.Cell(1) == At(1, 9, 3) && s.Cell(2) == line[1]; });
            check(waits && done && !both, $"两台先后去同一条层间线：一台出来另一台才进，没有同时在线上（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
    }
    private static bool Both(Site s, int[] line) => line.Any(s.Car(1).OccupiedCells.Contains) && line.Any(s.Car(2).OccupiedCells.Contains);

    /// <summary>要去别的层，那一层挡着的故障车修好了：场面变了要再叫它让，不能因为它不在本层就当没变过</summary>
    private static async Task OtherLayerAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync();
        await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
        await s.AddAsync(2, At(2, 7, 3));
        s.Break(2);
        await s.AddAsync(1, At(1, 9, 3));
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
        await s.UntilAsync(() => false, 10);
        bool waits = res.Queued && s.Cell(1) == At(1, 9, 3);
        await s.PlaceAsync(2, At(2, 7, 3));   // 修好了，还停在原地
        check(waits && await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3), 200), $"要去的层上故障车修好了：叫它让开，来车走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
    }

    /// <summary>登记位置不放提升机：PLC 还锁着给它用，等执行器报换层结束。车不在线、又不在轿厢里的，报不上来，登记时放掉</summary>
    private static async Task RegisterKeepsLiftAsync(Action<bool, string> check)
    {
        async Task<Site> RidingAsync(int until)
        {
            var s = await Site.CreateAsync();
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
            await s.AddAsync(1, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
            await s.UntilAsync(() => s.Cell(1) == until, 60);
            s.Hold.Add(1);
            return s;
        }
        int cabin = At(1, 2, 0), outside = At(1, 6, 1);
        await using (var s = await RidingAsync(At(1, 7, 3)))
        {
            await s.PlaceAsync(1, outside);
            await s.UntilAsync(() => false, 5);
            check(await s.LiftOwnerAsync(1) == 1, $"换层途中登记位置：提升机先不放（现在归车{await s.LiftOwnerAsync(1)}）");
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(2, 9, 3), requestId: "NEXT");
            await s.UntilAsync(() => false, 10);
            bool waits = s.Cell(2) == At(1, 9, 3);
            s.LiftDone(1, 1);
            check(waits && await s.UntilAsync(() => s.Cell(2) == At(2, 9, 3)), $"执行器报了换层结束才放：下一台车接着乘（车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
        await using (var s = await RidingAsync(cabin))
        {
            await s.PlaceAsync(1, cabin);
            await s.UntilAsync(() => false, 5);
            bool online = await s.LiftOwnerAsync(1) == 1;
            s.Lose(1);
            await s.Runtime.ManualAsync(new ManualCommand.RegisterPosition(1, cabin));
            await s.UntilAsync(() => false, 5);
            check(online && await s.LiftOwnerAsync(1) == 1, $"登记在轿厢里：在不在线提升机都不放（现在归车{await s.LiftOwnerAsync(1)}）");
            await s.Runtime.ManualAsync(new ManualCommand.RegisterPosition(1, outside));
            check(await s.LiftOwnerAsync(1) is null, $"车不在线、登记到轿厢外面：执行器报不上来，提升机放掉（现在归车{await s.LiftOwnerAsync(1)}）");
        }
        // 执行器在车还压着轿厢时就报过了：登记到外面马上放
        await using (var s = await RidingAsync(cabin))
        {
            s.LiftDone(1, 1);
            bool kept = await s.LiftOwnerAsync(1) == 1;
            await s.PlaceAsync(1, cabin);
            s.LiftDone(1, 1);
            await s.PlaceAsync(1, outside);
            check(kept && await s.LiftOwnerAsync(1) is null, $"报过换层结束、又登记到轿厢外面：马上放（现在归车{await s.LiftOwnerAsync(1)}）");
        }
    }
}

static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> RuntimeCases(Action<bool, string> check) =>
    [
        () => PassMouthAsync(check), () => LeaveForWaitingAsync(check), () => RandomRulesAsync(check), () => RelaxedSpotAsync(check), () => CancelKeptAsync(check), () => ServiceAfterRestartAsync(check), () => LeftoverRequestAsync(check), () => SettleOnceAsync(check), () => LoadedKeepsLaneAsync(check),
        () => RecoveryTimeAsync(check), () => QueuedPastStuckAsync(check), () => GrantedStillCountsAsync(check), () => BackToStartAsync(check), () => QueryQueuedAsync(check),
        () => QuarantineAnswerAsync(check), () => RegisterAllSavedAsync(check), () => QueryKeepsPushAsync(check),
        () => LateAgainAsync(check), () => StopWhileOfflineAsync(check), () => ClosingUntoldAsync(check), () => NoJobOnceAsync(check),
    ];

    private sealed partial class Site
    {
        /// <summary>只过时间，车不走，内核不跑</summary>
        public void Pass(int seconds) => _clock.Advance(seconds * 1000);
        /// <summary>车报这条路线取消了，停在第 step 步</summary>
        public void StopAt(int id, string route, int step) => _cars.Stop(id, route, step);
        /// <summary>车报这条路线失败，没说停在哪</summary>
        public void Fail(int id, string route) => ((Action<VehicleTaskProgress>)RuntimeRuleTests.Field(_cars, "TaskProgress"))(new(id, route, KernelTaskStatus.Failed));
    }

    private static readonly int[] Mouths = [At(5, 4), At(7, 4)];

    /// <summary>层间线口对着的格只能经过：前面不管堵在哪，来车都不停在上面，也不停在车尾还压着它的地方</summary>
    private static async Task PassMouthAsync(Action<bool, string> check)
    {
        var bad = new List<string>();
        foreach (var (from, to, broken) in new[] { (8, 0, 6), (8, 0, 5), (8, 0, 4), (8, 0, 3), (0, 8, 8), (0, 8, 7), (0, 8, 6), (0, 8, 5) })
        {
            await using var s = await Site.CreateAsync([]);
            await s.PlanAsync([], [], pinned: [2]);
            await s.AddAsync(1, At(from, 4));
            if (broken != to) await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(to, 4), requestId: "GO");
            else await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "GO");
            if (broken == to) await s.AddAsync(2, Line[1]); else await s.AddAsync(2, At(broken, 4));
            s.Break(2);
            await s.UntilAsync(() => false, 20);
            if (s.Car(1).HoldBlocker is null || s.Car(1).OccupiedCells.Intersect(Mouths).Any()) bad.Add($"从 {from} 去 {to}，{broken} 坏了：停在 {s.Cell(1)}，占 {string.Join(",", s.Car(1).OccupiedCells)}");
        }
        check(bad.Count == 0, $"前面有车坏了：来车停在层间线口的旁边，口对着的格一直空着（不对的 {bad.Count} 处 {string.Join("；", bad)}）");
    }

    /// <summary>
    /// 层间线里的车要去的通道里停着在充电的车：两个口挨着，口外没有能停的地方，它只能在线上等对方走。
    /// 充满的车要离桩时，不能因为要避开它的计划就找不到停点，两台互相等死
    /// </summary>
    private static async Task LeaveForWaitingAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.PlanAsync([], [], pinned: [2]);   // 在充电的，内核不叫它让
        await s.AddAsync(2, At(3, 4));
        await s.AddAsync(1, Line[1]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[3][1], requestId: "CHARGE");
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[3][0], requestId: "IN");
        await s.UntilAsync(() => s.Completed(2, "CHARGE"), 30);
        await s.UntilAsync(() => false, 10);
        bool waits = s.Cell(1) == Line[1] && !s.Idle(1);
        int? to = await s.Runtime.PickParkingAsync(2, null, Down[3].ToHashSet());
        if (to is int spot) await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, spot, requestId: "PARK");
        bool done = await s.UntilAsync(() => s.Completed(1, "IN") && s.Completed(2, "PARK"), 60);
        check(waits && to is not null && done, $"层间线里的车等通道里的车走：要走的车选得出停点（{to}），两台都走到终点（车1 {(waits ? "" : "没在线上等，")}在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
    }

    /// <summary>随机跑，目标里有层间线：每一拍都看，两条规则一次都不能破，也没有车卡住</summary>
    private static async Task RandomRulesAsync(Action<bool, string> check)
    {
        var runs = await Task.WhenAll(Enumerable.Range(1, 8).Select(seed => Task.Run(async () =>
        {
            var rnd = new Random(seed);
            await using var s = await Site.CreateAsync([]);
            int[] goals = [.. Storage, Line[0], Line[1], Line2[0], Line2[1]];
            int cars = 3 + seed % 2, now = 0, two = 0, stops = 0;
            var trip = new Dictionary<int, (int Goal, int Since)>();
            for (int id = 1; id <= cars; id++) { await s.AddAsync(id, goals[(id * 7 + seed) % Storage.Count]); trip[id] = (s.Cell(id), 0); }
            var last = new Dictionary<int, int>();
            int trips = 0;
            await s.UntilAsync(() => false, 500, async () =>
            {
                now++;
                var all = Enumerable.Range(1, cars).Select(s.Car).ToList();
                foreach (var line in new[] { Line, Line2 }) if (all.Count(v => v.OccupiedCells.Intersect(line).Any()) > 1) two++;
                stops += all.Count(v => Mouths.Contains(v.LastConfirmed.CellIdx) && last.GetValueOrDefault(v.RmsId, -1) == v.LastConfirmed.CellIdx);   // 有放行的车每拍走一格，连着两拍在这一格就是停下了
                foreach (var v in all) last[v.RmsId] = v.LastConfirmed.CellIdx;
                for (int id = 1; id <= cars; id++)
                {
                    if (trip[id].Since > 0 && !s.Completed(id, $"T{trip[id].Since}-{id}")) continue;
                    int goal = goals.Where(c => trip.All(x => x.Value.Goal != c)).OrderBy(_ => rnd.Next()).First();
                    trip[id] = (goal, now); trips++;
                    await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, id, goal, requestId: $"T{now}-{id}");
                }
            });
            return (Two: two, Stops: stops, Stuck: trip.Values.Count(t => now - t.Since > 200), Trips: trips);
        })));
        check(runs.All(r => r is { Two: 0, Stops: 0, Stuck: 0 }), $"随机跑 8 组，目标里有层间线：同一条线上有两台车 {runs.Sum(r => r.Two)} 次，停在口对着的格 {runs.Sum(r => r.Stops)} 次，卡住 {runs.Sum(r => r.Stuck)} 台（共 {runs.Sum(r => r.Trips)} 趟）");
    }

    /// <summary>堵车时放宽停车限制，路口能临时停，层间线和它口对着的格照样不选</summary>
    private static async Task RelaxedSpotAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(6, 4));
        await s.PlanAsync([], [], reserved: [Mouths[0], Line[1]]);   // 配成预留点也一样
        object evasion = RuntimeRuleTests.Field(s.Runtime, "_evasion"), car = RuntimeRuleTests.Car(s.Runtime, 1);
        var query = Activator.CreateInstance(evasion.GetType().GetNestedType("SpotQuery")!, null, null, null, null, null, true, null, false, true)!;
        List<int> Pick(params int[] only) => [.. ((System.Collections.IEnumerable)RuntimeRuleTests.Call(evasion, "RankSpots", car, query, (Func<int, bool>)(c => !only.Contains(c)))!).Cast<object>().Select(x => (int)x.GetType().GetProperty("CellIdx")!.GetValue(x)!)];
        var got = Pick([.. Mouths, .. Line, .. Line2]);
        check(got.Count == 0 && Pick(At(3, 4)).SequenceEqual([At(3, 4)]), $"放宽停车限制：路口能临时停，层间线口对着的格和层间线不选（选了 {string.Join("、", got)}）");
    }

    /// <summary>正在取消的路线，货位变化、载货变化都不能把它换掉：换了，取消就跟着旧路线丢了</summary>
    private static async Task CancelKeptAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([], through: true);
        await s.AddAsync(1, At(8, 4));
        await s.LoadAsync(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => s.Cell(1) != At(8, 4), 5);
        string? route = await s.RouteAsync(1);
        await s.Runtime.ManualAsync(new ManualCommand.CancelRoute(1));
        await s.Runtime.SetGoodsStateAsync(Down[0][2], true);   // 剩下的路走不通了，另一头还能绕过去
        bool kept = await s.RouteAsync(1) == route;
        await s.UntilAsync(() => s.Idle(1), 60);
        int warned = (await s.AlarmsAsync(1, AlarmLevel.Warning)).Count(a => a.Message.Contains("暂未重规划成功"));
        check(kept && s.Cell(1) != Down[0][4] && s.Car(1).LastEndedOutcome == RequestOutcome.Cancelled && warned == 0, $"正在取消时货位变了：不换路线，走完放行的就停，请求按取消结束，也不报“重规划没成”（车1 停在 {s.Cell(1)}，{s.Car(1).LastEndedOutcome}，误报 {warned} 条）");
    }

    /// <summary>正停在通道里取货时后端重启：通道接着归它，不叫它让，别的车也进不来；作业结束才放开</summary>
    private static async Task ServiceAfterRestartAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[0][4]], store: new InMemoryKernelStore());
        await s.AddAsync(1, At(2, 4));
        await s.AddAsync(2, At(6, 4));
        await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J1", requestId: "PICK", claimVersion: 1);
        await s.UntilAsync(() => s.Cell(1) == Down[0][4] && s.Idle(1));
        await s.RestartAsync([Down[0][4]]);
        await s.UntilAsync(() => s.Idle(1) && s.Idle(2) && s.Car(2).State == VehicleState.Idle, 10);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[0][1], requestId: "ENTER");
        await s.UntilAsync(() => Down[0].Contains(s.Cell(2)), 40);
        check(s.Cell(1) == Down[0][4] && !Down[0].Contains(s.Cell(2)) && !s.Visited.Any(x => x.RmsId == 1 && x.Cell != Down[0][4] && !Down[0].Contains(x.Cell) && x.Cell != At(1, 4)), $"取货时后端重启：车留在原地，别的车进不了这条通道（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        check(await s.Runtime.CloseClaimAsync("J1", 1) && await s.UntilAsync(() => s.Cell(2) == Down[0][1], 60), $"作业结束后放开，别的车进得来（车2 在 {s.Cell(2)}）");
    }

    /// <summary>规划途中断电的请求停在已准入、没有车拿着：关闭认领时按已取消结束。补关旧认领时，在用的和车上还拿着的不动</summary>
    private static async Task LeftoverRequestAsync(Action<bool, string> check)
    {
        var db = new InMemoryKernelStore();
        await using var s = await Site.CreateAsync([], store: db);
        await s.AddAsync(1, At(2, 4));
        void Lost(string job, long claim) => db.MoveRequests[$"{job}-{claim}"] = new MoveRequestRecord($"{job}-{claim}", 1, job, claim, new MoveAdmission(MoveAuthority.Business), Down[0][4], 0, null, MoveRequestState.Admitted);
        Lost("J1", 1); Lost("J2", 1); Lost("J2", 2);
        await s.RestartAsync([]);
        await s.UntilAsync(() => s.Idle(1) && s.Car(1).State == VehicleState.Idle, 10);
        await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1), 1, Down[0][4], jobId: "GO", requestId: "GO", claimVersion: 1);
        bool closed = await s.Runtime.CloseClaimAsync("J1", 1);
        check(closed && db.MoveRequests["J1-1"] is { State: MoveRequestState.Ended, Outcome: RequestOutcome.Cancelled }, $"规划途中断电的请求：关闭认领时按已取消结束，不一直停在已准入（{db.MoveRequests["J1-1"].State}）");
        int n = await s.Runtime.CloseStaleClaimsAsync([("J2", 2)]);
        check(n == 1 && db.ClaimFences.ContainsKey(("J2", 1)) && db.MoveRequests["J2-1"].State == MoveRequestState.Ended && !db.ClaimFences.ContainsKey(("J2", 2)) && db.MoveRequests["J2-2"].State == MoveRequestState.Admitted,
            $"补关旧认领：只关作业不再用的那个版本，在用的不动（关了 {n} 个）");
        bool arrived = await s.UntilAsync(() => s.Cell(1) == Down[0][4] && s.Idle(1), 60);
        check(arrived && !db.MoveRequests["GO"].CancelRequested, $"补关旧认领：车上还拿着的不取消，照样走到（车在 {s.Cell(1)}）");
        check(await s.Runtime.CloseStaleClaimsAsync([("J2", 2)]) == 1 && db.ClaimFences.ContainsKey(("GO", 1)) && await s.Runtime.CloseStaleClaimsAsync([("J2", 2)]) == 0, "补关旧认领：车放开以后再关得掉，关过的不重复关");
    }

    /// <summary>正常做完的作业只关一次认领，那时还没写进库：写进库后自动收尾，内存里只留最近 1000 个认领，不一直涨；久停的车不会又被当成在取放货</summary>
    private static async Task SettleOnceAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        TaskCompletionSource hold = new();
        store.Fault = (m, _) => m == nameof(IKernelStore.SaveClaimFenceAsync) ? hold.Task : null;   // 每次都不当场写完，同真库
        await using var s = await Site.CreateAsync([], store: port);
        await s.AddAsync(1, At(2, 4));
        await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, At(6, 4), jobId: "J", requestId: "J-1", claimVersion: 1);
        await s.UntilAsync(() => s.Cell(1) == At(6, 4) && s.Idle(1), 40);
        var ledger = RuntimeRuleTests.Field(s.Runtime, "_requests");
        int Count(string name) { dynamic x = RuntimeRuleTests.Field(ledger, name); return x.Count; }
        async Task WrittenAsync() { var old = hold; hold = new(); old.SetResult(); await s.UntilAsync(() => false, 3); }
        bool first = await s.Runtime.CloseClaimAsync("J", 1);
        int early = Count("_settledClaims");
        await WrittenAsync();
        check(!first && early == 0 && Count("_settledClaims") == 1 && Count("_moves") == 1, $"认领只关一次、当时没写进库：写进库后自动收尾，最近的先留着（写进前 {early} 个，写进后 {Count("_settledClaims")} 个）");
        for (int i = 0; i < 1000; i++) await s.Runtime.CloseClaimAsync("N" + i, 1);
        await WrittenAsync();
        bool busy = (bool)RuntimeRuleTests.Call(ledger, "InService", RuntimeRuleTests.Car(s.Runtime, 1))!;
        check(Count("_settledClaims") == 1000 && Count("_fences") == 1000 && Count("_moves") == 0, $"又做完 1000 个：最早的连同请求记录从内存删掉（认领 {Count("_settledClaims")}，关闭记录 {Count("_fences")}，请求 {Count("_moves")}）");
        check(!busy && store.Inner.MoveRequests["J-1"].State == MoveRequestState.Ended && store.Inner.ClaimFences.ContainsKey(("J", 1)), "从内存删掉以后：库里都在，一直停着的车不会又被当成在取放货");
    }

    /// <summary>取完货、路被堵着在通道里排队的车：脚下的通道还归它</summary>
    private static async Task LoadedKeepsLaneAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(2, 4));
        await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J1", requestId: "PICK", claimVersion: 1);
        await s.UntilAsync(() => s.Cell(1) == Down[0][4] && s.Idle(1));
        await s.AddAsync(2, At(1, 4));
        s.Break(2);
        await s.LoadAsync(1);
        var res = await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 2), 1, Down[1][0], jobId: "J1", requestId: "WAIT", claimVersion: 1);   // 去等待点，不取放货
        await s.UntilAsync(() => false, 3);
        bool held = (await s.Runtime.QueryAsync()).Leases.Any(l => l.Status == LeaseStatus.Held && l.OwnerRmsId == 1 && l.Resource == Resource.Lane(11));
        check(res.Queued && s.Idle(1) && held, $"驮着货在通道里排队：通道还归它（排队 {res.Queued}，通道归它 {held}）");
    }

    /// <summary>重启以后隔了一阵才接上车：恢复期从接上以后算，不会一上来就当成离线；一直没连上的满 3 分钟才报警</summary>
    private static async Task RecoveryTimeAsync(Action<bool, string> check)
    {
        var db = new InMemoryKernelStore();
        await using var s = await Site.CreateAsync([], store: db, config: new KernelConfig(RecoveryTimeoutTicks: 2, OfflineMaintenanceTicks: 0));
        await s.AddAsync(1, At(2, 4));
        await using var back = await s.RebuildAsync(db);
        async Task<(VehicleState State, int Warnings)> After(int seconds)
        {
            for (int i = 0; i < seconds; i++) { s.Pass(1); await back.PumpAsync(); }
            var snap = await back.QueryAsync();
            return (snap.Vehicles.Single().State, snap.Alarms.Count(a => a.RmsId == 1 && a.Level == AlarmLevel.Warning));
        }
        s.Pass(10);
        await back.PumpAsync();
        var first = await After(0);
        var lost = await After(5);
        var long1 = await After(170);
        var long2 = await After(20);
        check(first.State == VehicleState.Locating && lost.State == VehicleState.Offline, $"重启 10 秒后才接上车：第一拍不当成离线（{first.State}），再等 2 拍没报才算（{lost.State}）");
        check(lost.Warnings == 0 && long1.Warnings == 0 && long2.Warnings == 1, $"重启后一直没连上的车：不马上报警，满 3 分钟报一次（{lost.Warnings}、{long1.Warnings}、{long2.Warnings}）");
    }

    /// <summary>排队的车只被一台停着不走的车的计划挡着（它要去的终点在路上，人却堵在别处）：绕着它占的格算，照样走</summary>
    private static async Task QueuedPastStuckAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Down[3][4]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 4), requestId: "STUCK");
        await s.AddAsync(3, Down[3][2]);
        s.Break(3);   // 坏在通道里，车 1 出不来
        await s.UntilAsync(() => false, 3);
        await s.AddAsync(2, At(8, 4));
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "PASS");
        bool done = await s.UntilAsync(() => s.Completed(2, "PASS"), 40);
        check(s.Cell(1) == Down[3][4] && done, $"排队的车被出不来的车的计划挡着：不等它，直接过去（{res.Message}，车2 在 {s.Cell(2)}）");
    }

    /// <summary>算路时不看某台车的计划，只是不看它还没放行的；已经放行的它照样会开过去</summary>
    private static async Task GrantedStillCountsAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => false, 1);
        await s.AddAsync(2, Down[2][4]);
        var ks = await s.Runtime.QueryAsync();
        var route = ks.Routes.Single(r => r.RmsId == 1).Route;
        int granted = s.Car(1).GrantedStep;
        object basis = RuntimeRuleTests.Call(RuntimeRuleTests.Field(s.Runtime, "_dispatch"), "MakePlanBasis", RuntimeRuleTests.Car(s.Runtime, 2), null, (IReadOnlySet<int>)new HashSet<int> { 1 })!;
        object view = basis.GetType().GetProperty("View")!.GetValue(basis)!;
        bool Free(int cell) => (bool)view.GetType().GetMethod("IsFree")!.Invoke(view, [cell, 0, Tick.Forever, null])!;
        int ahead = route.Poses[granted].CellIdx, later = route.Poses[^1].CellIdx;
        check(granted > s.Car(1).ConfirmedStep + 1 && !Free(ahead) && Free(later), $"不看车 1 的计划：它已放行还没走到的格照样算占用，没放行的不算（{ahead} 空 {Free(ahead)}，{later} 空 {Free(later)}）");
    }

    /// <summary>载货车离开起点以后，起点放进了货：绕回来照样进不去</summary>
    private static async Task BackToStartAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Down[0][0]);
        await s.LoadAsync(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(8, 4), requestId: "GO");
        object goods = RuntimeRuleTests.Field(s.Runtime, "_goods");
        bool Blocked() => (bool)RuntimeRuleTests.Call(goods, "LoadBlocksCell", RuntimeRuleTests.Car(s.Runtime, 1), Down[0][0])!;
        await s.Runtime.SetGoodsStateAsync(Down[0][0], true);
        bool before = Blocked();
        await s.UntilAsync(() => s.Cell(1) == At(3, 4), 20);
        check(!before && Blocked(), $"起点有货：车还在起点时不拦自己，离开以后回不去（{before}、{Blocked()}）");
    }

    /// <summary>新请求排在旧路线后面：查它要答“在排队”，不能答查不到</summary>
    private static async Task QueryQueuedAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync(Storage);
        await s.AddAsync(1, Line[0]);
        s.Hold.Add(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "A");
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[1][4], requestId: "B");
        var now = await s.Runtime.QueryRequestsAsync(["A", "B", "C"]);
        RequestState Of(string id) => now[id].Known ? RequestProgressRules.Classify(now[id].Vehicle, id, now[id].CancelRequested) : RequestState.NotFound;
        check((Of("A"), Of("B"), Of("C")) == (RequestState.Accepted, RequestState.Queued, RequestState.NotFound), $"排在旧路线后面的请求：查到是在排队（A {Of("A")}，B {Of("B")}，没有的 {Of("C")}）");
    }

    /// <summary>隔离、解除隔离的回话：已经放行进来的车要说清楚；本来没隔离的不说“已执行”</summary>
    private static async Task QuarantineAnswerAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => false, 1);
        var on = await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(At(4, 4), "测试"));
        var off = await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(Up[2][0], "测试"));
        check(on.Accepted && on.Message.Contains("车 1 已放行进这一格") && off.Accepted && !off.Message.Contains("放行"), $"隔离的格已经放行给车了：回话写明（{on.Message}；{off.Message}）");
        var none = await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Up[1][0]));
        var yes = await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Up[2][0]));
        check(!none.Accepted && none.Message.Contains("没有隔离") && yes.Accepted, $"解除没隔离的格：照实说（{none.Message}；{yes.Message}）");
    }

    /// <summary>一键登记动了几台车，有一台还没写进库：不能说已经做好了</summary>
    private static async Task RegisterAllSavedAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port);
        await s.AddAsync(1, At(2, 4));
        s.Break(1);
        s.Stopped(1, At(2, 4));
        await s.Runtime.QueryAsync();
        s.Break(1);
        var locked = new TaskCompletionSource();
        store.Fault = (_, car) => car == 1 ? locked.Task : null;
        var registering = s.Runtime.ManualAsync(new ManualCommand.RegisterAllPositions("测试"));
        await Task.Delay(300);
        bool waits = !registering.IsCompleted;
        store.Fault = null;
        locked.SetException(new TimeoutException("测试：写库超时"));
        var res = await registering;
        check(waits && res.Accepted && res.Message.Contains("成功 1 台") && res.Message.Contains("没写进库"), $"一键登记：有一台没写进库，等到有结果再照实说（{res.Message}）");
    }

    /// <summary>晚点的车要重新排时间时正好写不进库：不算试过，库好了接着排，后车不用一直等它</summary>
    private static async Task LateAgainAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port, config: new KernelConfig(MaxSegmentCells: 3, PreGrantCells: 1));   // 一次只放行 3 格，车 1 还没放行到主轨道
        await s.AddAsync(1, Down[3][4]);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Up[2][2], requestId: "LATE");
        s.Hold.Add(1);
        await s.UntilAsync(() => false, 1);
        store.BrokenCar = 1;
        await s.LoadAsync(1);   // 有东西要写，写不进：先冻结
        Task Slow() { s.Moving(1, true); return Task.CompletedTask; }   // 车 1 走得慢，不算停滞
        await s.UntilAsync(() => false, 8, Slow);   // 过了它计划经过主轨道的时间，后车排在它后面
        await s.AddAsync(2, At(8, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "BEHIND");
        await s.UntilAsync(() => false, 14, Slow);
        async Task<int> Again() => (await s.AlarmsAsync(1, AlarmLevel.Info)).Count(a => a.Message.Contains("晚点重排"));
        bool waits = s.Car(2).HoldBlocker is { BlockedByRmsId: 1, Reason: WaitReason.YieldOrder } && await Again() == 0;
        store.BrokenCar = 0;
        await s.UntilAsync(() => false, 4, Slow);
        check(waits && await Again() == 1, $"晚点重排时写不进库：库好了接着排，只排一次（排了 {await Again()} 次，车2 在 {s.Cell(2)}）");
    }

    /// <summary>断线期间补来的“旧路线停在哪”：新请求照样留在车上，连回来接着去，不当成失败</summary>
    private static async Task StopWhileOfflineAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "OLD");
        await s.UntilAsync(() => s.Cell(1) == At(6, 4), 10);
        string old = (await s.RouteAsync(1))!;
        s.Hold.Add(1);
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "NEW");
        bool replaced = res.Accepted && await s.RouteAsync(1) != old;
        s.Lose(1);
        s.StopAt(1, old, 2);
        await s.BackAsync(1, At(6, 4));
        bool done = await s.UntilAsync(() => s.Completed(1, "NEW"), 40);
        check(replaced && done, $"断线期间补来旧路线的停稳步：连回来接着去新终点（车1 在 {s.Cell(1)}，{s.Car(1).LastEndedOutcome}）");
    }

    /// <summary>路线报了失败、没说停在哪，手里的放行又一直没写进库、没告诉过车：照样按时要停稳位置</summary>
    private static async Task ClosingUntoldAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port);
        await s.AddAsync(1, At(8, 4));
        s.Hold.Add(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "GO");
        store.BrokenCar = 1;
        await s.UntilAsync(() => false, 1);
        s.Fail(1, (await s.RouteAsync(1))!);
        await s.UntilAsync(() => false, 40);
        int asked = (await s.AlarmsAsync(1, AlarmLevel.Info)).Count(a => a.Message.Contains("收尾滞留"));
        check(s.Car(1) is { Closing: true, GrantedStep: > 0 } or { State: VehicleState.Fault } && asked == 1, $"放行没告诉过车、路线在收尾：按时向车要停稳位置（要了 {asked} 次）");
    }

    /// <summary>路线缺作业信息、不能自动续跑：只报一次，不是每拍报一条</summary>
    private static async Task NoJobOnceAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(8, 4));
        s.Hold.Add(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        object car = RuntimeRuleTests.Car(s.Runtime, 1);
        var route = (Route)car.GetType().GetProperty("Route")!.GetValue(car)!;
        RuntimeRuleTests.Call(RuntimeRuleTests.Field(s.Runtime, "_table"), "RemoveRoute", route.RouteId);   // 同重启以后：预约没了
        car.GetType().GetProperty("Route")!.SetValue(car, route with { Job = null });
        await s.UntilAsync(() => false, 10);
        int told = (await s.AlarmsAsync(1, AlarmLevel.Critical)).Count(a => a.Message.Contains("缺少作业上下文"));
        check(told == 1, $"路线缺作业信息：10 拍只报 {told} 条");
    }

    /// <summary>写库补成以后要推给车的放行，正好赶上一次查询：查询的不管发布，留给下一次操作发，不能丢</summary>
    private static async Task QueryKeepsPushAsync(Action<bool, string> check)
    {
        var store = KernelTests.FlakyStore.Create(out var port);
        await using var s = await Site.CreateAsync([], store: port);
        await s.AddAsync(1, At(8, 4));
        s.Hold.Add(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        store.BrokenCar = 1;   // 路线已经写好，放行写不进
        await s.UntilAsync(() => false, 1);
        int told = 0;
        s.Runtime.PermitAvailable += p => told = Math.Max(told, p.GrantedToStep);
        store.BrokenCar = 0;
        s.Pass(5);
        await s.Runtime.QueryAsync();   // 重写成功发生在这一次查询里
        await s.Runtime.PumpAsync();
        int granted = (await s.Runtime.QueryAsync()).Vehicles.Single().GrantedStep;
        check(granted > 0 && told == granted, $"放行补写成功赶上一次查询：照样推给车（放行到 {granted}，车知道的 {told}）");
    }
}
