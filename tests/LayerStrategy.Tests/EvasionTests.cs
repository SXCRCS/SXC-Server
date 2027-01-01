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
static partial class EvasionTests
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
            var p = await s.Runtime.PickParkingAsync(1, null, null);
            check(p is int c && Storage.Contains(c), $"空车：库存全满时停到货底下（{p}）");
            await s.LoadAsync(1);
            check(await s.Runtime.PickParkingAsync(1, null, null) is null, "载货车：没有空货位时不选（久停不停轨道）");
            await s.Runtime.SetGoodsStateAsync(Down[1][0], false);
            check(await s.Runtime.PickParkingAsync(1, null, null) == Down[1][0], "载货车：能停进通道口的空货位，通道里面有货也行");
            await s.Runtime.SetGoodsStateAsync(Down[1][0], true);
            await s.Runtime.SetGoodsStateAsync(Down[1][2], false);
            check(await s.Runtime.PickParkingAsync(1, null, null) is null, "载货车：被外侧的货挡住的空货位不选");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            int near = (await s.Runtime.PickParkingAsync(1, null, null))!.Value;
            await s.PlanAsync(active: [], pending: [], reserved: [near]);
            var other = await s.Runtime.PickParkingAsync(1, null, null);
            check(other is int o && Storage.Contains(o) && o != near, $"预留货位最后才用：它最近，也先选别的货位（预留 {near}，选了 {other}）");
            await s.PlanAsync(active: Storage.Except([near]), pending: [], reserved: [near]);
            check(await s.Runtime.PickParkingAsync(1, null, null) == near, "别的货位都不能停：才用预留货位");
            await s.AddAsync(2, near);
            check(await s.Runtime.PickParkingAsync(1, null, null) is null, "预留货位也有车：不选，也不进有车的通道");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            var rest = Storage.Except(Down[1]).Except(Up[0]).ToArray();
            await s.PlanAsync(active: rest, pending: Down[1]);
            var p = await s.Runtime.PickParkingAsync(1, null, null);
            check(p is int c && Up[0].Contains(c), $"正在做的任务的通道不停、待派任务的通道尽量不停，宁可走远一点（{p}）");
            await s.PlanAsync(active: [.. rest, .. Up[0]], pending: Down[1]);
            check(await s.Runtime.PickParkingAsync(1, null, null) is int q && Down[1].Contains(q), "别处都不能停时，才停到待派任务的通道");
            check(await s.Runtime.PickParkingAsync(1, null, Down[1].ToHashSet()) is null, "再指定不能停的格：没有点时返回空，不停轨道、路口、层间线");
        }
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            await s.AddAsync(2, At(6, 4));
            int a = (await s.Runtime.PickParkingAsync(1, null, null))!.Value;
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, a, requestId: "A");
            int b = (await s.Runtime.PickParkingAsync(2, null, null))!.Value;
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

        // 两台各停在一条层间线里，都要去对方那条线：里面的车不许让，两单都接就永远解不开，所以后下的那单不接
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line2[0]);
            await s.AddAsync(2, Line[0]);
            var res = await s.SubmitAsync((1, Line[1], 0), (2, Line2[1], 0));
            int no = res[0].Queued ? 2 : 1, yes = 3 - no;   // 两单几乎同时下，哪单先算完不一定
            check(res[yes - 1].Queued && res[no - 1] is { Accepted: false, Queued: false } && res[no - 1].Message.Contains($"车{yes}"), $"互换层间线：先到的排队，后到的不接，说明会和车 {yes} 互相堵死（{res[no - 1].Message}）");
            int Goal(int id) => id == 1 ? Line[1] : Line2[1];
            check(await s.UntilAsync(() => s.Cell(yes) == Goal(yes), 60) && s.Evaded.Count == 0, $"互换层间线：没有任务的车 {no} 开出来，车 {yes} 走到终点，都没有临时让路（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
            check((await s.SubmitAsync((no, Goal(no), 0)))[0] is { Accepted: true } or { Queued: true } && await s.UntilAsync(() => s.Cell(no) == Goal(no), 60), "互换层间线：开出来以后再下，照常走到");
        }

        // ---------- 取放货时通道归这台车 ----------
        await using (var s = await Site.CreateAsync([Down[0][4]]))
        {
            await s.AddAsync(1, At(2, 4));
            await s.AddAsync(2, At(6, 4));
            await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J1", requestId: "PICK", claimVersion: 1);
            check(await s.UntilAsync(() => s.Cell(1) == Down[0][4] && s.Idle(1)), "取货：车到了通道最里面，没有路线，正在取货");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[0][1], requestId: "ENTER");
            await s.UntilAsync(() => Down[0].Contains(s.Cell(2)), 20);
            string? route = await s.RouteAsync(2);
            int logs = (await s.Runtime.QueryAsync()).Alarms.Count;
            await s.UntilAsync(() => Down[0].Contains(s.Cell(2)), 60);
            check(!Down[0].Contains(s.Cell(2)), $"取货没做完：别的车进不了这条通道（车2 在 {s.Cell(2)}）");
            check(s.Evaded.Count == 0 && await s.RouteAsync(2) == route && (await s.Runtime.QueryAsync()).Alarms.Count == logs, "前车在取货：后面的车等 60 拍也不换路、不让路，叫都不叫");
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
        await CycleAsync(check);
        await RingAsync(check);
        await SwapJobsAsync(check);
        await RandomAsync(check);
        PutBack(check);
        await ReserveAsync(check);
        await JamAsync(check);
        await JamChargeAsync(check);
        await StallAsync(check);
        await UnknownAsync(check);
        await OutwardAsync(check);
        await LiftAsync(check);
        await FollowAsync(check);
        await TwoInLaneAsync(check);
        await OneByOneAsync(check);
        await RefusedAsync(check);
        await HoldAsync(check);
        await LaterInnerAsync(check);
        await BlockedOnWayAsync(check);
        await FullButBlockedAsync(check);
        await WaitOnTrackAsync(check);
        await SameSlotTwiceAsync(check);
        await BusyLaneAsync(check);
        await OneWayAsync(check);
        await DispatchAsync(check);
        await CannotYieldAsync(check);
        await YieldFaultAsync(check);
        foreach (var run in JamCases(check)) await run();
        foreach (var run in IsolationCases(check)) await run();
        foreach (var run in ScanCases(check)) await run();
        Swap(check);
    }

    /// <summary>空闲车占着别的单的终点、让不开：当场在任务上提示是哪台车、为什么让不开，只提示不报警；场上一空出来它自己走，提示跟着消失</summary>
    public static async Task CannotYieldAsync(Action<bool, string> check)
    {
        foreach (var (soc, code) in new[] { (25.0, "endpoint.no_spot"), (3.0, "endpoint.low_power") })
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, Down[0][4]);
            s.Soc[1] = soc;   // 电量低，自己不接单；低于关机保护线就动不了
            int[] others = [Up[0][2], Up[1][2], Up[2][2], Down[1][0], Down[2][0], Down[3][0]];   // 别的通道口都停着坏车，没有能停的点
            for (int i = 0; i < others.Length; i++) { await s.AddAsync(11 + i, others[i]); s.Break(11 + i); }
            s.ReportIdle = true;
            var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true));
            await s.JobAsync("J1", Line[1], Down[0][4]);
            string Hint() => co.WaitsSnapshot().TryGetValue("J1", out var w) ? $"{w.Code} 车{w.RmsId}" : "没有提示";
            await s.RunAsync(() => Hint() == $"{code} 车1", 10);
            check(s.Cell(1) == Down[0][4] && Hint() == $"{code} 车1", $"空闲车占住终点让不开：当场提示原因（{Hint()}）");
            await s.RunAsync(() => false, 90);
            check(Hint() == $"{code} 车1" && s.Alarms(co, "请人工移车") == 0 && s.Alarms(co, "让不开") == 1, $"一直让不开：提示一直在，不报请人工，日志只记一条（{Hint()}，日志 {s.Alarms(co, "让不开")} 条）");
            if (code != "endpoint.no_spot") continue;
            await s.RegisterAsync(11, At(0, 4));
            s.Break(11);   // 挪到主轨道头上，仍然是坏车，不来抢这条通道
            await s.RunAsync(() => Up[0].Contains(s.Cell(1)), 40);
            await s.RunAsync(() => false, 2);
            check(Up[0].Contains(s.Cell(1)) && !Hint().StartsWith("endpoint."), $"场上空出一条通道：它自己让开，提示跟着消失（车1 在 {s.Cell(1)}，{Hint()}）");
        }
    }

    /// <summary>两台空闲车各占着一张单的终点；给 1 号车选停点每次都出错，2 号车照样让开</summary>
    public static async Task YieldFaultAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Down[0][4]);
        await s.AddAsync(2, Down[1][4]);
        s.Soc[1] = s.Soc[2] = 25;   // 自己不接单
        s.ReportIdle = true;
        var (_, co) = s.StartDispatch(new ChargingConfig(Enabled: true), broken: 1);
        await s.JobAsync("J1", Line[1], Down[0][4]);
        await s.JobAsync("J2", Line2[1], Down[1][4]);
        bool moved = await s.RunAsync(() => !Down[1].Contains(s.Cell(2)), 60);
        check(moved && s.Cell(1) == Down[0][4], $"给一台空闲车找停点一直出错，别的空闲车照常让位（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        check(s.Alarms(co, "处理出错") == 1, $"空闲车让位一直出错：同一个原因只记一次日志（{s.Alarms(co, "处理出错")} 条）");
    }

    /// <summary>通道一次只进一台，口上的车占着通道、等里头的车往里走。里头的车已经在通道里，不用等通道，直接走；它一走开口上的车就跟上，成不了等待环</summary>
    private static async Task CycleAsync(Action<bool, string> check)
    {
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(4, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[2][1], requestId: "IN");
            await s.AddAsync(2, Down[2][2]);
            await s.PlanAsync([], [], pinned: [2]);   // 先不许内核叫它让，等口上的车到了再给它下单
            await s.UntilAsync(() => s.Cell(1) == Down[2][0], 30);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[2][4], requestId: "DEEPER");
            bool done = await s.UntilAsync(() => s.Cell(1) == Down[2][1] && s.Cell(2) == Down[2][4], 20);
            var alarms = (await s.Runtime.QueryAsync()).Alarms;
            int cycles = alarms.Count(a => a.Message.Contains("检测到等待环"));
            check(done && s.Evaded.Count == 0 && cycles == 0,
                $"同一条通道：里头的车直接走，它一走开口上的车就跟上，不用退、不用等（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，报环 {cycles} 次）");
        }
        // 两台停着互相堵路、谁都没处退：当拍就放宽停车限制（任务要用的通道也能临时停），不等
        await using (var s = await Site.CreateAsync(Storage.Except([.. Down[0], .. Down[1], Down[3][0], Down[3][1]]), charger: Charger))
        {
            await s.PlanAsync(active: Storage.Concat(Row(0, 7)), pending: []);
            await s.AddAsync(1, Down[0][0]);
            await s.AddAsync(2, Down[1][0]);
            await s.LoadAsync(1);
            await s.LoadAsync(2);
            s.ReportIdle = true;
            await s.SubmitAsync((1, Down[1][4], 0), (2, Down[0][4], 0));
            check((await s.Runtime.QueryAsync()).Vehicles.Any(v => v is { ContinuationGoal: not null, RouteId: not null }), "互相堵路没处退：两单刚下完，当场就有一台放宽停车限制去让路，一拍都没等");
            bool done = await s.UntilAsync(() => s.Cell(1) == Down[1][4] && s.Cell(2) == Down[0][4], 60);
            check(done && !s.Visited.Any(x => Line.Concat(Line2).Append(At(7, 1)).Append(At(5, 1)).Contains(x.Cell)), $"互相堵路没处退：一台先退到任务要用的通道里，两台都走到终点，也没进层间线、提升机格（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        }
    }

    /// <summary>停着的车连环堵路：每台都停在下一台要进的通道口上，两两之间并不互相堵</summary>
    private static async Task RingAsync(Action<bool, string> check)
    {
        foreach (bool loaded in new[] { true, false })
            foreach (int n in new[] { 3, 4 })
            {
                int[][] lanes = [Down[0], Down[1], Down[2], Up[0]];
                await using var s = await Site.CreateAsync([]);
                for (int i = 0; i < n; i++)
                {
                    await s.AddAsync(i + 1, i == 3 ? lanes[i][^1] : lanes[i][0]);
                    if (loaded) await s.LoadAsync(i + 1);
                }
                int Goal(int i) => (i + 1) % n is var k && k == 3 ? lanes[k][0] : lanes[k][^1];
                bool parked = (await s.SubmitAsync([.. Enumerable.Range(0, n).Select(i => (i + 1, Goal(i), 0))])).All(r => r.Queued);
                bool done = await s.UntilAsync(() => Enumerable.Range(0, n).All(i => s.Cell(i + 1) == Goal(i)), 200);
                check(parked && done && s.Evaded.Count > 0, $"{n} 台{(loaded ? "载货" : "空")}车停着连环堵路：让出一台，全部走到终点（退让过 {string.Join("、", s.Evaded.Order())}；停在 {string.Join("、", Enumerable.Range(1, n).Select(s.Cell))}）");
            }
    }

    /// <summary>两台都空着去取货、面对面堵着：掉头做对方的单更快，不让路，请派车层换</summary>
    private static async Task SwapJobsAsync(Action<bool, string> check)
    {
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, At(2, 4));
            await s.AddAsync(2, At(3, 4));
            MoveAdmission Pick(int segment) => new(MoveAuthority.Business, Segment: segment, Service: true);
            await Task.WhenAll(s.Runtime.SubmitMoveAsync(Pick(1), 1, Down[3][4], jobId: "J1", requestId: "P1", claimVersion: 1), s.Runtime.SubmitMoveAsync(Pick(1), 2, Down[0][4], jobId: "J2", requestId: "P2", claimVersion: 1));
            var jams = await s.Runtime.TakeJamsAsync();
            check(jams is [{ Swap: true }] && jams[0].Cars.SequenceEqual([1, 2]) && s.Evaded.Count == 0, $"都没取货、面对面：换任务比让路快，请派车层换（{string.Join("；", jams)}）");
            bool done = await s.UntilAsync(() => s.Cell(1) == Down[3][4] && s.Cell(2) == Down[0][4], 60);
            check(done && (await s.Runtime.TakeJamsAsync()).Count == 0, "派车层没换：不再问第二次，照常让路，都到取货位");
        }
        // 派车层收到以后：两张都放回，互相换过来做，不会又派回原来的车
        await using (var s = await Site.CreateAsync([Down[0][4], Down[3][4]]))
        {
            await s.AddAsync(1, At(1, 4));
            await s.AddAsync(2, At(6, 4));
            IReadOnlyList<JamReport> jam = [];
            var (store, co) = s.StartDispatch(null, jams: () => { var x = jam; jam = []; return x; });
            await s.JobAsync("J1", Down[0][4], Line[1]);
            await s.JobAsync("J2", Down[3][4], Line2[1]);
            await s.RunAsync(() => store.All().All(j => j.Status == JobStatus.Dispatched), 10);
            JobRecord[] Two() => [.. store.All().Where(j => j.Kind == IntentKind.Transport)];
            var before = Two().ToDictionary(j => j.JobId, j => j.ClaimedBy);
            jam = [new JamReport([1, 2], [1, 2], Swap: true)];
            await s.RunAsync(() => Two().All(j => j.Status == JobStatus.Dispatched && j.ClaimedBy != before[j.JobId]), 20);
            check(Two().All(j => j.Status == JobStatus.Dispatched && j.ClaimedBy != before[j.JobId]) && s.Alarms(co, "换过来做更快") == 2, $"换任务：两张都放回，换过来派（{string.Join("、", Two().Select(j => $"{j.JobId} 车{before[j.JobId]} 换成车{j.ClaimedBy}"))}）");
        }
    }

    /// <summary>随机跑：3 台车不停去各处，三分之一载货，2 个预留点。没有一台卡住，也不来回折腾；4、5 台也不卡住（种子是以前卡过的：给别人让路时又来了新请求，到了新终点还被叫回让路点）</summary>
    private static async Task RandomAsync(Action<bool, string> check)
    {
        var runs = await Task.WhenAll(Enumerable.Range(1, 6).Select(seed => RandomRunAsync(seed, cars: 3, ticks: 600)));
        check(runs.All(r => r.Stuck == 0), $"随机跑 6 组：没有车卡住（到终点 {string.Join("、", runs.Select(r => r.Arrived))} 次）");
        check(runs.All(r => r.MostEvades <= 4), $"随机跑 6 组：一趟路最多让 {runs.Max(r => r.MostEvades)} 次，不来回折腾");
        // 后 4 组：两台都在挨着的层间线里、计划互相穿插；让路两次时排着的新请求
        var crowded = await Task.WhenAll(new[] { (6, 4), (48, 4), (56, 5), (115, 5), (627, 5), (313, 6), (705, 6), (307, 6) }.Select(x => RandomRunAsync(x.Item1, x.Item2, ticks: 600)));
        check(crowded.All(r => r.Stuck == 0), $"一层 4~6 台车随机跑：没有车卡住（卡住 {string.Join("、", crowded.Select(r => r.Stuck))} 台，到终点 {string.Join("、", crowded.Select(r => r.Arrived))} 次）");
    }

    /// <summary>每台车到了就随机换个地方去。Stuck = 最后 200 拍没到过任何终点的车；MostEvades = 一趟路里让过最多几次</summary>
    public static async Task<(int Stuck, int Arrived, int MostEvades, double MaxPumpMs)> RandomRunAsync(int seed, int cars, int ticks, double loadedShare = 1.0 / 3)
    {
        var rnd = new Random(seed);
        int[] spare = [Up[1][2], Down[3][0]];
        await using var s = await Site.CreateAsync([]);
        await s.PlanAsync(active: [], pending: [], reserved: spare);
        int[] goals = [.. Storage.Except(spare).Append(Line[1]).Append(Line2[1])];
        var trip = new Dictionary<int, (int Goal, int Since, int Evades, bool Away, int Trips)>();
        for (int id = 1; id <= cars; id++)
        {
            await s.AddAsync(id, goals.Where(c => !Enumerable.Range(1, id - 1).Any(x => s.LaneOf(s.Cell(x)).Contains(c))).OrderBy(_ => rnd.Next()).First());
            if (rnd.NextDouble() < loadedShare) await s.LoadAsync(id);
            trip[id] = (s.Cell(id), 0, 0, false, 0);
        }
        int now = 0, most = 0;
        await s.UntilAsync(() => false, ticks, async () =>
        {
            now++;
            for (int id = 1; id <= cars; id++)
            {
                var t = trip[id];
                bool away = s.Away(id);
                if (away && !t.Away) most = Math.Max(most, t.Evades + 1);
                trip[id] = t = t with { Away = away, Evades = t.Evades + (away && !t.Away ? 1 : 0) };
                if (t.Trips > 0 && !s.Completed(id, $"T{t.Since}-{id}")) continue;   // 按请求完成算：到了的同一拍可能又被叫去让路
                int goal = goals.Where(c => c != t.Goal && trip.All(x => x.Value.Goal != c)).OrderBy(_ => rnd.Next()).First();
                trip[id] = (goal, now, 0, false, t.Trips + 1);
                await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, id, goal, requestId: $"T{now}-{id}");
            }
        });
        return (trip.Values.Count(t => now - t.Since > 200), trip.Values.Sum(t => t.Trips), most, s.MaxPumpMs);
    }

    /// <summary>堵死放回的兜底：挡路的车还挡着就不再派给同一台车，放回 3 次停派，让开了就恢复、次数清零</summary>
    private static void PutBack(Action<bool, string> check)
    {
        // 5 列：x=1 双通道深 6（两头通主轨道 y=0、y=7），x=3 单通道深 5（y=1 进）
        static int P(int x, int y) => y * 5 + x;
        int[] two = [.. Enumerable.Range(1, 6).Select(y => P(1, y))], one = [.. Enumerable.Range(1, 5).Select(y => P(3, y))];
        var lanes = new LaneOrder(new SiteMap(5, 8, Enumerable.Range(0, 40).Select(i => new CellMeta(i, i % 5, i / 5, i / 5 is 0 or 7 ? CellType.Road : two.Contains(i) || one.Contains(i) ? CellType.Cell : CellType.Wall,
            i / 5 is 0 or 7 ? EdgeMask.All : EdgeMask.Vertical)).ToArray(), Lanes: [new Lane(1, 0, two, TravelAxis.Cross), new Lane(2, 0, one, TravelAxis.Cross, DeadEnd: true)]));
        // ahead = 挡路的车接下来要走的格，没有就是停着没有路线
        SiteSnapshot Snap(int cell, VehicleState state = VehicleState.Idle, int[]? occupied = null, int rms1 = 0, int[]? ahead = null) => new(0, SiteRunState.Running,
            [new VehicleView(1, "m", VehicleState.Idle, new Pose(1, rms1, TravelAxis.Main), null, -1, -1, [rms1], null, 0, 0), new VehicleView(9, "m", state, new Pose(1, cell, TravelAxis.Main), ahead is null ? null : "R", ahead is null ? -1 : 0, 0, occupied ?? [cell], null, 0, 0)],
            ahead is null ? [] : [new RouteView(9, new Route("R", [.. ahead.Prepend(cell).Select(c => new Pose(1, c, TravelAxis.Main))], [], [], [], 0, 0, true), RouteStatus.Executing)], [], [], []);
        HashSet<int> way = [P(1, 0), P(2, 0), P(3, 0), one[0], one[1], one[2]];   // 取货通道是单通道；路从轨道进去
        var g = new PutBackGuard();
        void Add(int rms, SiteSnapshot ks) => g.Add("J", rms, [9], ks, way, lanes);
        void Look(SiteSnapshot ks) => g.Refresh(ks, _ => false);
        Add(1, Snap(one[1]));
        Look(Snap(one[1]));
        check(g.Barred("J")!.SetEquals([1]) && g.BlockedBy("J") == 9 && !g.Stopped("J"), "堵死放回：挡路的车没动，不再派给同一台车，别的车照派");
        Look(Snap(one[2]));
        check(g.Barred("J") is not null, "堵死放回：挡路的车在通道里往里挪了一格，还是堵着，不恢复");
        Look(Snap(one[3]));
        check(g.Barred("J") is not null, "堵死放回：挪到了路线以外、还在这条通道里，不恢复");
        Look(Snap(P(3, 0), occupied: [P(3, 0), one[0]]));
        check(g.Barred("J") is not null, "堵死放回：车头出了通道、车尾还压着口，不恢复");
        Look(Snap(P(2, 0)));
        check(g.Barred("J") is not null, "堵死放回：开出了通道但还停在去取货的路上，不恢复");
        Look(Snap(one[2], VehicleState.Fault));
        check(g.Barred("J") is not null, "堵死放回：挡路的车原地故障了，还是堵着，不恢复");
        Look(Snap(P(4, 7)));
        check(g.Barred("J") is null, "堵死放回：整车离开通道、也不在路上，恢复");
        foreach (var bad in new[] { VehicleState.Fault, VehicleState.Offline })
        {
            Add(1, Snap(one[1], bad));
            Look(Snap(one[1], bad));
            bool held = g.Barred("J") is not null;
            Look(Snap(one[1]));
            check(held && g.Barred("J") is null, $"堵死放回：挡路的车原来{(bad == VehicleState.Fault ? "故障" : "离线")}，好了以后能叫它让，恢复");
            g.Refresh(Snap(one[1]), _ => true);
        }
        Add(1, Snap(one[1])); Add(1, Snap(one[1])); Add(2, Snap(one[1]));
        Look(Snap(one[1]));
        check(g.Stopped("J") && g.Barred("J")!.SetEquals([1, 2]), "堵死放回：连着放回 3 次，停派");
        Look(Snap(one[2]));
        check(g.Stopped("J"), "堵死放回：停派以后，挡路的车在通道里挪一格不恢复");
        Look(Snap(P(4, 7)));
        check(!g.Stopped("J") && g.Barred("J") is null, "堵死放回：停派以后，挡路的车让开就恢复");
        Add(1, Snap(one[1])); Add(1, Snap(one[1]));
        check(!g.Stopped("J"), "堵死放回：恢复后次数从头计");
        g.Refresh(Snap(one[1]), _ => true);
        check(g.Barred("J") is null, "堵死放回：取到货就不再记");
        g.Add("J", 1, [], Snap(P(4, 7)), way, lanes);
        Look(Snap(P(4, 7)));
        check(g.Barred("J") is not null && g.BlockedBy("J") is null, "堵死放回：没有车挡、只是没有路，本层没变化就不派");
        Look(Snap(P(3, 7)));
        check(g.Barred("J") is null, "堵死放回：没有车挡的，本层一有变化就恢复");
        g.AddRing("K", 1, 9, Snap(one[1]), c => one.Contains(c) ? one : []);
        check(g.Barred("K")!.SetEquals([1]) && !g.Stopped("K"), "提升机口互相堵死：这一单先不派给这台车");
        Look(Snap(one[1], rms1: P(1, 0)));
        check(g.Barred("K") is null, "提升机口互相堵死：这台车自己开出来就能派了");

        // 双通道：来车从 y=0 那头进，要到 two[1]
        HashSet<int> deep = [P(2, 0), P(1, 0), two[0], two[1]];
        bool Barred(SiteSnapshot now) { g.Refresh(Snap(two[0]), _ => true); g.Add("J", 1, [9], Snap(two[0]), deep, lanes); Look(now); return g.Barred("J") is not null; }
        check(Barred(Snap(two[2])) && !Barred(Snap(two[4])), "双通道堵死放回：挡路的车停着没有路线，让开要走的格和旁边一格就恢复");
        check(Barred(Snap(two[4], VehicleState.Working, ahead: [two[3], two[2], two[1], two[0], P(1, 0), P(0, 0)])), "双通道堵死放回：挡路的车要从来车进来的这头出来，离得再远也不恢复");
        check(Barred(Snap(P(1, 0), VehicleState.Working, [P(1, 0), two[0]], ahead: [P(0, 0)])) && !Barred(Snap(P(0, 0), VehicleState.Working, ahead: [P(0, 1)])), "双通道堵死放回：迎面开出来的，等它整车到了主轨道才恢复");
        check(!Barred(Snap(two[4], VehicleState.Working, ahead: [two[5], P(1, 7), P(2, 7)])), "双通道堵死放回：挡路的车从另一头出去，让开就恢复");
    }

    /// <summary>预留避让点紧挨轨道、只有一格深（现场就是这样）：两台顶住时退进去，停稳后不挡轨道</summary>
    private static async Task ReserveAsync(Action<bool, string> check)
    {
        int spot = Down[3][0];
        await using var s = await Site.CreateAsync(Storage.Except([spot]));
        await s.PlanAsync(active: Storage.Except([spot]), pending: [], reserved: [spot]);
        await s.AddAsync(1, At(1, 4));
        await s.LoadAsync(1);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
        await s.AddAsync(2, Line[1]);
        await s.LoadAsync(2);
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
        bool done = await s.UntilAsync(() => s.Cell(1) == Line[0] && s.Cell(2) == At(0, 4), 60);
        check(done && s.Visited.Contains((1, spot)), $"预留避让点：两台载货车顶住，口上的退进一格深的预留点，另一台从它面前的轨道开过去（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
    }

    /// <summary>去取货的路被堵死：停下来当拍就放回待派，不数秒；堵路的是空闲车，叫它让开，任务不放回</summary>
    private static async Task JamAsync(Action<bool, string> check)
    {
        foreach (bool dead in new[] { true, false })
        {
            await using var s = await Site.CreateAsync([Down[2][4]]);
            await s.AddAsync(1, At(7, 4));
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("J1", Down[2][4], Line2[1]);
            await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 10);
            await s.AddAsync(2, At(4, 4));   // 刚派出、还没放行：半路冒出一台车，占着唯一的路
            if (dead) s.Break(2);
            int stopped = 0;
            bool back = await s.RunAsync(() =>
            {
                if (s.Cell(1) == At(6, 4) || s.Cell(1) == At(5, 4)) stopped++;   // 停在车 2 前面过了几拍
                return store.Get("J1")!.Status != JobStatus.Dispatched || s.Cell(1) == Down[2][4];
            }, 80) && s.Cell(1) != Down[2][4];
            if (dead) check(back && stopped <= 3 && s.Alarms(co, "堵死") == 1, $"故障车堵在去取货的路上：车 1 走到它前面当拍就放回待派（在它前面 {stopped} 拍，车1 在 {s.Cell(1)}）");
            else check(!back && s.Alarms(co, "放回待派") == 0, $"堵路的是空闲车：当场叫它让开，任务不放回，车 1 到了取货位（{s.Cell(1)}）");
            if (!dead) continue;
            // 挡路的车没动：不再派给同一台车，任务上提示被谁堵；它走开了才再派
            await s.RunAsync(() => false, 70);
            check(store.Get("J1")!.Status == JobStatus.New && s.Alarms(co, "堵死") == 1 && co.WaitsSnapshot().TryGetValue("J1", out var w) && w.RmsId == 2, $"挡路的车没动：过了 70 拍也不再派给同一台车，任务上提示被车 2 堵住（放回 {s.Alarms(co, "堵死")} 次，{store.Get("J1")!.Status}）");
            await s.RegisterAsync(2, At(3, 4));   // 故障车往前挪了一格，还在去取货的路上
            s.Break(2);
            await s.RunAsync(() => false, 10);
            check(store.Get("J1")!.Status == JobStatus.New && s.Alarms(co, "堵死") == 1, $"挡路的车挪了一格还堵着：不派（放回 {s.Alarms(co, "堵死")} 次，{store.Get("J1")!.Status}）");
            await s.RegisterAsync(2, Down[0][4]);   // 人把故障车弄走
            check(await s.RunAsync(() => s.Cell(1) == Down[2][4], 80), $"挡路的车走开后：马上接着派，车 1 到了取货位（{s.Cell(1)}）");
        }
    }

    /// <summary>去充电的路被堵死：放回一次就先不去，不会隔几秒又建一张同样的充电单；挡路的车走了再去</summary>
    private static async Task JamChargeAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([], charger: Charger);
        await s.AddAsync(1, At(2, 4));
        await s.AddAsync(2, At(5, 4));
        s.Break(2);
        s.Soc[1] = 15;
        var (store, _) = s.StartDispatch(new ChargingConfig(Enabled: true, EvalPeriodSeconds: 0.1, CooldownTicks: 1));
        await s.RunAsync(() => false, 60);
        int tries = store.All().Count(j => j.Kind == IntentKind.Charging);
        check(tries == 1 && !store.All().Any(j => JobRules.IsActive(j.Status)), $"去充电的路被故障车堵死：60 拍里只试过 {tries} 次，不来回建充电单");
        await s.RegisterAsync(2, Down[0][4]);
        check(await s.RunAsync(() => s.Cell(1) == Charger, 60), $"挡路的车走了：接着去充电（车1 在 {s.Cell(1)}）");
    }

    /// <summary>车该动没动、该报没报：先只写日志，再等 30 拍才转故障报警</summary>
    private static async Task StallAsync(Action<bool, string> check)
    {
        // 有路可走却没往前走：只提示，不报警；接着走提示就没了
        await using (var s = await Site.CreateAsync([Down[2][4]]))
        {
            await s.AddAsync(1, At(7, 4));
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("J1", Down[2][4], Line2[1]);
            await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 10);
            s.Hold.Add(1);
            string? Hint() => co.WaitsSnapshot().TryGetValue("J1", out var w) ? $"{w.Code}:{w.RmsId}" : null;
            check(await s.RunAsync(() => Hint() is not null, 40) && Hint() == "traffic.stalled:1", $"有路却不走：任务上提示车没往前走（{Hint()}）");
            check(await s.StalledAsync() is (0, 0, > 0), $"有路却不走：只写日志，不报警（{await s.StalledAsync()}）");
            s.Hold.Clear();
            check(await s.RunAsync(() => s.Cell(1) == Down[2][4], 60) && Hint() is null, $"有路却不走：接着走以后提示消失（{Hint()}）");
        }
        // 到终点没报完成、取消后说不清停在哪：前 10 拍那次只写日志，再等 30 拍转故障报警
        foreach (bool cancel in new[] { false, true })
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(7, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 4), requestId: "GO");
            await s.UntilAsync(() => s.Cell(1) == At(cancel ? 4 : 1, 4));
            if (cancel)
            {
                await s.Runtime.ManualAsync(new ManualCommand.CancelRoute(1));
                await s.UntilAsync(() => s.GrantWalked(1), 15);   // 已放行的格照走，走完停下，不报停在哪
            }
            s.Hold.Add(1);
            string what = cancel ? "取消后说不清停在哪" : "到终点没报完成";
            await s.UntilAsync(() => false, 25);
            check(await s.StalledAsync() is (0, 0, > 0), $"{what}：先只写日志，不报警（{await s.StalledAsync()}）");
            await s.UntilAsync(() => false, 30);
            check(await s.StalledAsync() is (0, > 0, > 0), $"{what}：再等 30 拍还没有，转故障报警（{await s.StalledAsync()}）");
        }
    }

    /// <summary>交给内核的请求没有回音：一直同号重发，多久都不转人工；一有回音就接着派</summary>
    private static async Task UnknownAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[2][4]]);
        await s.AddAsync(1, At(7, 4));
        bool lost = true;
        var (store, _) = s.StartDispatch(null, lost: () => lost);
        await s.JobAsync("J1", Down[2][4], Line2[1]);
        await s.RunAsync(() => store.Get("J1")!.UnknownSinceTick is not null, 10);
        check(store.Get("J1") is { Status: JobStatus.Claimed, UnknownSinceTick: not null }, "请求没有回音：认领保留，按结果不明对账");
        await s.RunAsync(() => false, 70);
        check(store.Get("J1")!.Status == JobStatus.Claimed, $"请求没有回音：过了 70 拍还在重发，不转人工（{store.Get("J1")!.Status}）");
        lost = false;
        check(await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched, 5), $"有回音了：接着正常派车（{store.Get("J1")!.Status}）");
    }

    /// <summary>进了层间线还没出来：不换路、不取消，等它开出来再说</summary>
    private static async Task LiftAsync(Action<bool, string> check)
    {
        // 作业取消、界面取消：在层间线里都不执行，记着，车一开出来自动执行
        foreach (bool byHand in new[] { false, true })
        {
            await using var s = await Site.CreateAsync(Storage);
            await s.AddAsync(1, Line[0]);
            s.Hold.Add(1);
            await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, Segment: 1, Service: true), 1, Down[0][4], jobId: "J1", requestId: "GO", claimVersion: 1);
            await s.UntilAsync(() => false, 2);
            string what = byHand ? "界面取消路线" : "取消作业";
            string? note = null;
            if (byHand) note = (await s.Runtime.ManualAsync(new ManualCommand.CancelRoute(1))).Message;
            else check(!await s.Runtime.CloseClaimAsync("J1", 1), "取消作业：车在层间线里，回答还没取消完");
            await s.UntilAsync(() => false, 2);
            var v = (await s.Runtime.QueryAsync()).Vehicles.Single();
            check(v is { RouteId: not null, CancelPending: false } && (note is null || note.Contains("开出来")), $"{what}：车在层间线里先不取消（{note}）");
            s.Hold.Clear();
            await s.UntilAsync(() => s.Idle(1), 30);
            var end = await s.Runtime.QueryRequestsAsync(["GO"]);
            v = (await s.Runtime.QueryAsync()).Vehicles.Single();
            check(!Line.Contains(s.Cell(1)) && s.Cell(1) != Down[0][4] && v.LastEndedOutcome == RequestOutcome.Cancelled, $"{what}：车一开出层间线就自动取消，不再去终点（停在 {s.Cell(1)}，{v.LastEndedOutcome}）");
        }
        // 去的货位通道变得进不去：在层间线里不换路，开出来以后再换
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, Line[0]);
            await s.LoadAsync(1);
            s.Hold.Add(1);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
            string? route = await s.RouteAsync(1);
            await s.Runtime.SetGoodsStateAsync(Down[0][4], true);   // 终点有了货，剩下的路线不能走了：平时当场重新算路
            await s.UntilAsync(() => false, 5);
            check(route is not null && await s.RouteAsync(1) == route, "车在层间线里：路线走不通了也不当场换");
            await s.Runtime.SetGoodsStateAsync(Down[0][4], false);
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(1) == Down[0][4], 60), $"开出来以后走到终点（{s.Cell(1)}）");
        }
        // 在层间线里来了新目标：不当场改路线，开出来以后再去新的
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line[0]);
            s.Hold.Add(1);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "A");
            string? route = await s.RouteAsync(1);
            var next = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[1][4], requestId: "B");
            await s.UntilAsync(() => false, 3);
            check(next is { Accepted: false, Queued: true } && await s.RouteAsync(1) == route, $"车在层间线里来了新目标：先排队，不改路线（{next.Message}）");
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(1) == Down[1][4], 60), $"开出来以后改去新目标（{s.Cell(1)}）");
        }
        // 移库、取货的单：车还在层间线里，路被故障车堵死也不放回；开出来停在故障车前面才放回
        await using (var s = await Site.CreateAsync([Down[2][4]]))
        {
            await s.AddAsync(1, Line[0]);
            var (store, co) = s.StartDispatch(null);
            await s.AddAsync(2, At(7, 4));
            s.Break(2);
            await s.JobAsync("J1", Down[2][4], Line2[1]);
            await s.RunAsync(() => false, 15);
            check(s.Alarms(co, "放回待派") == 0 && s.Cell(1) == Line[0], $"车在层间线里、口被故障车堵死：任务不放回（{store.Get("J1")!.Status}）");
        }
        // 派车：车 1 在层间线里，车 2 在另一条里等着去车 1 那条；这一单要车 1 去车 2 那条，先不派给它，它开出来再派
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, Line2[0]);
            await s.AddAsync(2, Line[0]);
            await s.PlanAsync([], [], pinned: [1]);
            await s.SubmitAsync((2, Line2[1], 0));
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("J1", Line[1], Up[0][0]);
            bool both = await s.RunAsync(() => s.Cell(2) == Line2[1] && s.Cell(1) == Line[1], 120);
            check(both && !s.EvadedFrom.Overlaps(Line.Concat(Line2)) && s.Alarms(co, "被内核拒绝") == 1, $"派车会互相堵死的先不派给这台车：它开出来以后再派，两台都到，没有车在层间线里让过（开始让路时在 {string.Join("、", s.EvadedFrom)}，被拒 {s.Alarms(co, "被内核拒绝")} 次，车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        }
    }

    /// <summary>通道里还有车时，后车什么时候能进：单通道等整车出来；双通道前车从另一头走、离开要停的格一格以上就跟着进</summary>
    private static async Task FollowAsync(Action<bool, string> check)
    {
        // 5 列：x=1 双通道深 6（两头通主轨道 y=0、y=7），x=3 单通道深 5（y=1 进，到底是墙）
        const int W4 = 5, H4 = 8;
        static int P(int x, int y) => y * W4 + x;
        int[] Two = [.. Enumerable.Range(1, 6).Select(y => P(1, y))], One = [.. Enumerable.Range(1, 5).Select(y => P(3, y))];
        var map = new SiteMap(W4, H4, Enumerable.Range(0, W4 * H4).Select(i => new CellMeta(i, i % W4, i / W4, i / W4 is 0 or H4 - 1 ? CellType.Road : Two.Contains(i) || One.Contains(i) ? CellType.Cell : CellType.Wall,
            i / W4 is 0 or H4 - 1 ? EdgeMask.All : EdgeMask.Vertical)).ToArray(), Lanes: [new Lane(1, 0, Two, TravelAxis.Cross), new Lane(2, 0, One, TravelAxis.Cross, DeadEnd: true)]);
        // 前车停在 first，要去 exit；后车停在通道口外，要进到 goal。返回前车还在通道里时后车有没有进去，以及最后两台到没到
        async Task<(bool Together, bool Done)> EnterAsync(int[] cells, int first, int exit, int mouth, int goal)
        {
            var (io, clock) = (new TestVehicles(), new TestClock());
            await using var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, clock);
            foreach (var (id, cell) in new[] { (1, first), (2, mouth) }) { await rt.RegisterVehicleAsync(id, "m", new Pose(0, cell, TravelAxis.Main)); io.Report(id, null, new Pose(0, cell, TravelAxis.Main)); }
            var go = new[] { rt.SubmitMoveAsync(MoveAdmission.Manual, 1, exit, requestId: "A"), rt.SubmitMoveAsync(MoveAdmission.Manual, 2, goal, requestId: "B") };
            await Task.WhenAll(go);
            bool together = false;
            for (int i = 0; i < 80; i++)
            {
                clock.Advance(1000);
                foreach (int id in new[] { 1, 2 })
                {
                    var ks = await rt.QueryAsync();
                    var v = ks.Vehicles.Single(x => x.RmsId == id);
                    if (v.RouteId is null) continue;
                    var route = ks.Routes.First(x => x.Route.RouteId == v.RouteId).Route;
                    if (v.ConfirmedStep < v.GrantedStep) io.Report(id, route.RouteId, route.Poses[v.ConfirmedStep + 1]);
                    else if (v.ConfirmedStep == route.LastStep) io.Finish(id, route.RouteId, route.LastStep);
                }
                await rt.PumpAsync();
                var at = (await rt.QueryAsync()).Vehicles.OrderBy(x => x.RmsId).Select(x => x.LastConfirmed.CellIdx).ToList();
                together |= at.All(cells.Contains);
                if (at[0] == exit && at[1] == goal) return (together, true);
            }
            return (together, false);
        }
        check(await EnterAsync(Two, Two[2], P(3, 7), P(1, 0), Two[1]) == (true, true), "双通道：前车从另一头出去、离开后车要停的格一格以上，后车就跟着进");
        check(await EnterAsync(Two, Two[2], P(3, 0), P(0, 0), Two[1]) == (false, true), "双通道：前车从后车来的这头出去，和单通道一样，等它整车出来再进");
        check(await EnterAsync(One, One[2], P(1, 0), P(4, 0), One[1]) == (false, true), "单通道：等前车整车出来到主轨道，后车再进");
    }

    /// <summary>
    /// 两头通的通道连放两托（用户定）：前车放完货停着，后车要去的格紧挨着它，前车就从另一头出去，后车接着放；
    /// 前车自己走不了，后车不堵在通道里，去附近空货位等
    /// </summary>
    public static async Task TwoInLaneAsync(Action<bool, string> check)
    {
        int[] lane = Down[0][..4];
        // 通道深 4，正中间两格不用谁等谁：车 1 去 lane[1]，车 2 去紧挨着的 lane[2]，从下面那头进。late = 车 1 放完货的时候车 2 走到哪了
        foreach (var (late, broken) in new[] { ("还在路上", false), ("到了通道口", false), ("还在路上", true) })
        {
            await using var s = await Site.CreateAsync([], through: true, even: true);
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("A", Line[1], lane[1]);
            await s.JobAsync("B", Line2[1], lane[2]);
            await s.RunAsync(() => store.All().Count(j => j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 30);
            await s.PickedUpAsync(1, "A");
            await s.PickedUpAsync(2, "B");
            await s.RunAsync(() => s.Cell(1) == lane[1] && s.Idle(1), 60);
            if (late != "还在路上") await s.RunAsync(() => false, 30);
            int from = s.Cell(2);
            await s.DroppedAsync(1, "A");
            if (broken) s.Break(1);
            bool done = await s.RunAsync(() => s.Idle(2) && s.Cell(2) == lane[2] || broken && s.Idle(2) && Storage.Contains(s.Cell(2)) && !lane.Contains(s.Cell(2)), 100);
            string at = $"车1 在 {s.Cell(1)}，车2 从 {from} 到了 {s.Cell(2)}，{(co.WaitsSnapshot().TryGetValue("B", out var w) ? $"提示 {w.Code} 车{w.RmsId}" : "没有提示")}";
            if (broken)
            {
                check(done && store.Get("B") is { Status: JobStatus.PickedUp, ClaimedBy: 2 } && w is { Code: TaskWait.CarFault, RmsId: 1 }, $"双通道连放两托，前车放完货故障走不了：后车去附近空货位等，提示被它挡住（{at}）");
                int wait = s.Cell(2);
                await s.RunAsync(() => false, 30);
                check(s.Cell(2) == wait, $"前车一直没修好：后车不来回跑（车2 在 {s.Cell(2)}）");
                await s.RegisterAsync(1, Up[0][1]);   // 人把故障车弄走
                check(await s.RunAsync(() => s.Idle(2) && s.Cell(2) == lane[2], 100), $"故障车弄走后：后车自动接着送（车2 在 {s.Cell(2)}）");
            }
            else check(done && !s.Visited.Contains((1, lane[2])) && !lane.Contains(s.Cell(1)), $"双通道连放两托，前车放完货时后车{late}：前车从另一头出去，后车接着放紧挨着的货位（{at}）");
        }
    }

    /// <summary>单通道连放两托：等前车整车出来，后车才进，两台不会同时在里面</summary>
    public static async Task OneByOneAsync(Action<bool, string> check)
    {
        int[] lane = Down[1];
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, Line[1]);
        await s.AddAsync(2, Line2[1]);
        var (store, _) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("A", Line[1], lane[4]);
        await s.JobAsync("B", Line2[1], lane[3]);
        await s.RunAsync(() => store.All().Count(j => j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 30);
        await s.PickedUpAsync(1, "A");
        await s.PickedUpAsync(2, "B");
        bool both = false;
        bool Look(bool done) { both |= lane.Contains(s.Cell(1)) && lane.Contains(s.Cell(2)); return done; }
        await s.RunAsync(() => Look(s.Cell(1) == lane[4] && s.Idle(1)), 90);
        await s.DroppedAsync(1, "A");
        bool placed = await s.RunAsync(() => Look(s.Cell(2) == lane[3] && s.Idle(2)), 120);
        check(placed && !both && !lane.Contains(s.Cell(1)), $"单通道连放两托：前车整车出来后，后车才进（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，同时在里面 {both}）");
    }

    /// <summary>送货请求被内核拒了：车能动就马上再提交，不隔 10 秒；地图上没有路的提示原因，改了终点再送</summary>
    private static async Task RefusedAsync(Action<bool, string> check)
    {
        async Task<(Site S, InMemoryJobStore Store, DispatchCoordinator Co)> LoadedAsync(Func<MoveRequest, SubmitOutcome?> refuse)
        {
            var s = await Site.CreateAsync([]);
            await s.AddAsync(1, Line[1]);
            var (store, co) = s.StartDispatch(null, refuse: refuse);
            s.ReportIdle = true;
            await s.JobAsync("J1", Line[1], Down[0][4]);
            await s.RunAsync(() => store.Get("J1")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "J1");
            return (s, store, co);
        }
        int asked = 0;
        var (a, jobs, one) = await LoadedAsync(r => r.Segment == 2 && ++asked <= 3 ? new SubmitOutcome(SubmitStatus.Rejected, "请求号序列不可用（存储异常），本次不受理") : null);
        await using (a)
        {
            bool sent = await a.RunAsync(() => !a.Idle(1), 9);
            check(sent && asked == 4 && jobs.Get("J1")!.Status == JobStatus.PickedUp, $"写库出错被拒：每拍再提交，好了马上就送（提交 {asked} 次）");
            check(one.AlarmsSnapshot().Count(x => x.Contains("段2被拒")) == 1, "同一个原因连着被拒：只记一次");
            check(await a.RunAsync(() => a.Cell(1) == Down[0][4], 60), "写库出错被拒：最后送到");
        }
        // 地图上没有路：终点改成了墙
        await using (var s = await Site.CreateAsync([]))
        {
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            int tries = 0, wall = At(0, 0);
            var (st, c) = s.StartDispatch(null, refuse: r => { if (r.Segment == 2 && r.Goal.CellIdx == wall) tries++; return null; });
            s.ReportIdle = true;
            await s.JobAsync("INNER", Line2[1], Down[0][4]);
            await s.JobAsync("OUTER", Line[1], Down[0][3]);
            await s.RunAsync(() => st.All().Count(j => j.Kind == IntentKind.Transport && j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 20);
            await s.PickedUpAsync(1, "OUTER");
            await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 60);
            check(await c.ChangeDropoffAsync("OUTER", new PoseGoal(1, wall), 0) is null, "没有路：终点改到走不到的地方");
            await s.RunAsync(() => false, 30);
            check(tries == 1 && c.WaitsSnapshot().TryGetValue("OUTER", out var w) && w.Code == "route.none" && st.Get("OUTER")!.Status == JobStatus.PickedUp, $"没有路：只试一次，任务上提示原因，不转人工（试了 {tries} 次）");
            check(await c.ChangeDropoffAsync("OUTER", new PoseGoal(1, Up[2][0]), 0) is null && await s.RunAsync(() => s.Cell(1) == Up[2][0], 60), $"没有路：改了终点马上送过去（车1 在 {s.Cell(1)}）");
        }
    }

    /// <summary>驮着货找不到空货位等：叫挡着的车让出来，不原地干等</summary>
    private static async Task HoldAsync(Action<bool, string> check)
    {
        foreach (bool loadedToo in new[] { false, true })
        {
            // 唯一能停载货车的空货位在 x=5 下面那条通道，里面停着车 3
            int[] room = loadedToo ? [.. Down[3], .. Down[2]] : [Down[3][0], Down[3][1], Down[3][2], Down[3][3], Down[3][4]];
            await using var s = await Site.CreateAsync(Storage.Except(room).Except(Down[0]));
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            await s.AddAsync(3, Down[3][0]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("INNER", Line2[1], Down[0][4]);
            await s.JobAsync("OUTER", Line[1], Down[0][3]);
            await s.RunAsync(() => store.All().Count(j => j.Kind == IntentKind.Transport && j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 20);
            if (loadedToo) await s.LoadAsync(3);
            await s.PickedUpAsync(1, "OUTER");
            bool ok = await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 60);
            check(ok && store.Get("OUTER")!.Status == JobStatus.PickedUp && !s.LaneOf(s.Cell(1)).Contains(s.Cell(3)), $"驮着货没有空货位去：停在空货位上的{(loadedToo ? "载货" : "空闲")}车让出来，它停过去等（车1 在 {s.Cell(1)}，车3 在 {s.Cell(3)}）");
        }
    }

    /// <summary>都退不了：向外一圈圈让（设计第 5 节）。车 1 在层间线里要出来，车 2 在口上要进去；主轨道西边被空闲车堵着，东头是充电位</summary>
    private static async Task OutwardAsync(Action<bool, string> check)
    {
        async Task<Site> BeginAsync(EvasionConfig? cfg, int[][] closed, params int[] idle)
        {
            bool loaded = idle.Length > 0 && idle[0] < 0;   // 负号 = 车 3 驮着货，留一条空通道给它停
            var s = await Site.CreateAsync(loaded ? Storage.Except(Down[1]) : Storage, cfg, Charger);
            idle = [.. idle.Select(Math.Abs)];
            await s.PlanAsync(active: closed.SelectMany(x => x), pending: []);
            for (int i = 0; i < idle.Length; i++) await s.AddAsync(3 + i, idle[i]);
            if (loaded) await s.LoadAsync(3);
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, At(7, 4));
            await s.SubmitAsync((1, At(0, 4), 0), (2, Line[0], 0));
            return s;
        }
        bool Done(Site s) => s.Cell(1) == At(0, 4) && s.Cell(2) == Line[0];
        string Where(Site s) => $"车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}，车3 在 {s.Cell(3)}";
        await using (var s = await BeginAsync(null, [Down[3]], At(4, 4)))
        {
            bool ok = await s.UntilAsync(() => Done(s));
            check(ok && Storage.Contains(s.Cell(3)), $"都退不了，退路被空闲车 3 挡住：车 3 先让开，车 2 再退，两台都走到终点（{Where(s)}）");
        }
        await using (var s = await BeginAsync(null, [Down[3]], -At(4, 4)))
        {
            bool? loaded = null;
            bool ok = await s.UntilAsync(() => Done(s), each: async () => loaded ??= (await s.Runtime.QueryAsync()).Routes.FirstOrDefault(r => r.RmsId == 3)?.Route.Job?.Loaded);
            check(ok && loaded == true && Down[1].Contains(s.Cell(3)), $"让路的是驮着货等终点的车：路线标成载货，停到空货位（标记 {loaded}，{Where(s)}）");
        }
        await using (var s = await BeginAsync(null, [Down[3], Down[2], Up[2]], At(4, 4), At(2, 4)))
        {
            bool ok = await s.UntilAsync(() => Done(s));
            check(ok && Storage.Contains(s.Cell(3)) && Storage.Contains(s.Cell(4)), $"车 3 的退路又被车 4 挡住：从最外面的车 4 开始依次让开（{Where(s)}，车4 在 {s.Cell(4)}）");
        }
        await using (var s = await BeginAsync(new EvasionConfig { OutwardLayers = 1 }, [Down[3], Down[2], Up[2]], At(4, 4), At(2, 4)))
            check(await s.UntilAsync(() => Done(s), 60), $"一次只许叫一台车让：一台一台来，照样都走到终点（{Where(s)}，车4 在 {s.Cell(4)}）");
        await using (var s = await BeginAsync(new EvasionConfig { OutwardLayers = 0 }, [Down[3], Down[2], Up[2]], At(4, 4), At(2, 4)))
        {
            await s.UntilAsync(() => false, 60);
            check(!s.Visited.Any(x => x.RmsId is 3 or 4) && (await s.Runtime.QueryAsync()).Alarms.Any(a => a.Message.Contains("都退不了") && a.Message.Contains("车1")), "不许叫别的车让：谁都不动，日志写明堵着的车");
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
            await s.AddAsync(1, At(5, 4));
            await s.AddAsync(2, At(6, 4));
            await s.SubmitAsync((1, Line[1], 0), (2, Down[0][4], 0));
            await s.UntilAsync(() => s.Cell(1) == Line[1] && s.Cell(2) == Down[0][4]);
            await s.UntilAsync(() => false, 2);
            var stats = await s.Runtime.DrainEvasionStatsAsync();
            check(stats.Sum(x => x.Evades) >= 1 && stats.Sum(x => x.HeadOn) >= 1 && stats.Sum(x => x.DelaySeconds) > 0, $"避让统计：按路段记下退让次数、相向次数和耽误秒数（{string.Join("；", stats.Where(x => x.Evades > 0))}）");
            check((await s.Runtime.DrainEvasionStatsAsync()).Count == 0, "避让统计：取走后从头计");
        }
        // 停等、排队和退让分开记。车 1 有路线但一直不动：车 2 有路线、停在它后面 = 停等，记在车 2 进不去的那一段；要去车 1 那一格的没有路线 = 排队，记在车 2 停着的那一段
        foreach (bool queue in new[] { false, true })
        {
            await using var s = await Site.CreateAsync(Storage);
            await s.AddAsync(1, At(3, 4));
            await s.AddAsync(2, queue ? At(8, 4) : At(1, 4));
            s.Hold.Add(1);
            await s.SubmitAsync((1, queue ? At(4, 4) : Down[3][4], 0));
            await s.SubmitAsync((2, queue ? At(3, 4) : At(4, 4), 0));
            await s.UntilAsync(() => false, 5);
            await s.Runtime.DrainEvasionStatsAsync();
            await s.UntilAsync(() => false, 20);
            var stats = await s.Runtime.DrainEvasionStatsAsync();
            check(stats is [{ DelaySeconds: 0 } x] && (queue ? x is { HoldSeconds: 0, QueueSeconds: 20 } && x.Segment == At(8, 4) : x is { HoldSeconds: 20, QueueSeconds: 0 } && x.Segment == At(0, 4)),
                $"避让统计：{(queue ? "排队" : "停等")} 20 秒单独记，不算进退让耽误（{string.Join("；", stats)}）");
        }
        await using (var s = await Site.CreateAsync(Storage))
        {
            await s.AddAsync(1, At(5, 4));
            await s.AddAsync(2, At(6, 4));
            await s.SubmitAsync((1, Line[1], 0), (2, Down[0][4], 0));
            await s.UntilAsync(() => s.Cell(1) == Line[1] && s.Cell(2) == Down[0][4]);
            var (store, co) = s.StartDispatch(null, [(Line[0], Line[1])]);
            await s.RunAsync(() => false, 65);
            await co.StopAsync();
            await co.StatsWritten;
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

        // 路线分散、绕开停着的车：上面一条直路，下面一条多走 2 格。车 2 沿上面走，车 1 跟在后面同方向
        const int W3 = 41;
        async Task<(bool Top, int Moved)> SpreadAsync(double ratio, bool parked = false, bool noDetour = false)
        {
            bool Road(int i) => i / W3 is 1 || !noDetour && i / W3 is 3 || !noDetour && i / W3 is 2 && i % W3 is 1 or W3 - 2 || noDetour && i == 4;
            var map = new SiteMap(W3, 4, Enumerable.Range(0, W3 * 4).Select(i => new CellMeta(i, i % W3, i / W3, Road(i) ? noDetour && i == 4 ? CellType.Cell : CellType.Road : CellType.Wall)).ToArray(), Layers: [1], Evasion: new EvasionConfig { SpreadRatio = ratio });
            var io = new TestVehicles();
            await using var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, new TestClock());
            foreach (var (id, cell) in new[] { (2, W3 + (parked ? 5 : 2)), (1, W3) }) { await rt.RegisterVehicleAsync(id, "m", new Pose(1, cell, TravelAxis.Main)); io.Report(id, null, new Pose(1, cell, TravelAxis.Main)); }
            if (!parked) await rt.SubmitMoveAsync(MoveAdmission.Manual, 2, 2 * W3 - 1, requestId: "B");
            await rt.SubmitMoveAsync(MoveAdmission.Manual, 1, 2 * W3 - (parked ? 1 : 2), requestId: "A");
            var ks = await rt.QueryAsync();
            return (ks.Routes.FirstOrDefault(r => r.RmsId == 1)?.Route.Poses.Any(p => p.CellIdx == W3 + 4) != false, ks.Routes.FirstOrDefault(r => r.RmsId == 2)?.Route.Poses[^1].CellIdx ?? 0);
        }
        check((await SpreadAsync(0)).Top && !(await SpreadAsync(1)).Top, "路线分散：前车走上面，后车改走下面那条，多走一点；不分散时都挤在上面");
        check((await SpreadAsync(0.2)).Top, "路线分散：绕得比设定的多就不绕");
        check(await SpreadAsync(0, parked: true) == (false, 0), "路上停着空闲车：有别的路就绕开走，不叫它让");
        check((await SpreadAsync(0, parked: true, noDetour: true)).Moved == 4, "路上停着空闲车、又没有别的路：下单那一刻就叫它让开，不等开到它前面");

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
            await co.StatsWritten;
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
        // 两台车各停在一条货位通道的口上，都要去对方那条通道，谁都能退。返回退让过的车
        async Task<(bool Done, string Evaded)> SwapLinesAsync(int[] loaded, int priority1 = 0, int priority2 = 0)
        {
            int[] free = [.. Down[0], .. Down[1], Down[2][0], Down[3][0]];   // 载货车能退进去的空货位
            await using var s = await Site.CreateAsync(Storage.Except(free));
            await s.AddAsync(1, Down[0][0]);
            await s.AddAsync(2, Down[1][0]);
            foreach (int id in loaded) await s.LoadAsync(id);
            await s.SubmitAsync((1, Down[1][4], priority1), (2, Down[0][4], priority2));
            bool done = await s.UntilAsync(() => s.Cell(1) == Down[1][4] && s.Cell(2) == Down[0][4]);
            return (done, string.Join(",", s.Evaded.Order()));
        }
        check(await SwapLinesAsync([1]) == (true, "2") && await SwapLinesAsync([2]) == (true, "1"), "一空一载互相堵着：空车退，和车号无关");
        check(await SwapLinesAsync([1, 2], priority1: 2) == (true, "2") && await SwapLinesAsync([1, 2], priority2: 2) == (true, "1"), "两台都载货：按公式选，优先级低的退");

        // 空车在层间线里、载货车在轨道上，要走对方那边：里面的不让，哪怕它是空车，外面的载货车退
        await using (var n = await Site.CreateAsync(Storage.Except([Down[0][0], Down[1][0], Down[2][0]])))
        {
            await n.AddAsync(1, At(4, 4));
            await n.LoadAsync(1);
            await n.AddAsync(2, Line[1]);
            await n.SubmitAsync((1, Line[0], 0), (2, At(0, 4), 0));
            bool all = await n.UntilAsync(() => n.Cell(1) == Line[0] && n.Cell(2) == At(0, 4));
            check(all && n.Evaded.SetEquals([1]), $"层间线里的空车不让，外面的载货车退（退让过 {string.Join("、", n.Evaded.Order())}；车1 在 {n.Cell(1)}，车2 在 {n.Cell(2)}）");
        }
        // 空车在层间线里被堵着出不来，载货车在口上要进去
        await using var t = await Site.CreateAsync(Storage.Except([Down[3][0], Down[3][1]]));
        await t.AddAsync(1, At(1, 4));
        await t.LoadAsync(1);
        await t.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
        await t.AddAsync(2, Line[1]);
        await t.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(0, 4), requestId: "OUT");
        bool ok = await t.UntilAsync(() => t.Cell(1) == Line[0] && t.Cell(2) == At(0, 4));
        // 同一条通道里头停着空车（如充满了要离桩），来车被人停在口上，要去它旁边的格：来车去不了、它也出不来
        await using (var c = await Site.CreateAsync(Storage))
        {
            await c.AddAsync(2, Line[0]);   // 车 1 一开始就算不出路线，停在口上排队
            await c.AddAsync(1, At(7, 4));
            await c.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], requestId: "IN");
            int? exit = null;
            bool blocked = await c.Runtime.PickParkingAsync(2, null, null) is null;
            await c.UntilAsync(() => exit is not null, each: async () => exit = await c.Runtime.PickParkingAsync(2, null, null));
            check(blocked && c.Evaded.SetEquals([1]) && exit is int, $"里头的空车被停在口上的车堵着出不来：口上的车先退开（到 {c.Cell(1)}），它就能走了（{exit}）");
        }
        // 来车自己开过来的：口对着的格不能停，在旁边就停下，从那里退开
        await using (var c = await Site.CreateAsync(Storage))
        {
            await c.AddAsync(1, At(0, 4));
            await c.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[1], requestId: "IN");
            await c.AddAsync(2, Line[0]);
            int? exit = null;
            await c.UntilAsync(() => exit is not null && c.Evaded.Count > 0, 40, async () => exit = await c.Runtime.PickParkingAsync(2, null, null));
            check(c.EvadedFrom.SetEquals([At(4, 4)]) && exit is int, $"里头的空车被有路线的车堵着出不来：来车不停在口上，从旁边（{string.Join("、", c.EvadedFrom)}）先退开，它就能走了（{exit}）");
        }
        await using (var h = await Site.CreateAsync(Storage.Except([Down[3][0], Down[3][1], Down[2][0], Down[2][1]])))
        {
            await h.AddAsync(2, Line[1]);
            await h.LoadAsync(2);
            await h.AddAsync(1, At(7, 4));   // 人停在口上的
            await h.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Line[0], requestId: "IN");
            check(await h.Runtime.PickParkingAsync(2, null, null) is null, "驮着货在层间线里等的车：口上堵着车，出不去");
            int? to = null;
            await h.UntilAsync(() => to is not null, each: async () => to = await h.Runtime.PickParkingAsync(2, null, null));
            check(h.Evaded.SetEquals([1]) && to is int, $"口上的车先退开（到 {h.Cell(1)}），驮货的车就能去空货位等（{to}）");
        }
        check(ok && t.Evaded.SetEquals([1]) && t.Visited.Contains((1, Down[3][1])), $"里面的空车出不来：口上的载货车退进空货位（车1 在 {t.Cell(1)}，车2 在 {t.Cell(2)}）");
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
            check(store.ChargeEnds is [(var swapped, 50, false)] && swapped.StartsWith("CHG-2-"), "低电量换桩：让出来的车写上充电结束，算被打断");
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
            check(store.ChargeEnds.Count == 2 && store.ChargeEnds.All(x => x is { Soc: 50, Finished: false }) && store.ChargeEnds[1].JobId == job, "人工结束充电：两次都写上充电结束，算被打断；没到桩就取消的不写");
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
            int comer = s.LaneOf(at).MaxBy(c => Math.Abs(c - At(0, 4)));   // 同一条通道最里面那一格
            await s.Runtime.SetGoodsStateAsync(comer, true);
            await s.JobAsync("COMER", comer, Line[1]);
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
        // 驮着货去等的空货位刚选好就被别的货占了：不死等这一格，换一个
        await using (var s = await Site.CreateAsync([Down[2][4], Down[3][4]]))
        {
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            int taken = -1;
            var (store, _) = s.StartDispatch(null, park: async cell => { if (taken < 0) { taken = cell; await s.Runtime.SetGoodsStateAsync(cell, true); } });
            s.ReportIdle = true;
            await s.JobAsync("INNER", Line2[1], Down[0][4]);
            await s.JobAsync("OUTER", Line[1], Down[0][3]);
            await s.RunAsync(() => store.All().Count(j => j.Kind == IntentKind.Transport && j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 20);
            await s.PickedUpAsync(1, "OUTER");
            bool ok = await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 60);
            check(ok && taken >= 0 && s.Cell(1) != taken, $"去等的空货位刚被占：改去别的空货位（被占 {taken}，车1 在 {s.Cell(1)}）");
        }
        // 走不了的车挡住任务：任务上写明它是故障、离线、停用还是等人处理，报警照旧
        foreach (var (why, code) in new[] { ("故障", "vehicle.fault"), ("离线", "vehicle.offline"), ("维护", "vehicle.maintenance"), ("待人工", "vehicle.manual") })
        await using (var s = await Site.CreateAsync([Down[0][4]]))
        {
            await s.AddAsync(1, At(6, 4));
            await s.AddAsync(2, Down[0][1]);
            var (store, co) = s.StartDispatch(null);
            if (why == "故障") s.Break(2);
            else if (why == "离线") s.Lose(2);
            else if (why == "维护") await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(2, "检修", "测试"));
            else
            {
                await store.AddAsync(new JobRecord { JobId = "M", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, Up[0][0]), Dropoff = new PoseGoal(1, Up[1][0]), OrderTimeUtc = DateTime.UtcNow });
                await store.TryClaimAsync("M", 1, 2, 0);
                await co.HoldForManualAsync("M", 0, "测试");
            }
            await s.JobAsync("J1", Down[0][4], Line[1]);
            await s.RunAsync(() => false, 3);
            int now = s.Alarms(co, $"车 2（{why}）挡住任务 J1"), early = why == "离线" ? 0 : 1;   // 离线的满 3 分钟才报警
            check(co.WaitsSnapshot().TryGetValue("J1", out var w) && w.Code == code && w.RmsId == 2 && store.Get("J1")!.Status == JobStatus.New && now == early,
                $"{why}的车停在取货通道里：立即提示车 2 和原因，不派车，{(early == 1 ? "报警一条" : "先不报警")}（{w?.Code}）");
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

    /// <summary>外侧的单先下、后来又下了更里侧的单：里侧先走。外侧还没派的，里侧接过它的先后；已经取了货在送的路上的，先去空货位等</summary>
    private static async Task LaterInnerAsync(Action<bool, string> check)
    {
        // 外侧等里侧：里侧那单排到外侧那单的位置上，不排在中间别的单后面。里侧自己也在等别的单时接着往下传
        foreach (bool chained in new[] { false, true })
        {
            await using var s = await Site.CreateAsync([Up[0][0], Up[1][0], Up[2][0], Down[3][0]]);
            await s.AddAsync(9, Down[2][4]);
            s.Break(9);   // 一台坏车，不参与；干活的车等单都下完再来
            var (store, co) = s.StartDispatch(null);
            int[] to = chained ? [Down[0][2], Down[0][3], Down[0][4]] : [Down[0][3], Down[0][4]];
            await s.JobAsync("OUTER", Up[0][0], to[0]);
            await s.RunAsync(() => false, 2);
            await s.JobAsync("OTHER", Down[3][0], Down[1][4]);
            await s.RunAsync(() => false, 2);
            await s.JobAsync("INNER", Up[1][0], to[1]);
            if (chained) await s.JobAsync("DEEPEST", Up[2][0], to[2]);
            await s.RunAsync(() => false, 2);
            await s.AddAsync(1, At(4, 4));
            await s.RunAsync(() => store.All().Any(j => j is { Kind: IntentKind.Transport, ClaimedBy: not null }), 10);
            string first = store.All().Single(j => j.Kind == IntentKind.Transport && j.ClaimedBy is not null).JobId;
            check(first == (chained ? "DEEPEST" : "INNER"), $"后来下的更里侧的单{(chained ? "，里侧的又等更里侧的" : "")}：接过外侧那单的先后，排在中间那单前面（先派的是 {first}）");
        }
        // 外侧那单已取了货在送的路上（inLane = 已经开进通道），又下了更里侧的单
        foreach (bool inLane in new[] { false, true })
        {
            await using var s = await Site.CreateAsync([], through: true);
            await s.AddAsync(1, Line[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("OUTER", Line[1], Down[0][1]);
            await s.RunAsync(() => store.Get("OUTER")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "OUTER");
            await s.RunAsync(() => inLane ? s.Cell(1) == Down[0][0] : s.Cell(1) == At(6, 4), 60);
            int from = s.Cell(1);
            await s.JobAsync("INNER", Line2[1], Down[0][2]);
            await s.AddAsync(2, Line2[1]);
            await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)) && !Down[0].Contains(s.Cell(1)), 60);
            int at = s.Cell(1);
            string where = inLane ? "已经开进通道" : "还在路上";
            check(store.Get("OUTER") is { Status: JobStatus.PickedUp, ClaimedBy: 1 } && co.IsHolding("OUTER") && Storage.Contains(at) && !Down[0].Contains(at) && co.WaitsSnapshot()["OUTER"].Code == "lane.wait_inner",
                $"送外侧那单的车{where}、又下了更里侧的单：不放，去空货位等（从 {from} 到了 {at}，{store.Get("OUTER")!.Status}）");
            await s.RunAsync(() => store.Get("INNER")!.Status == JobStatus.Dispatched && s.Cell(2) == Line2[1] && s.Idle(2), 30);
            await s.PickedUpAsync(2, "INNER");
            bool placed = await s.RunAsync(() => s.Cell(2) == Down[0][2] && s.Idle(2), 80);
            check(placed && s.Cell(1) == at, $"{where}：里侧那单先送到（车2 在 {s.Cell(2)}），外侧的一直等着");
            await s.DroppedAsync(2, "INNER");
            check(await s.RunAsync(() => s.Cell(1) == Down[0][1] && s.Idle(1), 80) && !co.IsHolding("OUTER") && store.Get("OUTER") is { Status: JobStatus.PickedUp, ClaimedBy: 1 }, $"{where}：里侧放好后自动接着送到自己的货位（车1 在 {s.Cell(1)}，{store.Get("OUTER")!.Status}）");
        }
        // 里侧有货，要出库的单比外侧入库的单后下：照样里侧先走，不看下单时间
        await using (var s = await Site.CreateAsync([Up[0][0], Down[0][4]]))
        {
            await s.AddAsync(9, Down[2][4]);
            s.Break(9);
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("IN", Up[0][0], Down[0][3]);
            await s.RunAsync(() => false, 2);
            await s.JobAsync("OUT", Down[0][4], Line[1]);
            await s.RunAsync(() => false, 1);
            check(co.WaitsSnapshot().TryGetValue("IN", out var w) && w.Code == "lane.wait_outbound" && w.Cell == Down[0][4], $"里侧的货后下单要出库：外侧的入库单等它，提示是哪个货位（{(co.WaitsSnapshot().TryGetValue("IN", out var x) ? x.Code : "没等")}）");
            await s.AddAsync(1, At(4, 4));
            await s.RunAsync(() => store.All().Any(j => j.ClaimedBy == 1), 10);
            check(store.Get("OUT")!.ClaimedBy == 1 && store.Get("IN")!.Status == JobStatus.New, $"里侧的货后下单要出库：先派里侧（派了 {store.All().FirstOrDefault(j => j.ClaimedBy == 1)?.JobId}）");
        }
        // 三种任务按比例分车，但通道深浅在前：里侧出库在等外侧移出，先派移出，不等比例轮到
        await using (var s = await Site.CreateAsync([Down[0][3], Down[0][4]]))
        {
            await s.AddAsync(9, Down[2][4]);
            s.Break(9);
            var (store, co) = s.StartDispatch(null, ratio: (1, 1, 1));
            await s.JobAsync("IN", Line2[1], Up[1][0]);
            await s.JobAsync("OUT", Down[0][4], Line[1]);
            await s.JobAsync("MOVE", Down[0][3], Down[1][4]);
            await s.RunAsync(() => false, 2);
            string waits = string.Join("，", co.WaitsSnapshot().Select(x => $"{x.Key} {x.Value.Code}"));
            await s.AddAsync(1, At(4, 4));
            await s.RunAsync(() => store.All().Any(j => j.ClaimedBy == 1), 10);
            check(store.Get("MOVE")!.ClaimedBy == 1, $"外侧移出挡着里侧出库：先派移出，不让比例排到后面（派了 {store.All().FirstOrDefault(j => j.ClaimedBy == 1)?.JobId}；{waits}）");
        }
        // 两托对调：互相等成一圈，两张单都提示和谁互相等；取消一张后不再提示成圈
        await using (var s = await Site.CreateAsync([Down[0][4], Down[1][4]]))
        {
            await s.AddAsync(1, At(4, 4));
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("SWAP1", Down[0][4], Down[1][4]);
            await s.RunAsync(() => false, 1);
            await s.JobAsync("SWAP2", Down[1][4], Down[0][4]);
            await s.RunAsync(() => false, 3);
            var w = co.WaitsSnapshot();
            check(w.GetValueOrDefault("SWAP1") is { Code: "lane.wait_loop", Barcode: "SWAP2" } && w.GetValueOrDefault("SWAP2") is { Code: "lane.wait_loop", Barcode: "SWAP1" } && new[] { "SWAP1", "SWAP2" }.All(x => store.Get(x)!.Status == JobStatus.New),
                $"两托对调：都不派，各自提示和对方互相等（{string.Join("，", w.Select(x => $"{x.Key} {x.Value.Code} {x.Value.Barcode}"))}）");
            await co.CancelJobAsync("SWAP2", 0, false, "人工取消");
            await s.RunAsync(() => false, 2);
            check(co.WaitsSnapshot().Values.All(x => x.Code != "lane.wait_loop"), "取消其中一张：不再提示互相等");
        }
        // 已经到了终点、开始放货：不撤
        await using (var s = await Site.CreateAsync([], through: true))
        {
            await s.AddAsync(1, Line[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("OUTER", Line[1], Down[0][1]);
            await s.RunAsync(() => store.Get("OUTER")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "OUTER");
            await s.RunAsync(() => s.Cell(1) == Down[0][1] && s.Idle(1), 60);
            await s.JobAsync("INNER", Line2[1], Down[0][2]);
            await s.RunAsync(() => false, 5);
            check(s.Cell(1) == Down[0][1] && !co.IsHolding("OUTER"), $"送外侧那单的车已经到了终点：照常放货（车1 在 {s.Cell(1)}）");
        }
        // 两台都在送外侧、两条通道都又下了更里侧的单：只让一台去等，留一台车干活，不会全层都驮着货等
        await using (var s = await Site.CreateAsync([], through: true))
        {
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("A", Line[1], Down[0][1]);
            await s.JobAsync("B", Line2[1], Down[2][1]);
            await s.RunAsync(() => store.All().Count(j => j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 20);
            await s.PickedUpAsync(1, "A");
            await s.PickedUpAsync(2, "B");
            await s.RunAsync(() => !Line.Contains(s.Cell(1)) && !Line2.Contains(s.Cell(2)), 60);
            await s.JobAsync("A2", Line[1], Down[0][2]);
            await s.JobAsync("B2", Line2[1], Down[2][2]);
            await s.RunAsync(() => false, 3);
            check(new[] { "A", "B" }.Count(co.IsHolding) == 1, $"两台都在送外侧、都又下了更里侧的单：只让一台去等，留一台干活（在等的 {string.Join("、", new[] { "A", "B" }.Where(co.IsHolding))}）");
        }
    }

    /// <summary>同一货位有 2 张待取的单：都不派，提示重复；取消到剩一张自动派。前一张已派车、还没取走：它照常做，后一张不派；取走以后货位空着也不派去取空</summary>
    private static async Task SameSlotTwiceAsync(Action<bool, string> check)
    {
        int slot = Down[3][4];
        await using (var s = await Site.CreateAsync([slot]))
        {
            foreach (int c in new[] { At(8, 4), At(6, 4) }) await s.AddAsync(c == At(8, 4) ? 1 : 2, c);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            string Wait(string id) => $"{co.WaitsSnapshot().GetValueOrDefault(id)?.Code}@{co.WaitsSnapshot().GetValueOrDefault(id)?.Cell}";
            await s.JobAsync("OUT1", slot, Down[0][4]);
            await s.JobAsync("OUT2", slot, Down[1][4]);
            await s.RunAsync(() => false, 10);
            check(new[] { "OUT1", "OUT2" }.All(id => store.Get(id) is { Status: JobStatus.New, ClaimedBy: null } && Wait(id) == $"start.duplicate@{slot}"), $"同一货位有 2 张待取的单：都不派，两张都提示重复（{Wait("OUT1")}、{Wait("OUT2")}）");
            await co.CancelJobAsync("OUT2", 0, false, "人工取消");
            await s.RunAsync(() => store.Get("OUT1")!.ClaimedBy is not null, 20);
            check(store.Get("OUT1")!.ClaimedBy is not null && !co.WaitsSnapshot().ContainsKey("OUT1"), "取消到只剩一张：自动派车");
            await s.JobAsync("OUT3", slot, Down[1][4]);
            await s.RunAsync(() => false, 3);
            check(store.Get("OUT1")!.ClaimedBy is not null && store.Get("OUT3") is { ClaimedBy: null } && Wait("OUT3") == $"start.duplicate@{slot}", $"已经派了车又来一张：派了的照常做，后来的不派（{Wait("OUT3")}）");
            int first = store.Get("OUT1")!.ClaimedBy!.Value;
            await s.RunAsync(() => s.Cell(first) == slot && s.Idle(first), 60);
            await s.Runtime.SetGoodsStateAsync(slot, false);
            await s.PickedUpAsync(first, "OUT1");
            await s.RunAsync(() => false, 10);
            check(store.Get("OUT3") is { ClaimedBy: null } && Wait("OUT3") == $"lane.no_goods@{slot}", $"前一张取走、货位空了：剩下那张不派车去取空，提示起点没有货（{Wait("OUT3")}）");
            await s.Runtime.SetGoodsStateAsync(slot, true);
            await s.RunAsync(() => store.Get("OUT3")!.ClaimedBy is not null, 60);
            check(store.Get("OUT3")!.ClaimedBy is not null, "货位又有货了：剩下那张自动派车");
        }
    }

    /// <summary>车在层间线上取了货，终点被占，全层又没有空货位：停到旁边的轨道等，不占着层间线，也不停路口；有了空货位再挪进去。atLine = 车还在层间线上，否则已经在路上</summary>
    private static async Task WaitOnTrackAsync(Action<bool, string> check)
    {
        foreach (int from in new[] { Line[1], At(7, 4) })
        {
            await using var k = await Site.CreateAsync(Storage);
            await k.AddAsync(1, from);
            await k.LoadAsync(1);
            check(await k.Runtime.PickParkingAsync(1, null, null) is int c && Row(0, 8).Except([At(5, 4), At(7, 4)]).Contains(c), $"载货车停在{(from == At(7, 4) ? "路口" : "层间线")}、没有空货位：选旁边不是路口的轨道");
        }
        foreach (bool atLine in new[] { true, false })
        {
            await using var s = await Site.CreateAsync(Storage.Except(Down[0]));
            await s.AddAsync(1, Line[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN", Line[1], Down[0][4]);
            await s.RunAsync(() => store.Get("IN")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            if (atLine) foreach (int c in Down[0]) await s.Runtime.SetGoodsStateAsync(c, true);
            await s.PickedUpAsync(1, "IN");
            if (!atLine) foreach (int c in Down[0]) await s.Runtime.SetGoodsStateAsync(c, true);
            await s.RunAsync(() => co.IsHolding("IN") && s.Idle(1) && !Line.Contains(s.Cell(1)), 60);
            await s.RunAsync(() => false, 10);
            int at = s.Cell(1);
            check(co.IsHolding("IN") && s.Idle(1) && Row(0, 8).Except([At(5, 4), At(7, 4)]).Contains(at), $"{(atLine ? "还在层间线上" : "已经在路上")}，终点被占、全层没有空货位：停到旁边不是路口的轨道等（车1 在 {at}）");
            await s.Runtime.SetGoodsStateAsync(Down[1][0], false);
            check(await s.RunAsync(() => s.Cell(1) == Down[1][0] && s.Idle(1), 60) && co.IsHolding("IN"), $"有了空货位：从轨道挪进去等（车1 在 {s.Cell(1)}）");
        }
    }

    /// <summary>同层驮着货等的台数已经满了，又有一台送不进去：被货挡死的，让开路去空货位等；路通着、只是要让里侧先放的，照旧去送，留一台车干活</summary>
    private static async Task FullButBlockedAsync(Action<bool, string> check)
    {
        foreach (bool sealedIn in new[] { true, false })
        {
            await using var s = await Site.CreateAsync([], through: true);
            await s.AddAsync(1, Line[1]);
            await s.AddAsync(2, Line2[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("A", Line[1], Down[0][1]);
            await s.JobAsync("B", Line2[1], sealedIn ? Down[3][4] : Down[2][1]);
            await s.RunAsync(() => store.All().Count(j => j.Status == JobStatus.Dispatched) == 2 && s.Idle(1) && s.Idle(2), 20);
            await s.PickedUpAsync(1, "A");
            await s.RunAsync(() => s.Cell(1) == At(4, 4), 60);
            await s.JobAsync("A2", Line[1], Down[0][2]);
            await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)) && co.IsHolding("A"), 60);
            bool full = co.IsHolding("A") && s.Idle(1);
            if (sealedIn)
            {
                await s.PickedUpAsync(2, "B");
                await s.Runtime.SetGoodsStateAsync(Down[3][4], true);
                await s.JobAsync("OUT", Down[3][4], Up[2][0]);
                await s.RunAsync(() => co.IsHolding("B") && s.Idle(2) && Storage.Contains(s.Cell(2)) && !Down[3].Contains(s.Cell(2)), 60);
                check(full && co.IsHolding("B") && Storage.Contains(s.Cell(2)) && !Down[3].Contains(s.Cell(2)) && co.WaitsSnapshot().GetValueOrDefault("B")?.Code == "lane.wait_outbound",
                    $"驮着货等的台数已满，又一台的终点被货占着、等它出库：也让开路去空货位等（车2 在 {s.Cell(2)}，{co.WaitsSnapshot().GetValueOrDefault("B")?.Code}）");
            }
            else
            {
                await s.AddAsync(9, At(4, 4));   // 坏车挡在主轨道上，车2 算不出路，停在入口排队
                s.Break(9);
                await s.PickedUpAsync(2, "B");
                await s.JobAsync("B2", Line2[1], Down[2][2]);
                await s.RunAsync(() => false, 10);
                check(full && s.Cell(2) == Line2[1] && !co.IsHolding("B"), $"驮着货等的台数已满，又一台只是要让里侧先放、路暂时被车挡着：不去等，留一台车干活（车2 在 {s.Cell(2)}）");
                await s.RegisterAsync(9, At(8, 4));
                check(await s.RunAsync(() => s.Cell(2) == Down[2][1] && s.Idle(2), 80), $"挡路的车走了，照常送到（车2 在 {s.Cell(2)}）");
            }
        }
    }

    /// <summary>取了货在送的路上，终点（或去终点的路）被放上了货、又没有出库单：去不了，不赖在入口挡别的车，去空货位等；改了终点自动接着送</summary>
    private static async Task BlockedOnWayAsync(Action<bool, string> check)
    {
        foreach (var (text, atLine, blocked) in new[] { ("刚取完货、还在入口，终点有了货", true, Down[0][4]), ("已经开出入口，终点有了货", false, Down[0][4]), ("刚取完货、还在入口，去终点的路上有了货", true, Down[0][2]) })
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, Line[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN", Line[1], Down[0][4]);
            await s.RunAsync(() => store.Get("IN")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "IN");
            if (!atLine) await s.RunAsync(() => s.Cell(1) == At(6, 4), 60);
            await s.Runtime.SetGoodsStateAsync(blocked, true);
            await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)) && co.IsHolding("IN"), 60);
            int at = s.Cell(1);
            check(store.Get("IN") is { Status: JobStatus.PickedUp, ClaimedBy: 1 } && Storage.Contains(at) && co.WaitsSnapshot().GetValueOrDefault("IN") is { Code: "lane.blocked" } w && w.Cell == blocked,
                $"{text}：离开入口，去空货位等，提示挡在哪个货位（车1 在 {at}，{co.WaitsSnapshot().GetValueOrDefault("IN")?.Code}）");
            string? no = await co.ChangeDropoffAsync("IN", new PoseGoal(1, Down[2][4]), (await s.Runtime.QueryAsync()).NowTick);
            check(no is null && await s.RunAsync(() => s.Cell(1) == Down[2][4] && s.Idle(1), 80) && !co.IsHolding("IN"), $"{text}：改了终点，自动接着送（车1 在 {s.Cell(1)}{no}）");
        }
    }

    /// <summary>通道里有车取完货正要出来，这条通道又有一张先下的单、别处有一张后下的单：单通道要等它整车出来，先做别处的；双通道能从另一头进，不用等，按下单先后</summary>
    private static async Task BusyLaneAsync(Action<bool, string> check)
    {
        foreach (bool through in new[] { false, true })
        {
            await using var s = await Site.CreateAsync([Down[0][1], Down[0][3], Down[1][4]], through: through);
            await s.AddAsync(1, At(1, 4));
            var (store, _) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("FIRST", Down[0][1], Line[1]);
            await s.RunAsync(() => s.Cell(1) == Down[0][1] && s.Idle(1), 40);
            await s.JobAsync("SAME", Down[0][3], Line2[1]);
            await s.RunAsync(() => false, 2);
            await s.JobAsync("ELSE", Down[1][4], Up[1][0]);
            await s.Runtime.SetGoodsStateAsync(Down[0][1], false);
            await s.PickedUpAsync(1, "FIRST");
            s.Hold.Add(1);   // 停在通道里，还没开出来
            await s.RunAsync(() => false, 1);
            await s.AddAsync(2, At(4, 4));
            await s.RunAsync(() => store.All().Any(j => j.ClaimedBy == 2), 10);
            string got = store.All().Single(j => j.ClaimedBy == 2).JobId;
            check(got == (through ? "SAME" : "ELSE") && Down[0].Contains(s.Cell(1)), through ? $"双通道里的车取完货往外开：这条通道的单照下单先后派（派了 {got}）" : $"单通道里的车还没整车出来：先做别的通道的单（派了 {got}）");
        }
    }

    /// <summary>换桩分两档（设计第 7 节，纯策略）</summary>
    public static void Swap(Action<bool, string> check)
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
        // 本层桩上的车接了离桩、还没走开；第 2 层有空桩
        ChargingAdvice Low(VehicleState state, VehicleBlock blocks = VehicleBlock.None)
        {
            var cfg = StrategyConfig.Default() with { Charging = new ChargingConfig(Enabled: true, MaxQueueLength: 0), Layer = new LayerConfig(AllowChangeLayer: true) };
            var a = World.Car(1, 1) with { Energy = new EnergySample(15, t0, 1) };
            var b = World.Car(2, 1) with { Energy = new EnergySample(50, t0, 1), ActiveClaimJobId = "PRK-2-0-1", ActivePurpose = DispatchPurpose.Relocation, State = state, Blocks = blocks };
            var snap = World.Snap(t0, [a, b], []) with { Chargers = [new("C1", 1, b.Pose.CellIdx, TravelAxis.Cross, true, 2, 0, true), new("C2", 2, World.Cell(2, 60), TravelAxis.Cross, true, null, 0)] };
            return new DefaultChargingPolicy(cfg).Advise(snap, new FakePlanner(), ChargingMemory.Empty).FirstOrDefault(x => x.RmsId == 1) ?? new ChargingAdvice(1, ChargingLevel.Unreachable, "等着", null, null, "没有建议");
        }
        check(Low(VehicleState.Working) is { ChargerCode: "等着" }, "换桩：桩上的车正要走，低电量的车等它走，不换层");
        foreach (var (state, blocks) in new[] { (VehicleState.Fault, VehicleBlock.None), (VehicleState.Offline, VehicleBlock.None), (VehicleState.Idle, VehicleBlock.ManualRequired) })
            check(Low(state, blocks) is { ChargerCode: "C2", Level: ChargingLevel.MustCharge }, $"换桩：桩上的车自己走不了（{state} {blocks}），低电量的车不等它，去别的层充");
    }

    private sealed partial class Site : IAsyncDisposable
    {
        public SiteRuntime Runtime = null!;
        private readonly TestVehicles _cars = new();
        private readonly TestClock _clock = new();
        private IKernelStore? _db;
        public readonly HashSet<(int RmsId, int Cell)> Visited = [];
        public readonly HashSet<int> Evaded = [];                 // 临时退让过的车
        public readonly HashSet<int> EvadedFrom = [];             // 开始让路时停在哪一格
        public readonly Dictionary<int, double> Soc = [];         // 没写的车 80%
        private InMemoryJobStore _store = null!;
        private DispatchCoordinator _co = null!;
        private TelemetryStore _telemetry = null!;
        private readonly List<JobRecord> _jobs = [];
        private int? _charger;
        private bool _faulty;
        public bool ReportIdle;                                   // 每拍替停着的车报空闲（带不带货按 _loaded）
        private readonly HashSet<int> _loaded = [], _away = [];
        private SiteMap _map = null!;
        private SiteSnapshot _snap = null!;

        /// <param name="through">下方 x=1~3 的通道两头通：另一头接第 10 行，经 x=4 回主轨道</param>
        /// <param name="even">x=1 的下方通道少最后一格，深 4</param>
        public static async Task<Site> CreateAsync(IEnumerable<int> goods, EvasionConfig? evasion = null, int? charger = null, bool through = false, bool even = false, IKernelStore? store = null, KernelConfig? config = null)
        {
            HashSet<int> road = [.. Row(0, 8), .. Line, .. Line2, At(7, 1), At(5, 1), .. through ? Lane(4, 5, 10).Concat([At(1, 10), At(2, 10), At(3, 10)]) : [], .. even ? [Down[0][4]] : Array.Empty<int>()];
            var cells = Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, i == charger ? CellType.Charger : road.Contains(i) ? CellType.Road : Storage.Contains(i) ? CellType.Cell : CellType.Wall,
                Storage.Contains(i) && !road.Contains(i) ? EdgeMask.Vertical : EdgeMask.All)).ToArray();
            var map = new SiteMap(W, H, cells, Config: config, Layers: [1], Facilities: [.. new[] { 7, 5 }.Select(x => new FacilityResource(ResourceKind.Lift, x, $"L{x}", [new(1, At(x, 1))], LiftSecPerLayer: 5, LiftFixedSec: 5))], Evasion: evasion,
                Lanes: [new Lane(21, 1, Line, TravelAxis.Cross), new Lane(22, 1, Line2, TravelAxis.Cross), .. Up.Select((x, i) => new Lane(i + 1, 1, x, TravelAxis.Cross, DeadEnd: true)), .. Down.Select((x, i) => new Lane(i + 11, 1, even && i == 0 ? x[..4] : x, TravelAxis.Cross, DeadEnd: !through || i == 3))]);
            var s = new Site { _map = map, _charger = charger, _db = store };
            s.Runtime = new SiteRuntime(map, [new FourWayModelAdapter("m"), BadModel.Wrap(new FourWayModelAdapter("bad"), () => { s.Planning?.Invoke(); return s.ModelBroken; })], s._cars, s._cars, s._clock, store);
            s.Runtime.PermitAvailable += s._cars.Told;
            await s.Runtime.SetInitialGoodsStateAsync(goods);
            return s;
        }

        /// <summary>车手上的路线里已经告诉它能走、还没走完的格，第一格是脚下</summary>
        public IReadOnlyList<int> ToldCells(int id) => _cars.ToldCells(id) is { Count: > 0 } cells ? cells : [Cell(id)];
        public int? LaneIdOf(int cell) => _map.Lanes!.FirstOrDefault(l => l.Cells.Contains(cell))?.LaneId;
        /// <summary>当作这时断电：另起一个内核，只按库里现在的内容重建（原来的照常跑）</summary>
        public async Task<SiteRuntime> RebuildAsync(InMemoryKernelStore db)
        {
            var copy = new InMemoryKernelStore { RouteSeq = db.RouteSeq };
            lock (db)
            {
                foreach (var x in db.Vehicles) copy.Vehicles.Add(x.Key, x.Value);
                foreach (var x in db.Leases) copy.Leases.Add(x.Key, x.Value);
                foreach (var x in db.RouteRows) copy.RouteRows.Add(x.Key, x.Value);
                foreach (var x in db.MoveRequests) copy.MoveRequests.Add(x.Key, x.Value);
            }
            var cars = new TestVehicles();
            var back = new SiteRuntime(_map, [new FourWayModelAdapter("m")], cars, cars, _clock, copy);
            await back.RecoverAsync();
            return back;
        }

        public Task PlanAsync(IEnumerable<int> active, IEnumerable<int> pending, IEnumerable<int>? reserved = null, IEnumerable<int>? pinned = null) =>
            Runtime.SetTrafficPlanAsync(new TrafficPlan(active.ToHashSet(), pending.ToHashSet(), (reserved ?? []).ToHashSet(), pinned?.ToHashSet()));

        public int Cell(int id) => _snap.Vehicles.Single(v => v.RmsId == id).LastConfirmed.CellIdx;
        /// <summary>正在给别的车让路，还没接着去原终点</summary>
        public bool Away(int id) => _snap.Vehicles.Single(v => v.RmsId == id).ContinuationGoal is not null;
        public bool Completed(int id, string request) => _snap.Vehicles.Single(v => v.RmsId == id).LastCompletedRequestId == request;
        public async Task<string?> RouteAsync(int id) => (await Runtime.QueryAsync()).Vehicles.Single(v => v.RmsId == id).RouteId;
        /// <summary>内核一拍最长用了多少毫秒</summary>
        public double MaxPumpMs { get; private set; }
        /// <summary>给这台车下发路线都出错；0 = 没有</summary>
        public int BadDispatch { set => _cars.BadDispatch = value; }
        /// <summary>已放行的格都走完了</summary>
        public bool GrantWalked(int id) => _snap.Vehicles.Single(v => v.RmsId == id) is var v && v.ConfirmedStep >= v.GrantedStep;
        public bool Idle(int id) => _snap.Vehicles.Single(v => v.RmsId == id).RouteId is null;
        public IReadOnlyList<int> LaneOf(int cell) => _map.Lanes!.First(l => l.Cells.Contains(cell)).Cells;

        /// <summary>“bad”车型算耗时会抛错</summary>
        public bool ModelBroken;
        /// <summary>“bad”车型每次算耗时先调它：模拟算路的这会儿场上变了</summary>
        public Action? Planning;
        /// <summary>时间过去一拍</summary>
        public void NextTick() => _clock.Advance(1000);
        /// <summary>车只走内核推送过的步（推送晚一点到，每次跑的先后不固定）；平时按内核里的放行直接走</summary>
        public bool OnlyTold;
        /// <summary>内核一拍里抛出来的错，有几次（同正式宿主：记下来，下一拍照常）</summary>
        public int PumpErrors { get; private set; }

        public async Task AddAsync(int id, int cell, string model = "m")
        {
            await Runtime.RegisterVehicleAsync(id, model, new Pose(1, cell, TravelAxis.Main));
            _cars.Report(id, null, new Pose(1, cell, TravelAxis.Main));
            _snap = await Runtime.QueryAsync();
        }

        /// <summary>几单同时下：都进了排队再处理堵车，不会前一单刚排上队就先叫后一台空闲的车让开</summary>
        public async Task<MoveResult[]> SubmitAsync(params (int Id, int Goal, int Priority)[] moves)
        {
            var res = await Task.WhenAll(moves.Select(m => Runtime.SubmitMoveAsync(MoveAdmission.Manual, m.Id, m.Goal, m.Priority, requestId: "R" + m.Id)));
            await LookAsync();
            return res;
        }

        private readonly HashSet<int> _broken = [];   // 故障的车不报空闲
        public void Break(int id) { _broken.Add(id); _cars.Break(id); }
        /// <summary>车报自己在不在行驶（没扫到格码时，内核靠它知道车没停）</summary>
        public void Moving(int id, bool on) => _cars.Moving(id, on);
        /// <summary>车读到这一格（误读，或真开到了那里），手上的路线不动</summary>
        public void Read(int id, int cell) => _cars.Here(id, new Pose(1, cell, TravelAxis.Main));
        /// <summary>手上还有路线的车停稳在这一格，报空闲</summary>
        public void Stopped(int id, int cell) => _cars.Idle(id, cell, _loaded.Contains(id), clean: false);
        public async Task<List<Alarm>> AlarmsAsync(int id, AlarmLevel level) => (await Runtime.QueryAsync()).Alarms.Where(a => a.RmsId == id && a.Level == level).ToList();
        /// <summary>断线</summary>
        public void Lose(int id) { _broken.Add(id); Hold.Add(id); _cars.Lose(id); }
        /// <summary>后端重启：内核按库里的重建，车停在原地报位置，之后报空闲</summary>
        public async Task RestartAsync(IEnumerable<int> goods)
        {
            var at = _snap.Vehicles.ToDictionary(v => v.RmsId, v => v.LastConfirmed);
            await Runtime.DisposeAsync();
            _cars.Forget();
            Runtime = new SiteRuntime(_map, [new FourWayModelAdapter("m")], _cars, _cars, _clock, _db);
            Runtime.PermitAvailable += _cars.Told;
            await Runtime.SetInitialGoodsStateAsync(goods);
            await Runtime.RecoverAsync();
            foreach (var (id, pose) in at) { _cars.Here(id, pose); _cars.Idle(id, pose.CellIdx, _loaded.Contains(id)); }
            await LookAsync();
            foreach (var (id, pose) in at) _cars.Here(id, pose);   // 登记以后内核要车再报一次位置
            await LookAsync();
        }
        /// <summary>断线的车连回来，先报自己停在哪</summary>
        public async Task BackAsync(int id, int cell) { _broken.Remove(id); Hold.Remove(id); _cars.Connect(id); _cars.Here(id, new Pose(1, cell, TravelAxis.Main)); await LookAsync(); }
        /// <summary>这时候读作业的指令记录会出错</summary>
        public bool TasksBroken;
        /// <summary>内核和派车最近记的日志，查问题时打印</summary>
        public async Task DumpAsync(string what, int last = 40) { Console.WriteLine("---- " + what); foreach (var a in (await Runtime.QueryAsync()).Alarms.TakeLast(last)) Console.WriteLine($"  {a.UtcAt:mm:ss} {a.Kind} {a.Message}"); foreach (var a in _co?.AlarmsSnapshot().TakeLast(last) ?? []) Console.WriteLine("  派车 " + a); }
        public VehicleView Car(int id) => _snap.Vehicles.Single(v => v.RmsId == id);
        public int Alarms(DispatchCoordinator co, string text) => co.AlarmsSnapshot().Count(a => a.Contains(text));
        /// <summary>人把车弄到别处，登记位置后重新上线</summary>
        public async Task RegisterAsync(int id, int cell)
        {
            _broken.Remove(id);
            await Runtime.ManualAsync(new ManualCommand.RegisterPosition(id, cell));
            _cars.Report(id, null, new Pose(1, cell, TravelAxis.Main));
            await LookAsync();
        }
        /// <summary>这些车不走也不报完成</summary>
        public readonly HashSet<int> Hold = [];
        /// <summary>停滞类记录的条数：警告、严重（这两种进报警）、日志</summary>
        public async Task<(int Warning, int Critical, int Info)> StalledAsync()
        {
            var all = (await Runtime.QueryAsync()).Alarms.Where(a => a.Kind == AlarmKind.VehicleStalled).GroupBy(a => a.Level).ToDictionary(g => g.Key, g => g.Count());
            return (all.GetValueOrDefault(AlarmLevel.Warning), all.GetValueOrDefault(AlarmLevel.Critical), all.GetValueOrDefault(AlarmLevel.Info));
        }
        public async Task LoadAsync(int id) { _loaded.Add(id); _cars.Load(id); _snap = await Runtime.QueryAsync(); }

        /// <summary>一拍一拍走：有许可的车每拍走一步，到末步报完成；默认最多 5 分钟</summary>
        public async Task<bool> UntilAsync(Func<bool> done, int ticks = 300, Func<Task>? each = null)
        {
            for (int i = 0; i < ticks && !done(); i++)
            {
                _clock.Advance(1000);
                foreach (int id in _snap.Vehicles.Select(v => v.RmsId).ToList())
                {
                    var v = _snap.Vehicles.Single(v => v.RmsId == id);
                    if (v.RouteId is null || Hold.Contains(id)) continue;
                    var route = _snap.Routes.First(r => r.Route.RouteId == v.RouteId).Route;
                    // 半路换了路线：旧路线先走到新路线的起点；一拍里换了几次，就一条一条走
                    if (_cars.Behind(id) is var (old, step))
                    {
                        _cars.Report(id, old, step);
                        Visited.Add((id, step.CellIdx));
                        continue;
                    }
                    if (v.ConfirmedStep < (OnlyTold ? Math.Min(v.GrantedStep, _cars.ToldStep(id)) : v.GrantedStep)) { _cars.Report(v.RmsId, v.RouteId, route.Poses[v.ConfirmedStep + 1]); Visited.Add((v.RmsId, route.Poses[v.ConfirmedStep + 1].CellIdx)); }
                    else if (v.ConfirmedStep == route.LastStep) _cars.Finish(v.RmsId, route.RouteId, route.LastStep);
                    else if (v.CancelPending) _cars.Stop(v.RmsId, route.RouteId, v.ConfirmedStep);   // 取消：放行的走完就停下报位置
                    await LookAsync();   // 报完位置可能又放行了几格，换路线时旧路线要走到最新放行的那一格
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { await Runtime.PumpAsync(); } catch (Exception) when (ModelBroken) { PumpErrors++; }
                MaxPumpMs = Math.Max(MaxPumpMs, sw.Elapsed.TotalMilliseconds);
                if (ReportIdle) Idle();
                await LookAsync();
                if (each is null) continue;
                await each();
                await LookAsync();
            }
            return done();
        }

        /// <summary>看一眼场上：记下退让过的车</summary>
        private async Task LookAsync()
        {
            _snap = await Runtime.QueryAsync();
            foreach (var v in _snap.Vehicles) if (v.ContinuationGoal is null) _away.Remove(v.RmsId); else if (_away.Add(v.RmsId)) EvadedFrom.Add(v.LastConfirmed.CellIdx);
            Evaded.UnionWith(_snap.Vehicles.Where(v => v.ContinuationGoal is not null).Select(v => v.RmsId));
        }

        /// <summary>带派车执行器跑，返回作业库</summary>
        public async Task<InMemoryJobStore> DispatchAsync(Func<bool> done, int ticks = 120)
        {
            var (store, _) = StartDispatch(null);
            await RunAsync(() => done() && store.All().All(j => j.Status == JobStatus.Completed), ticks);
            return store;
        }

        public (InMemoryJobStore Store, DispatchCoordinator Co) StartDispatch(ChargingConfig? charging, IReadOnlyList<(int, int)>? oneWay = null, Func<int, Task>? park = null, Func<bool>? lost = null, Func<IReadOnlyList<JamReport>>? jams = null, Func<MoveRequest, SubmitOutcome?>? refuse = null, (int, int, int)? ratio = null, int? broken = null, Func<string, object?[], bool>? boom = null)
        {
            IMoveGateway gateway = new KernelMoveGateway(Runtime);
            if (boom is not null) gateway = BoomHook.Wrap(gateway, boom);
            if (park is not null) gateway = ParkHook.Wrap(gateway, park);
            if (lost is not null) gateway = LostHook.Wrap(gateway, lost);
            if (refuse is not null) gateway = RefuseHook.Wrap(gateway, refuse);
            if (jams is not null) gateway = JamHook.Wrap(gateway, jams);
            if (broken is int bad) { gateway = BreakHook.Wrap(gateway, bad); _faulty = true; }
            if (Wrap is not null) gateway = Wrap(gateway);
            _store = new InMemoryJobStore("s");
            _telemetry = new TelemetryStore();
            var cfg = StrategyConfig.Default(_map.ConfigVersion);
            cfg = cfg with { Dispatch = cfg.Dispatch with { InOutRatio = ratio } };
            if (charging is not null) cfg = cfg with { Charging = charging with { MaxQueueLength = 0 } };
            var builder = new StrategySnapshotBuilder("s", Runtime, _map, () => cfg, _store, _telemetry, [], _charger is int c ? [new ChargerConfig("C1", 1, c, TravelAxis.Main)] : [], () => _clock.UtcNow);
            _co = new DispatchCoordinator("s", cfg, _map, new Dictionary<string, IVehicleAdapter> { ["m"] = new FourWayModelAdapter("m") }, _store, gateway, builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => _clock.UtcNow) { OneWay = oneWay ?? [], TasksOfJob = TasksAsync, CheckStations = Stations is not null, LiftBlockedOf = r => BlockedLift?.Invoke(r), LiftWaitOf = r => WaitLift?.Invoke(r) };
            return (_store, _co);
        }

        /// <summary>下一单（同桥接：同时告诉执行器出入库计划）</summary>
        public async Task JobAsync(string id, int from, int to)
        {
            var j = new JobRecord { JobId = id, Kind = IntentKind.Transport, Pickup = new PoseGoal(1, from), Dropoff = new PoseGoal(1, to), OrderTimeUtc = _clock.UtcNow, Abortable = true };
            await _store.AddAsync(j);
            _jobs.Add(j);
            Dictionary<int, PlannedCargo> Plan(Func<JobRecord, int> cell) => _jobs.Where(x => Storage.Contains(cell(x))).GroupBy(cell).ToDictionary(g => g.Key, g => new PlannedCargo(g.First().JobId));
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
        /// <summary>托板升着、没检测到货的车</summary>
        public readonly HashSet<int> Unclear = [];
        private void Idle() { foreach (var v in _snap.Vehicles.Where(v => v.RouteId is null && !_broken.Contains(v.RmsId))) if (Unclear.Contains(v.RmsId)) _cars.Raised(v.RmsId, v.LastConfirmed.CellIdx); else _cars.Idle(v.RmsId, v.LastConfirmed.CellIdx, _loaded.Contains(v.RmsId)); }
        private Task<IReadOnlyList<DeviceTask>> TasksAsync(string job) => TasksBroken ? Task.FromException<IReadOnlyList<DeviceTask>>(new TimeoutException("测试：指令记录读不出来")) : Task.FromResult<IReadOnlyList<DeviceTask>>(_store.Get(job)?.ClaimedBy is int r
            ? [new DeviceTask(1, r, "R", 1, DeviceTaskKind.Straight, 0, 1, Cell(r), Cell(r), TravelAxis.Main, DeviceTaskStatus.Completed, _clock.UtcNow)] : []);

        /// <summary>带派车执行器跑；充电位上的车到了就算开始充</summary>
        public Task<bool> RunAsync(Func<bool> done, int ticks = 200) => UntilAsync(done, ticks, async () =>
        {
            var ks = await Runtime.QueryAsync();
            foreach (var v in ks.Vehicles) _telemetry.Report(v.RmsId, Soc.GetValueOrDefault(v.RmsId, 80), _clock.UtcNow, _clock.UtcNow.Ticks);
            if (Stations is { } state) _co.SetStations(_store.All().SelectMany(j => new[] { (j.JobId, false), (j.JobId, true) }).ToDictionary(x => x, _ => state), _co.StationStamp);
            try { await _co.TickAsync(ks.NowTick); await _co.CurrentRound; }
            catch (Exception) when (_faulty) { }   // 同正式宿主：记日志，下一拍照常
        });

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }
}

