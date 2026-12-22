using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>
/// 避让（docs/避让综合设计.md，真实内核，假车拿到许可就走）。一层：
/// 第 4 行是主轨道；上方 x=1~3 是深 3 的单头货位通道（y=1~3），x=5、x=7 是层间线（y=3、y=2，y=1 提升机格）；下方 x=1~3、5 是深 5 的单头货位通道（y=5~9）。
/// </summary>
static class EvasionTests
{
    private const int W = 9, H = 11;
    private static int At(int x, int y) => y * W + x;
    private static int[] Lane(int x, int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(y => At(x, y))];
    private static readonly int[][] Up = [Lane(1, 1, 3), Lane(2, 1, 3), Lane(3, 1, 3)], Down = [Lane(1, 5, 9), Lane(2, 5, 9), Lane(3, 5, 9), Lane(5, 5, 9)];
    private static readonly HashSet<int> Storage = [.. Up.Concat(Down).SelectMany(x => x)];
    private static readonly int[] Line = [At(7, 2), At(7, 3)], Line2 = [At(5, 2), At(5, 3)];
    private static readonly int Charger = At(8, 4);
    private static int[] Row(int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(x => At(x, 4))];

    public static async Task RunAsync(Action<bool, string> check)
    {
        // ---------- 选点 ----------
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, At(4, 4));
            var p = await s.Runtime.PickParkingAsync(1, null, null, null);
            check(p is int c && Storage.Contains(c), $"空车：库存全满时停到货底下（{p}）");
            await s.LoadAsync(1);
            check(await s.Runtime.PickParkingAsync(1, null, null, null) is null, "载货车：没有空货位时不选（久停不停轨道）");
            await s.Runtime.SetGoodsStateAsync(Down[1][0], false);
            check(await s.Runtime.PickParkingAsync(1, null, null, null) == Down[1][0], "载货车：能停进通道口的空货位，通道里面有货也行");
            await s.Runtime.SetGoodsStateAsync(Down[1][0], true);
            await s.Runtime.SetGoodsStateAsync(Down[1][2], false);
            check(await s.Runtime.PickParkingAsync(1, null, null, null) is null, "载货车：被外侧的货挡住的空货位不选");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            var near = await s.Runtime.PickParkingAsync(1, null, null, null);
            await s.PlanAsync(active: [], pending: [], reserved: [Up[2][2]]);
            check(await s.Runtime.PickParkingAsync(1, null, null, null) == Up[2][2], $"预留货位加分：选预留的，不选同样远的（原来选 {near}）");
            await s.AddAsync(2, Up[2][2]);
            var other = await s.Runtime.PickParkingAsync(1, null, null, null);
            check(other is int o && Storage.Contains(o) && !Up[2].Contains(o), $"预留货位占满后，选别的货位，也不进有车的通道（{other}）");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            var rest = Storage.Except(Down[1]).Except(Up[0]).ToArray();
            await s.PlanAsync(active: rest, pending: Down[1]);
            var p = await s.Runtime.PickParkingAsync(1, null, null, null);
            check(p is int c && Up[0].Contains(c), $"正在做的任务的通道不停、待派任务的通道尽量不停，宁可走远一点（{p}）");
            await s.PlanAsync(active: [.. rest, .. Up[0]], pending: Down[1]);
            check(await s.Runtime.PickParkingAsync(1, null, null, null) is int q && Down[1].Contains(q), "别处都不能停时，才停到待派任务的通道");
            check(await s.Runtime.PickParkingAsync(1, null, null, Down[1].ToHashSet()) is null, "再指定不能停的格：没有点时返回空，不停轨道、路口、层间线");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            await s.AddAsync(2, At(6, 4));
            int a = (await s.Runtime.PickParkingAsync(1, null, null, null))!.Value;
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, a, requestId: "A");
            int b = (await s.Runtime.PickParkingAsync(2, null, null, null))!.Value;
            check(!s.LaneOf(a).Contains(b), $"两台车先后选点：前一台的路线一提交，后一台就不会选到同一个点（{a}、{b}）");
        }

        // ---------- 顶死退让 ----------
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, At(1, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
            await s.AddAsync(2, Line[1]);   // 车 2 在层间线里要出来，车 1 要进去
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
            bool done = await s.UntilAsync(() => s.Cell(1) == Line[0] && s.Cell(2) == At(0, 4));
            check(s.Visited.Any(x => x.RmsId == 1 && Storage.Contains(x.Cell)), "头对头：口上的空车退到货位里让路，不停轨道");
            check(done, $"头对头：口上的车先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        }

        // 两台都没有路线，各停在一条层间线的里格，都要去对方那条线的外格（两车在通道里不能挨着，外格进不去）
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line2[0]);
            await s.AddAsync(2, Line[0]);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], requestId: "A");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Line2[1], requestId: "B");
            check(s.Idle(1) && s.Idle(2), "互换层间线：两台都在排队");
            bool done = await s.UntilAsync(() => s.Cell(1) == Line[1] && s.Cell(2) == Line2[1]);
            check(done, $"互换层间线：一台先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        }

        // ---------- 取放货时通道归这台车 ----------
        await using (var s = await Site.CreateAsync([Down[0][4]]))
        {
            await s.AddAsync(1, At(2, 4));
            await s.AddAsync(2, At(6, 4));
            await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J1", requestId: "PICK", claimVersion: 1);
            check(await s.UntilAsync(() => s.Cell(1) == Down[0][4] && s.Idle(1)), "取货：车到了通道最里面，没有路线，正在取货");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[0][1], requestId: "ENTER");
            await s.UntilAsync(() => Down[0].Contains(s.Cell(2)), 25);
            check(!Down[0].Contains(s.Cell(2)), $"取货没做完：别的车进不了这条通道（车2 在 {s.Cell(2)}）");
            check(await s.Runtime.CloseClaimAsync("J1", 1) && await s.UntilAsync(() => s.Cell(2) == Down[0][1]), "作业结束后车变空闲、不占通道，别的车可以进");
        }
        // ---------- 层间线放完货主动离开 ----------
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line[1]);
            var store = await s.DispatchAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)));
            check(Storage.Contains(s.Cell(1)) && store.All().Single() is { Kind: IntentKind.Relocation, Status: JobStatus.Completed }, $"层间线放完货：没有新任务就自己离开，停到货位（车1 在 {s.Cell(1)}）");
            store = await s.DispatchAsync(() => false, 30);
            check(store.All().Count == 0, "停在货位上、不挡已知任务：留在原地不动");
        }
        await BurdenAsync(check);
        await OutwardAsync(check);
        await OneWayAsync(check);
        await DispatchAsync(check);
        Swap(check);
    }

    /// <summary>都退不了：向外一圈圈让（设计第 5 节）。车 1 在层间线里要出来，车 2 在口上要进去；主轨道西边被空闲车堵着，东头是充电位</summary>
    private static async Task OutwardAsync(Action<bool, string> check)
    {
        async Task<Site> BeginAsync(EvasionConfig? cfg, int[][] closed, params int[] idle)
        {
            var s = await Site.CreateAsync(Storage, cfg, Charger);
            await s.PlanAsync(active: closed.SelectMany(x => x), pending: []);
            for (int i = 0; i < idle.Length; i++) await s.AddAsync(3 + i, idle[i]);
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, At(7, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(0, 4), requestId: "OUT");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Line[0], requestId: "IN");
            return s;
        }
        bool Done(Site s) => s.Cell(1) == At(0, 4) && s.Cell(2) == Line[0];
        string Where(Site s) => $"车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，车3 在 {s.Cell(3)}";
        await using (var s = await BeginAsync(null, [Down[3]], At(4, 4)))
        {
            bool ok = await s.UntilAsync(() => Done(s));
            check(ok && Storage.Contains(s.Cell(3)), $"都退不了，退路被空闲车 3 挡住：车 3 先让开，车 2 再退，两台都走到终点（{Where(s)}）");
        }
        await using (var s = await BeginAsync(null, [Down[3], Down[2], Up[2]], At(4, 4), At(2, 4)))
        {
            bool ok = await s.UntilAsync(() => Done(s));
            check(ok && Storage.Contains(s.Cell(3)) && Storage.Contains(s.Cell(4)), $"车 3 的退路又被车 4 挡住：从最外面的车 4 开始依次让开（{Where(s)}，车4 在 {s.Cell(4)}）");
        }
        await using (var s = await BeginAsync(new EvasionConfig { OutwardLayers = 1 }, [Down[3], Down[2], Up[2]], At(4, 4), At(2, 4)))
        {
            await s.UntilAsync(() => false, 60);
            check(!s.Visited.Any(x => x.RmsId is 3 or 4) && (await s.Runtime.QueryAsync()).Alarms.Any(a => a.Message.Contains("都退不了") && a.Message.Contains("车3")), "超过允许的层数：谁都不动，告警写明堵着的车");
        }
        await using (var s = await BeginAsync(null, [Down[3]], At(4, 4)))
        {
            s.Break(3);
            await s.UntilAsync(() => false, 60);
            check(!Done(s) && (await s.Runtime.QueryAsync()).Alarms.Any(a => a.Message.Contains("退路被车3 挡住（有故障")), "退路被故障车挡住：不动它，告警写明是哪台车");
        }
    }

    /// <summary>避让统计、软单向（设计第 10 节）</summary>
    private static async Task OneWayAsync(Action<bool, string> check)
    {
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line2[0]);
            await s.AddAsync(2, Line[0]);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], requestId: "A");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Line2[1], requestId: "B");
            await s.UntilAsync(() => s.Cell(1) == Line[1] && s.Cell(2) == Line2[1]);
            await s.UntilAsync(() => false, 2);
            var stats = await s.Runtime.DrainEvasionStatsAsync();
            check(stats.Sum(x => x.Evades) >= 1 && stats.Sum(x => x.HeadOn) >= 1 && stats.Sum(x => x.DelaySeconds) > 0, $"避让统计：按路段记下退让次数、相向次数和耽误秒数（{string.Join("；", stats.Where(x => x.Evades > 0))}）");
            check((await s.Runtime.DrainEvasionStatsAsync()).Count == 0, "避让统计：取走后从头计");
        }
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line2[0]);
            await s.AddAsync(2, Line[0]);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], requestId: "A");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Line2[1], requestId: "B");
            await s.UntilAsync(() => s.Cell(1) == Line[1] && s.Cell(2) == Line2[1]);
            var (store, co) = s.StartDispatch(null, [(Line[0], Line[1])]);
            await s.RunAsync(() => false, 65);
            await co.StopAsync();
            var rows = await store.LoadEvasionStatsAsync(new DateTime(2026, 12, 20));
            check(rows.Sum(r => r.Stat.Evades) >= 1 && rows.All(r => !r.OneWay), "避让统计：每分钟写进作业库");
            check(co.AlarmsSnapshot().Any(a => a.Contains("软单向") && a.Contains("不能启用")), "软单向配置：路段不是两头都通的直轨道时不启用，并提示");
        }

        // 一圈轨道：上面一段 x=1~5，下面一段绕过去多走 4 格
        const int W2 = 7;
        bool Track(int i) => i / W2 is 0 or 2 || i % W2 is 0 or W2 - 1;
        var ring = new SiteMap(W2, 3, Enumerable.Range(0, W2 * 3).Select(i => new CellMeta(i, i % W2, i / W2, Track(i) ? CellType.Road : CellType.Wall)).ToArray(), Layers: [1]);
        async Task<bool> TopAsync(int from, int to, Dictionary<int, bool> oneWay)
        {
            var io = new TestVehicles();
            await using var rt = new SiteRuntime(ring, [new FourWayModelAdapter("m")], io, io, new TestClock());
            await rt.RegisterVehicleAsync(1, "m", new Pose(1, from, TravelAxis.Main));
            io.Report(1, null, new Pose(1, from, TravelAxis.Main));
            await rt.SetOneWayAsync(oneWay);
            await rt.SubmitMoveAsync(MoveAdmission.Manual, 1, to, requestId: "M");
            return (await rt.QueryAsync()).Routes.Single().Route.Poses.Any(p => p.CellIdx == 3);
        }
        check(await TopAsync(6, 0, []) && !await TopAsync(6, 0, new() { [1] = true }) && await TopAsync(0, 6, new() { [1] = true }), "软单向：逆向绕开走，顺向照走，不启用时没有影响");
        check(await TopAsync(4, 2, new() { [1] = true }), "软单向：只加代价不禁止，绕不划算时照样逆行");

        var day = new DateTime(2026, 12, 21);
        // 预留货位建议：路段 = 两条层间线中间的那格轨道，旁边最近的通道口是 x=5 下面那条
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, Up[0][0]);
            var (store, co) = s.StartDispatch(null);
            var today = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc).ToLocalTime().Date;
            var hot = new SegmentStat(At(6, 4), Evades: 10, DelaySeconds: 400, NoSpot: 8);
            await store.AddEvasionStatsAsync(today, [.. Enumerable.Range(1, 3).Select(i => new SegmentDay(today.AddDays(-i), hot, false))]);
            await s.RunAsync(() => false, 3);
            await co.StopAsync();
            var advice = (await store.LoadEvasionStatsAsync(today)).Where(r => r.Advice is not null).ToList();
            check(advice is [{ Advice: var text }] && text == $"reserve:Cell{Down[3][0]}" && co.AlarmsSnapshot().Any(a => a.Contains("预留货位")), $"预留货位：每天耽误多、又没有空位可退，建议旁边最近的通道口（{string.Join("，", advice)}）");
        }
        List<SegmentDay> Days(int from, int n, SegmentStat s, bool on = false) => [.. Enumerable.Range(from, n).Select(i => new SegmentDay(day.AddDays(i), s, on))];
        string Judge(List<SegmentDay> rows, double? detour, Dictionary<int, bool>? on = null)
        {
            var (suggest, stop) = SegmentAdvisor.OneWay(rows, _ => detour, on ?? []);
            return string.Join(",", suggest.Select(v => $"建议{(v.Forward ? "正" : "反")}").Concat(stop.Select(_ => "停用")));
        }
        var busy = new SegmentStat(1, Evades: 10, DelaySeconds: 600, HeadOn: 10, Forward: 200, Backward: 20);
        check(Judge(Days(0, 3, busy), 10) == "建议正" && Judge(Days(0, 3, busy with { Forward = 20, Backward = 200 }), 10) == "建议反", "软单向建议：相向退让耽误得比绕行多才建议，方向取车多的一边");
        var full = new SegmentStat(1, Evades: 10, DelaySeconds: 400, NoSpot: 5);
        int Reserve(int n, SegmentStat x) => SegmentAdvisor.Reserve(Days(0, n, x), 300).Count;
        check(Reserve(3, full) == 1 && Reserve(2, full) == 0 && Reserve(3, full with { DelaySeconds = 300 }) == 0 && Reserve(3, full with { NoSpot = 4 }) == 0, "预留货位建议：不满 3 天、耽误不多、多半有空位可退的都不建议");
        check(Judge(Days(0, 3, busy), 40) == "" && Judge(Days(0, 2, busy), 10) == "" && Judge(Days(0, 3, busy with { HeadOn = 0 }), 10) == "" && Judge(Days(0, 3, busy), null) == "", "软单向建议：绕行更亏、不满 3 天、没有相向、绕不过去都不建议");
        var on = new Dictionary<int, bool> { [1] = true };
        check(Judge([.. Days(0, 3, busy), .. Days(3, 3, busy with { DelaySeconds = 100, Backward = 0 }, true)], 10, on) == "" && Judge([.. Days(0, 3, busy), .. Days(3, 3, busy with { DelaySeconds = 500, Backward = 0 }, true)], 10, on) == "停用", "软单向启用后：变好就留着，比启用前更差就停用");
    }

    /// <summary>谁退让：退让负担小的退（设计第 4 节）</summary>
    private static async Task BurdenAsync(Action<bool, string> check)
    {
        // 两台车各停在一条层间线的里格，都要去对方那条线，谁都能退。返回退让过的车
        async Task<(bool Done, string Evaded)> SwapLinesAsync(int[] loaded, int priority1 = 0, int priority2 = 0)
        {
            int[] free = [Down[0][0], Down[1][0], Down[2][0], Down[3][0]];   // 载货车能退进去的空货位
            await using var s = await Site.CreateAsync(Storage.Except(free));
            await s.AddAsync(1, Line2[0]);
            await s.AddAsync(2, Line[0]);
            foreach (int id in loaded) await s.LoadAsync(id);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], priority1, requestId: "A");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Line2[1], priority2, requestId: "B");
            bool done = await s.UntilAsync(() => s.Cell(1) == Line[1] && s.Cell(2) == Line2[1]);
            return (done, string.Join(",", s.Evaded.Order()));
        }
        check(await SwapLinesAsync([1]) == (true, "2") && await SwapLinesAsync([2]) == (true, "1"), "一空一载互相堵着：空车退，和车号无关");
        check(await SwapLinesAsync([1, 2], priority1: 2) == (true, "2") && await SwapLinesAsync([1, 2], priority2: 2) == (true, "1"), "两台都载货：按公式选，优先级低的退");

        // 空车在层间线里被堵着出不来，载货车在口上要进去
        await using var t = await Site.CreateAsync(Storage.Except([Down[3][0], Down[3][1]]));
        await t.AddAsync(1, At(1, 4));
        await t.LoadAsync(1);
        await t.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
        await t.AddAsync(2, Line[1]);
        await t.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
        bool ok = await t.UntilAsync(() => t.Cell(1) == Line[0] && t.Cell(2) == At(0, 4));
        // 同一条通道里头停着空车（如充满了要离桩），来车要去它旁边的格，堵在口上：来车去不了、它也出不来
        foreach (bool queued in new[] { false, true })
        {
            await using var c = await Site.CreateAsync(Storage);
            if (queued) await c.AddAsync(2, Line[0]);   // 车 1 一开始就算不出路线，停在口上排队
            await c.AddAsync(1, queued ? At(7, 4) : At(0, 4));
            await c.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], requestId: "IN");
            if (!queued) await c.AddAsync(2, Line[0]);  // 车 1 有路线，走到口上才停下
            int? exit = null;
            bool blocked = await c.UntilAsync(() => c.Cell(1) == At(7, 4), 30) && await c.Runtime.PickParkingAsync(2, null, null, null) is null;
            await c.UntilAsync(() => exit is not null, each: async () => exit = await c.Runtime.PickParkingAsync(2, null, null, null));
            check(blocked && c.Evaded.SetEquals([1]) && exit is int, $"里头的空车被{(queued ? "排队的" : "有路线的")}车堵着出不来：口上的车先退开（到 {c.Cell(1)}），它就能走了（{exit}）");
        }
        await using (var h = await Site.CreateAsync(Storage.Except([Down[3][0], Down[3][1], Down[2][0], Down[2][1]])))
        {
            await h.AddAsync(1, At(1, 4));
            await h.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
            await h.AddAsync(2, Line[1]);
            await h.LoadAsync(2);
            await h.UntilAsync(() => h.Cell(1) == At(7, 4), 30);
            check(await h.Runtime.PickParkingAsync(2, null, null, null) is null, "驮着货在层间线里等的车：口上堵着车，出不去");
            int? to = null;
            await h.UntilAsync(() => to is not null, each: async () => to = await h.Runtime.PickParkingAsync(2, null, null, null));
            check(h.Evaded.SetEquals([1]) && to is int, $"口上的车先退开（到 {h.Cell(1)}），驮货的车就能去空货位等（{to}）");
        }
        check(ok && t.Evaded.SetEquals([1]) && t.Visited.Contains((1, Down[3][1])), $"空车退不了：才轮到载货车退，退进空货位（车1 在 {t.Cell(1)}，车2 在 {t.Cell(2)}）");
    }

    /// <summary>提前清通道、途中接新单、换桩、走不了的车挡路（带派车执行器）</summary>
    private static async Task DispatchAsync(Action<bool, string> check)
    {
        var charging = new ChargingConfig(Enabled: true);
        await using (var s = await Site.CreateAsync([Down[0][4]], charger: Charger))
        {
            await s.AddAsync(1, At(6, 4));
            await s.AddAsync(2, Down[0][2]);   // 电量低、不接单的空闲车，停在取货通道里
            s.Soc[2] = 25;
            var (store, _) = s.StartDispatch(charging);
            await s.JobAsync("J1", Down[0][4], Line[1]);
            await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 5);
            check(store.Get("J1") is { Status: JobStatus.Dispatched, ClaimedBy: 1 } && store.All().Any(j => j.Kind == IntentKind.Relocation && j.ClaimedBy == 2), "通道里有空闲车：派车时就让它走，和来车同时出发，不用等下一轮");
            check(await s.RunAsync(() => s.Cell(1) == Down[0][4]) && !Down[0].Contains(s.Cell(2)), $"空闲车让出整条通道，来车到了取货位（车2 在 {s.Cell(2)}）");
        }
        await using (var s = await Site.CreateAsync([Down[3][1]]))
        {
            await s.AddAsync(1, Line2[0]);
            var (store, _) = s.StartDispatch(null);
            await s.PlanAsync([], []);
            check(await s.RunAsync(() => store.All().Any(j => j.Status == JobStatus.Dispatched) && s.Cell(1) != Line2[0], 20), "车正离开层间线去停点");
            await s.JobAsync("J1", Down[3][1], Line[1]);
            await s.RunAsync(() => store.Get("J1")!.Status != JobStatus.New, 4);
            check(store.Get("J1") is { Status: JobStatus.Dispatched, ClaimedBy: 1 } && store.All().Single(j => j.Kind == IntentKind.Relocation).Status == JobStatus.Cancelled, "让位途中来了新单：直接去做，不必先到停点");
            check(await s.RunAsync(() => s.Cell(1) == Down[3][1]), "途中改去取货：走到了取货位");
        }
        // 换桩（桩在主轨道东头）
        await using (var s = await Site.CreateAsync(Storage, charger: Charger))
        {
            await s.AddAsync(1, At(2, 4));
            await s.AddAsync(2, Charger);
            (s.Soc[1], s.Soc[2]) = (50, 50);
            var (store, _) = s.StartDispatch(charging);
            check(await s.RunAsync(() => store.All().Any(j => j.ClaimedBy == 2 && j.Status == JobStatus.InService), 20), "桩上的车在充电");
            s.Soc[1] = 15;
            bool ok = await s.RunAsync(() => s.Cell(1) == Charger && s.Cell(2) != Charger, 120);
            check(ok && Storage.Contains(s.Cell(2)), $"低电量换桩：桩上 50% 的车先出来停到货位，15% 的车再进去（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        }
        // 人工结束充电：离桩后不再自动回去闲充；再人工去充电就开回桩上
        await using (var s = await Site.CreateAsync(Storage, charger: Charger))
        {
            await s.AddAsync(2, Charger);
            s.Soc[2] = 50;
            var (store, co) = s.StartDispatch(charging with { IdleWaitLowSec = 0, IdleWaitHighSec = 0, EvalPeriodSeconds = 0.1, CooldownTicks = 1 });
            bool Charging() => store.All().Any(j => j.ClaimedBy == 2 && j.Kind == IntentKind.Charging && j.Status == JobStatus.InService);
            check(await s.RunAsync(Charging, 20), "人工结束充电：桩上的车在充电");
            var end = await co.EndChargeAsync(2, 0);
            check(end.Done && !Charging() && await s.RunAsync(() => s.Cell(2) != Charger && store.All().All(j => !JobRules.IsActive(j.Status)), 60), "人工结束充电：车离开了桩：" + end.Message);
            int parked = s.Cell(2);
            check(!await s.RunAsync(() => store.All().Any(j => JobRules.IsActive(j.Status)), 5) && s.Cell(2) == parked, "人工结束充电：电量 50% 停着也不自动回去充");
            var go = await co.GoChargeAsync(2);
            check(go.Done && await s.RunAsync(() => s.Cell(2) == Charger && s.Idle(2), 60), "人工去充电：开回桩上：" + go.Message);
            string job = store.All().Single(j => j.ClaimedBy == 2 && JobRules.IsActive(j.Status)).JobId;
            check(await co.EndChargeAsync(2, 0) is { Done: false } && store.Get(job)!.Status == JobStatus.Dispatched, "人工结束充电：刚到桩、还没开始充，稍后再结束");
            await co.ConfirmChargingStartedAsync(job, 0);   // 平时由业务桥在到桩后确认
            check(Charging() && (await co.EndChargeAsync(2, 0)).Done, "人工结束充电：开始充以后可以结束");
        }
        // 驮着货等的车（车 1）停的通道有别的单要用；它等的里侧那单在车 2 手上
        foreach (bool soon in new[] { true, false })
        {
            await using var s = await Site.CreateAsync([Down[1][4], Down[2][4], Down[3][4]]);
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            await s.AddAsync(3, Up[0][0]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("INNER", Line2[1], Down[0][4]);
            await s.JobAsync("OUTER", Line[1], Down[0][3]);
            await s.RunAsync(() => store.All().Count(j => j.Kind == IntentKind.Transport && j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 20);
            await s.PickedUpAsync(1, "OUTER");
            await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 60);
            int at = s.Cell(1);
            check(store.Get("OUTER")!.Status == JobStatus.PickedUp && Storage.Contains(at) && !Down[0].Contains(at), $"驮着货去空货位等里侧先放（车1 在 {at}）");
            if (soon) { await s.PickedUpAsync(2, "INNER"); await s.RunAsync(() => Down[0].Contains(s.Cell(2)), 60); }   // 里侧那单马上就放好
            await s.JobAsync("COMER", s.LaneOf(at)[^1], Line[1]);
            if (!soon)
            {
                bool left = await s.RunAsync(() => !s.LaneOf(at).Contains(s.Cell(1)) && store.Get("COMER")!.ClaimedBy == 3, 60);
                check(left, $"里侧那单还早：驮货车让开通道，别的车进去干活（车1 在 {s.Cell(1)}）");
                continue;
            }
            await s.RunAsync(() => s.Cell(2) == Down[0][4] && s.Idle(2), 30);
            check(s.Cell(1) == at && co.AlarmsSnapshot().Any(a => a.Contains("OUTER") && a.Contains("不让它来回跑")), $"里侧那单马上放好：不撵驮货车（车1 在 {s.Cell(1)}）");
            await s.DroppedAsync(2, "INNER");
            check(await s.RunAsync(() => s.Cell(1) == Down[0][3] && s.Idle(1), 60), "里侧放好后：直接去终点，没有白跑");
        }
        // 走不了的车挡住任务
        await using (var s = await Site.CreateAsync([Down[0][4]]))
        {
            await s.AddAsync(1, At(6, 4));
            await s.AddAsync(2, Down[0][1]);
            s.Break(2);
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("J1", Down[0][4], Line[1]);
            await s.RunAsync(() => false, 3);
            check(co.WaitsSnapshot().TryGetValue("J1", out var w) && w is { Code: "vehicle.blocking", RmsId: 2 } && store.Get("J1")!.Status == JobStatus.New && co.AlarmsSnapshot().Any(a => a.Contains("车 2") && a.Contains("挡住任务 J1")),
                "故障车停在取货通道里：立即提示车 2 挡住任务，不派车");
        }
        // 里侧等外侧先出库，外侧那单的车半路故障
        await using (var s = await Site.CreateAsync([Down[2][0], Down[2][4]]))
        {
            await s.AddAsync(2, Down[0][3]);
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("OUTER", Down[2][0], Line[1]);
            await s.RunAsync(() => store.Get("OUTER")!.Status == JobStatus.Dispatched, 5);
            await s.JobAsync("INNER", Down[2][4], Line2[1]);
            await s.RunAsync(() => false, 1);
            check(co.WaitsSnapshot().TryGetValue("INNER", out var a) && a.Code == "lane.wait_outbound", "里侧等外侧先出库");
            s.Break(2);
            await s.AddAsync(1, At(6, 4));
            await s.RunAsync(() => store.Get("OUTER")!.ClaimedBy == 1, 6);
            check(store.Get("OUTER") is { Status: JobStatus.Dispatched, ClaimedBy: 1 } && co.AlarmsSnapshot().Any(x => x.Contains("车 2") && x.Contains("挡住任务")), $"外侧那单的车故障、还没取货：立即提示，换一台车做（{store.Get("OUTER")!.Status} 车{store.Get("OUTER")!.ClaimedBy}；{string.Join("；", co.AlarmsSnapshot().TakeLast(6))}）");
        }
    }

    /// <summary>换桩分两档（设计第 7 节，纯策略）</summary>
    private static void Swap(Action<bool, string> check)
    {
        var t0 = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        bool Out(double coming, double on, double minutes, bool full = false)
        {
            var cfg = StrategyConfig.Default() with { Charging = new ChargingConfig(Enabled: true, MaxQueueLength: 0) };
            var a = World.Car(1, 1) with { Energy = new EnergySample(coming, t0, 1) };
            var b = World.Car(2, 1) with { Energy = new EnergySample(on, t0, 1), ActiveClaimJobId = full ? JobRules.FullChargePrefix + "2" : JobRules.ChargePrefix + "2", ActivePurpose = DispatchPurpose.Charging };
            var snap = World.Snap(t0, [a, b], []) with { Chargers = [new("C1", 1, b.Pose.CellIdx, TravelAxis.Cross, true, 2, 0)] };
            var r = new DefaultChargingPolicy(cfg).Advise(snap, new FakePlanner(), ChargingMemory.Empty with { ChargingSinceUtc = new Dictionary<int, DateTime> { [2] = t0.AddMinutes(-minutes) } });
            return r.Any(x => x is { RmsId: 2, Level: ChargingLevel.SwapOut });
        }
        check(Out(19, 45, 0) && !Out(19, 44, 60), "换桩：来车低于 20%，桩上的车到 45% 就让，不管充了多久");
        check(Out(25, 60, 10) && !Out(25, 59, 60) && !Out(25, 60, 9), "换桩：来车 20%～30%，桩上的车到 60% 又充够 10 分钟才让");
        check(!Out(25, 80, 60, full: true) && Out(19, 45, 0, full: true), "换桩：强制充满的只让给低于 20% 的车");
        check(!Out(35, 80, 60), "换桩：来车电量不低就不换");
    }

    private sealed class Site : IAsyncDisposable
    {
        public SiteRuntime Runtime = null!;
        private readonly TestVehicles _cars = new();
        private readonly TestClock _clock = new();
        public readonly HashSet<(int RmsId, int Cell)> Visited = [];
        public readonly HashSet<int> Evaded = [];                 // 临时退让过的车
        public readonly Dictionary<int, double> Soc = [];         // 没写的车 80%
        private InMemoryJobStore _store = null!;
        private DispatchCoordinator _co = null!;
        private TelemetryStore _telemetry = null!;
        private readonly List<JobRecord> _jobs = [];
        private int? _charger;
        public bool ReportIdle;                                   // 每拍替停着的车报空闲（带不带货按 _loaded）
        private readonly HashSet<int> _loaded = [];
        private readonly Dictionary<int, (Route Route, int At, int Granted)> _walking = [];
        private SiteMap _map = null!;
        private SiteSnapshot _snap = null!;

        public static async Task<Site> CreateAsync(IEnumerable<int> goods, EvasionConfig? evasion = null, int? charger = null)
        {
            HashSet<int> road = [.. Row(0, 8), .. Line, .. Line2, At(7, 1), At(5, 1)];
            var cells = Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, i == charger ? CellType.Charger : road.Contains(i) ? CellType.Road : Storage.Contains(i) ? CellType.Cell : CellType.Wall,
                Storage.Contains(i) ? EdgeMask.Vertical : EdgeMask.All)).ToArray();
            var map = new SiteMap(W, H, cells, Layers: [1], Facilities: [.. new[] { 7, 5 }.Select(x => new FacilityResource(ResourceKind.Lift, x, $"L{x}", [new(1, At(x, 1))], LiftSecPerLayer: 5, LiftFixedSec: 5))], Evasion: evasion,
                Lanes: [new Lane(21, 1, Line, TravelAxis.Cross), new Lane(22, 1, Line2, TravelAxis.Cross), .. Up.Select((x, i) => new Lane(i + 1, 1, x, TravelAxis.Cross, DeadEnd: true)), .. Down.Select((x, i) => new Lane(i + 11, 1, x, TravelAxis.Cross, DeadEnd: true))]);
            var s = new Site { _map = map, _charger = charger };
            s.Runtime = new SiteRuntime(map, [new FourWayModelAdapter("m")], s._cars, s._cars, s._clock);
            await s.Runtime.SetInitialGoodsStateAsync(goods);
            return s;
        }

        public Task PlanAsync(IEnumerable<int> active, IEnumerable<int> pending, IEnumerable<int>? reserved = null) =>
            Runtime.SetTrafficPlanAsync(new TrafficPlan(active.ToHashSet(), pending.ToHashSet(), (reserved ?? []).ToHashSet()));

        public int Cell(int id) => _snap.Vehicles.Single(v => v.RmsId == id).LastConfirmed.CellIdx;
        public bool Idle(int id) => _snap.Vehicles.Single(v => v.RmsId == id).RouteId is null;
        public IReadOnlyList<int> LaneOf(int cell) => _map.Lanes!.First(l => l.Cells.Contains(cell)).Cells;

        public async Task AddAsync(int id, int cell)
        {
            await Runtime.RegisterVehicleAsync(id, "m", new Pose(1, cell, TravelAxis.Main));
            _cars.Report(id, null, new Pose(1, cell, TravelAxis.Main));
            _snap = await Runtime.QueryAsync();
        }

        public void Break(int id) => _cars.Break(id);

        public async Task LoadAsync(int id) { _cars.Load(id); _snap = await Runtime.QueryAsync(); }

        /// <summary>一拍一拍走：有许可的车每拍走一步，到末步报完成；默认最多 5 分钟</summary>
        public async Task<bool> UntilAsync(Func<bool> done, int ticks = 300, Func<Task>? each = null)
        {
            for (int i = 0; i < ticks && !done(); i++)
            {
                _clock.Advance(1000);
                foreach (var v in _snap.Vehicles.Where(v => v.RouteId is not null))
                {
                    var route = _snap.Routes.First(r => r.Route.RouteId == v.RouteId).Route;
                    // 半路换了路线：先把旧路线已放行的格走完
                    if (_walking.TryGetValue(v.RmsId, out var old) && old.Route.RouteId != v.RouteId && old.At < old.Granted)
                    {
                        _cars.Report(v.RmsId, old.Route.RouteId, old.Route.Poses[old.At + 1]);
                        Visited.Add((v.RmsId, old.Route.Poses[old.At + 1].CellIdx));
                        _walking[v.RmsId] = old with { At = old.At + 1 };
                        continue;
                    }
                    if (v.ConfirmedStep < v.GrantedStep) { _cars.Report(v.RmsId, v.RouteId, route.Poses[v.ConfirmedStep + 1]); Visited.Add((v.RmsId, route.Poses[v.ConfirmedStep + 1].CellIdx)); }
                    else if (v.ConfirmedStep == route.LastStep) _cars.Finish(v.RmsId, route.RouteId, route.LastStep);
                }
                await Runtime.PumpAsync();
                var ks = await Runtime.QueryAsync();
                foreach (var v in ks.Vehicles.Where(v => v.RouteId is not null && !(_walking.TryGetValue(v.RmsId, out var w) && w.Route.RouteId != v.RouteId && w.At < w.Granted)))
                    _walking[v.RmsId] = (ks.Routes.First(r => r.Route.RouteId == v.RouteId).Route, v.ConfirmedStep, v.GrantedStep);
                if (each is not null) await each();
                _snap = await Runtime.QueryAsync();
                Evaded.UnionWith(_snap.Vehicles.Where(v => v.ContinuationGoal is not null).Select(v => v.RmsId));
            }
            return done();
        }

        /// <summary>带派车执行器跑，返回作业库</summary>
        public async Task<InMemoryJobStore> DispatchAsync(Func<bool> done, int ticks = 120)
        {
            var (store, _) = StartDispatch(null);
            await RunAsync(() => done() && store.All().All(j => j.Status == JobStatus.Completed), ticks);
            return store;
        }

        public (InMemoryJobStore Store, DispatchCoordinator Co) StartDispatch(ChargingConfig? charging, IReadOnlyList<(int, int)>? oneWay = null)
        {
            _store = new InMemoryJobStore("s");
            _telemetry = new TelemetryStore();
            var cfg = StrategyConfig.Default(_map.ConfigVersion);
            if (charging is not null) cfg = cfg with { Charging = charging with { MaxQueueLength = 0 } };
            var builder = new StrategySnapshotBuilder("s", Runtime, _map, () => cfg, _store, _telemetry, [], _charger is int c ? [new ChargerConfig("C1", 1, c, TravelAxis.Main)] : [], () => _clock.UtcNow, Runtime.UtcOfTick(0));
            _co = new DispatchCoordinator("s", cfg, _map, new Dictionary<string, IVehicleAdapter> { ["m"] = new FourWayModelAdapter("m") }, _store, new KernelMoveGateway(Runtime), builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => _clock.UtcNow) { OneWay = oneWay ?? [], TasksOfJob = TasksAsync };
            return (_store, _co);
        }

        /// <summary>下一单（同桥接：同时告诉执行器出入库计划）</summary>
        public async Task JobAsync(string id, int from, int to)
        {
            var j = new JobRecord { JobId = id, Kind = IntentKind.Transport, Pickup = new PoseGoal(1, from), Dropoff = new PoseGoal(1, to), OrderTimeUtc = _clock.UtcNow, Abortable = true };
            await _store.AddAsync(j);
            _jobs.Add(j);
            Dictionary<int, PlannedCargo> Plan(Func<JobRecord, int> cell) => _jobs.Where(x => Storage.Contains(cell(x))).ToDictionary(cell, x => new PlannedCargo(x.JobId, x.OrderTimeUtc.ToLocalTime()));
            _co.SetPlanned(Plan(x => x.Dropoff.CellIdx), Plan(x => x.Pickup.CellIdx));
        }

        /// <summary>取完货、放完货（同桥接：车况先报上来，再告诉执行器）</summary>
        public async Task PickedUpAsync(int id, string job) { _loaded.Add(id); _cars.Load(id); Idle(); await _co.ConfirmPickupAsync(job, (await Runtime.QueryAsync()).NowTick); }
        public async Task DroppedAsync(int id, string job)
        {
            _loaded.Remove(id); _cars.Load(id, false); Idle();
            await Runtime.SetGoodsStateAsync(Cell(id), true);
            await _co.ConfirmDropoffAsync(job, (await Runtime.QueryAsync()).NowTick);
        }
        private void Idle() { foreach (var v in _snap.Vehicles.Where(v => v.RouteId is null)) _cars.Idle(v.RmsId, v.LastConfirmed.CellIdx, _loaded.Contains(v.RmsId)); }
        private Task<IReadOnlyList<DeviceTask>> TasksAsync(string job) => Task.FromResult<IReadOnlyList<DeviceTask>>(_store.Get(job)?.ClaimedBy is int r
            ? [new DeviceTask(1, r, "R", 1, DeviceTaskKind.Straight, 0, 1, Cell(r), Cell(r), TravelAxis.Main, DeviceTaskStatus.Completed, _clock.UtcNow)] : []);

        /// <summary>带派车执行器跑；充电位上的车到了就算开始充</summary>
        public Task<bool> RunAsync(Func<bool> done, int ticks = 200) => UntilAsync(done, ticks, async () =>
        {
            if (ReportIdle) Idle();
            var ks = await Runtime.QueryAsync();
            foreach (var v in ks.Vehicles) _telemetry.Report(v.RmsId, Soc.GetValueOrDefault(v.RmsId, 80), _clock.UtcNow, _clock.UtcNow.Ticks);
            await _co.TickAsync(ks.NowTick);
            await _co.CurrentRound;
        });

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }
}