/// <summary>交给内核的请求没送到、也没有回音</summary>
public class LostHook : System.Reflection.DispatchProxy
{
    private IMoveGateway _inner = null!;
    private Func<bool> _lost = null!;
    public static IMoveGateway Wrap(IMoveGateway inner, Func<bool> lost)
    {
        var p = Create<IMoveGateway, LostHook>();
        (((LostHook)(object)p)._inner, ((LostHook)(object)p)._lost) = (inner, lost);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) =>
        m!.Name == nameof(IMoveGateway.SubmitAsync) && _lost() ? Task.FromResult(new SubmitOutcome(SubmitStatus.Unknown, "测试：没有回音")) : m.Invoke(_inner, a);
}

/// <summary>替内核回答提交：返回非空就是拒绝</summary>
public class RefuseHook : System.Reflection.DispatchProxy
{
    private IMoveGateway _inner = null!;
    private Func<MoveRequest, SubmitOutcome?> _refuse = null!;
    private readonly HashSet<string> _refused = [];
    public static IMoveGateway Wrap(IMoveGateway inner, Func<MoveRequest, SubmitOutcome?> refuse)
    {
        var p = Create<IMoveGateway, RefuseHook>();
        (((RefuseHook)(object)p)._inner, ((RefuseHook)(object)p)._refuse) = (inner, refuse);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
    {
        if (m!.Name == nameof(IMoveGateway.SubmitAsync) && _refuse((MoveRequest)a![0]!) is { } no) { _refused.Add(((MoveRequest)a[0]!).RequestId); return Task.FromResult(no); }
        return m.Name == nameof(IMoveGateway.QueryRequestsAsync) ? QueryAsync((IEnumerable<string>)a![0]!) : m.Invoke(_inner, a);
    }
    private async Task<IReadOnlyDictionary<string, RequestState>> QueryAsync(IEnumerable<string> ids) =>
        (await _inner.QueryRequestsAsync(ids)).ToDictionary(x => x.Key, x => _refused.Contains(x.Key) ? RequestState.Rejected : x.Value);
}

/// <summary>这个车型算耗时会抛错：模拟某一台车的数据有问题</summary>
public class BadModel : System.Reflection.DispatchProxy
{
    private IVehicleAdapter _inner = null!;
    private Func<bool> _broken = null!;
    public static IVehicleAdapter Wrap(IVehicleAdapter inner, Func<bool> broken)
    {
        var p = Create<IVehicleAdapter, BadModel>();
        (((BadModel)(object)p)._inner, ((BadModel)(object)p)._broken) = (inner, broken);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m!.Name == nameof(IVehicleAdapter.GetDuration) && _broken() ? throw new InvalidOperationException("测试：这台车算不出耗时") : m.Invoke(_inner, a);
}

/// <summary>指定的调用直接抛错</summary>
public class BoomHook : System.Reflection.DispatchProxy
{
    private IMoveGateway _inner = null!;
    private Func<string, object?[], bool> _boom = null!;
    public static IMoveGateway Wrap(IMoveGateway inner, Func<string, object?[], bool> boom)
    {
        var p = Create<IMoveGateway, BoomHook>();
        (((BoomHook)(object)p)._inner, ((BoomHook)(object)p)._boom) = (inner, boom);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => _boom(m!.Name, a ?? []) ? throw new TimeoutException("测试：调用出错") : m.Invoke(_inner, a);
}

/// <summary>给这台车选停点时总出错</summary>
public class BreakHook : System.Reflection.DispatchProxy
{
    private IMoveGateway _inner = null!;
    private int _rms;
    public static IMoveGateway Wrap(IMoveGateway inner, int rms)
    {
        var p = Create<IMoveGateway, BreakHook>();
        (((BreakHook)(object)p)._inner, ((BreakHook)(object)p)._rms) = (inner, rms);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) =>
        m!.Name == nameof(IMoveGateway.PickParkingAsync) && (int)a![0]! == _rms ? Task.FromException<int?>(new InvalidOperationException("测试：选停点出错")) : m.Invoke(_inner, a);
}

/// <summary>替内核报堵车</summary>
public class JamHook : System.Reflection.DispatchProxy
{
    private IMoveGateway _inner = null!;
    private Func<IReadOnlyList<JamReport>> _jams = null!;
    public static IMoveGateway Wrap(IMoveGateway inner, Func<IReadOnlyList<JamReport>> jams)
    {
        var p = Create<IMoveGateway, JamHook>();
        (((JamHook)(object)p)._inner, ((JamHook)(object)p)._jams) = (inner, jams);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m!.Name == nameof(IMoveGateway.TakeJamsAsync) ? Task.FromResult(_jams()) : m.Invoke(_inner, a);
}

/// <summary>内核给驮货车选好停点以后插一脚：模拟选点和提交之间场上变了</summary>
public class ParkHook : System.Reflection.DispatchProxy
{
    private IMoveGateway _inner = null!;
    private Func<int, Task> _parked = null!;
    public static IMoveGateway Wrap(IMoveGateway inner, Func<int, Task> parked)
    {
        var p = Create<IMoveGateway, ParkHook>();
        ((ParkHook)(object)p)._inner = inner;
        ((ParkHook)(object)p)._parked = parked;
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) =>
        m!.Name == nameof(IMoveGateway.PickParkingAsync) && a![1] is int ? PickAsync((int)a[0]!, (int?)a[1], (IReadOnlySet<int>?)a[2], (bool)a[3]!) : m.Invoke(_inner, a);
    private async Task<int?> PickAsync(int rms, int? goal, IReadOnlySet<int>? avoid, bool clearWay)
    {
        var cell = await _inner.PickParkingAsync(rms, goal, avoid, clearWay);
        if (cell is int c) await _parked(c);
        return cell;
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
    private readonly Dictionary<int, List<(Route Route, int At)>> _routes = [];   // 车 → 收到、还没走完的路线和走到第几步；最后一条是内核现在的，前面的先走到下一条的起点
    private List<(Route Route, int At)> RoutesOf(int id) { lock (_routes) return _routes.TryGetValue(id, out var l) ? l : _routes[id] = []; }

    private readonly Dictionary<string, int> _told = [];   // 路线 → 告诉过车能走到第几步
    public void Told(PermitPush p) { lock (_told) _told[p.RouteId] = Math.Max(_told.GetValueOrDefault(p.RouteId), p.GrantedToStep); }
    private int ToldStep(string route) { lock (_told) return _told.GetValueOrDefault(route); }
    /// <summary>手上最后一条路线，内核告诉过能走到第几步</summary>
    public int ToldStep(int id) => RoutesOf(id) is [.., var last] ? ToldStep(last.Route.RouteId) : 0;
    /// <summary>旧路线走到新路线的起点为止。路线可能走回头、两次经过那里：走到放行范围里的后一次</summary>
    private int EndOf(Route old, int at, Route next)
    {
        var hits = Enumerable.Range(at, old.LastStep - at + 1).Where(s => old.Poses[s] == next.Poses[0]).ToList();
        return hits.Count == 0 ? at : hits.LastOrDefault(s => s <= ToldStep(old.RouteId), hits[0]);
    }
    public IReadOnlyList<int> ToldCells(int id)
    {
        var cells = new List<int>();
        var l = RoutesOf(id);
        for (int i = 0; i < l.Count; i++)
        {
            var (r, at) = l[i];
            int end = i == l.Count - 1 ? Math.Max(at, ToldStep(id)) : EndOf(r, at, l[i + 1].Route);
            cells.AddRange(Enumerable.Range(at, end - at + 1).Select(s => r.Poses[s].CellIdx));
        }
        return [.. cells.Distinct()];
    }

    /// <summary>还没走完的旧路线，下一步走到哪；没有返回 null</summary>
    public (string RouteId, Pose Step)? Behind(int id)
    {
        for (var l = RoutesOf(id); l.Count > 1; l.RemoveAt(0))
        {
            var (r, at) = l[0];
            if (EndOf(r, at, l[1].Route) > at) return (r.RouteId, r.Poses[at + 1]);
        }
        return null;
    }

    public int BadDispatch;
    public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) { if (rmsId == BadDispatch) return Task.FromException(new TimeoutException("测试：下发出错")); RoutesOf(rmsId).Add((route, 0)); TaskProgress?.Invoke(new(rmsId, route.RouteId, KernelTaskStatus.Accepted)); return Task.CompletedTask; }
    public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
    public Task InvalidateCommandsAsync(int rmsId, string requestId, bool offlineByHand, CancellationToken ct = default) { RoutesOf(rmsId).Clear(); CommandsInvalidated?.Invoke(new(rmsId, requestId, true)); return Task.CompletedTask; }
    public void Report(int id, string? route, Pose pose)
    {
        var l = RoutesOf(id);
        if (l.FindIndex(x => x.Route.RouteId == route) is >= 0 and int i) l[i] = l[i] with { At = l[i].At + 1 }; else l.Clear();
        PositionChanged?.Invoke(new(id, route, ++_seq, null, PositionSource.CellArrival, pose));
    }
    /// <summary>只报现在停在哪，手上的路线不动</summary>
    public void Here(int id, Pose pose) => PositionChanged?.Invoke(new(id, null, ++_seq, null, PositionSource.CellArrival, pose));
    /// <summary>后端重启：以前收到的路线都作废</summary>
    public void Forget() { lock (_routes) _routes.Clear(); }
    public void Finish(int id, string route, int step) { RoutesOf(id).RemoveAll(x => x.Route.RouteId == route); Progress(id, route, KernelTaskStatus.Completed, step); }
    private void Progress(int id, string route, KernelTaskStatus status, int step) => TaskProgress?.Invoke(new(id, route, status, step));
    public void Stop(int id, string route, int step) { RoutesOf(id).RemoveAll(x => x.Route.RouteId == route); Progress(id, route, KernelTaskStatus.Cancelled, step); }
    /// <summary>车报自己在不在行驶</summary>
    public void Moving(int id, bool on) => Telemetry?.Invoke(new(id, 80, Moving: on));
    public void Break(int id) => Faulted?.Invoke(new(id, "T1", "测试故障"));
    public void Lose(int id) => Offline?.Invoke(new(id));
    public void Connect(int id) => Online?.Invoke(new(id));
    public void Load(int id, bool on = true) => Telemetry?.Invoke(new(id, 80, on ? LoadState.Loaded : LoadState.Empty));
    public void Idle(int id, int cell, bool carrying, bool clean = true) => IdleConfirmed?.Invoke(new(id, cell, clean, carrying, carrying));
    /// <summary>空闲，托板升着却没检测到货：车上有没有货说不清</summary>
    public void Raised(int id, int cell) => IdleConfirmed?.Invoke(new(id, cell, true, null, false));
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