sealed class TestClock : IClock
{
    public DateTime UtcNow { get; private set; } = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
    public void Advance(int ms) => UtcNow = UtcNow.AddMilliseconds(ms);
}

sealed class TestVehicles : IVehicleCommandPort, IVehicleEventPort
{
    private long _seq;
    public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) { TaskProgress?.Invoke(new(rmsId, route.RouteId, KernelTaskStatus.Accepted)); return Task.CompletedTask; }
    public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
    public Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) => Task.CompletedTask;
    public void Report(int id, string? route, Pose pose) => PositionChanged?.Invoke(new(id, route, ++_seq, null, PositionSource.CellArrival, pose));
    public void Finish(int id, string route, int step) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Completed, step));
    public void Break(int id) => Faulted?.Invoke(new(id, "T1", "测试故障"));
    public void Load(int id, bool on = true) => Telemetry?.Invoke(new(id, 80, on ? LoadState.Loaded : LoadState.Empty));
    public void Idle(int id, int cell, bool carrying) => IdleConfirmed?.Invoke(new(id, cell, true, carrying, carrying));
    public event Action<VehicleIdleConfirmed>? IdleConfirmed;
    public event Action<VehiclePositionEvent>? PositionChanged;
    public event Action<VehicleTaskProgress>? TaskProgress;
    public event Action<VehicleTelemetry>? Telemetry;
#pragma warning disable CS0067
    public event Action<VehicleOffline>? Offline;
    public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;
    public event Action<VehicleFaulted>? Faulted;
    public event Action<VehicleOnline>? Online;
#pragma warning restore CS0067
}
