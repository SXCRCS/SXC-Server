using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>
/// 层间线头对头（真实内核，假车拿到许可就走）。两层同图，每层：
/// 第 3 行 x=2~9 是通道；x=2 向上是层间线（y=2、y=1，y=0 提升机格）；x=4 向上两格，尽头 y=1 是另一台提升机格；x=6 向上两格是能让车的岔道（车身连车尾要完全让出通道，所以要两格）。
/// </summary>
static partial class StandoffTests
{
    private const int W = 10, H = 4;
    private static int At(int layer, int x, int y) => (layer - 1) * W * H + y * W + x;

    public static async Task RunAsync(Action<bool, string> check)
    {
        // 车 1 在 -03 位取完货要出来，车 2 已有路线要进 -02 位，停在口上
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(2, At(1, 9, 3));
            var go = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 1), requestId: "IN");
            check(go.Accepted, "头对头：车 2 进层间线的路线受理");
            await s.AddAsync(1, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            bool done = await s.UntilAsync(() => s.Cell(1) == At(1, 9, 3) && s.Cell(2) == At(1, 2, 1));
            check(done, $"头对头：外面的车先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
            check(s.Visited.Contains((2, At(1, 6, 1))) && !s.Visited.Any(v => s.Lifts.Contains(v.Cell)), "让路：退到 x=6 的岔道，不躲进更近的提升机格");
        }
        // 一前一后去同一条层间线：前车（停在口上，或已经站在后车要去的外格上）去里格，后车的路线先定了外格。一条线只能一台车：前车进去，后车在外面等，前车走了它才进
        foreach (int front in new[] { At(1, 2, 3), At(1, 2, 2) })
        {
            await using var s = await Site.CreateAsync();
            string what = front == At(1, 2, 3) ? "一前一后" : "站在预定格上";
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 2), requestId: "OUTER");
            await s.AddAsync(1, front);
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 5, 3)), $"{what}：后车开到前车后面停下，两个口对着的格都不停");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 2, 1), requestId: "INNER");
            check(await s.UntilAsync(() => s.Cell(1) == At(1, 2, 1)) && s.Cell(2) != At(1, 2, 2), $"{what}：后车预定了外格，照样是前车先进（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
            await s.UntilAsync(() => false, 30);
            check(s.Cell(1) == At(1, 2, 1) && s.Cell(2) != At(1, 2, 2), $"{what}：线上有车，后车一直在外面等（车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            check(await s.UntilAsync(() => s.Cell(1) == At(1, 9, 3) && s.Cell(2) == At(1, 2, 2)), $"{what}：前车出来以后，后车进去（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
        }
        // 退让以后，原终点上有车在等提升机：等它真走了再回去，不按它的计划提前开回去把出口又堵上
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 1), requestId: "IN");
            await s.AddAsync(1, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            s.Hold.Add(1);   // 先不让里面的车走，免得外面的车当拍就回去
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 6, 2), 60), "退让后回去：外面的车已退开，停在紧挨轨道的格（停稳后不挡轨道）");
            s.Hold.Add(3);
            await s.AddAsync(3, At(1, 2, 1));
            var up = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, At(2, 9, 3), requestId: "UP");
            check(up.Accepted, $"退让后回去：原终点上的车要乘提升机走，先等着（{up.Message}）");
            s.Hold.Remove(1);
            await s.UntilAsync(() => false, 20);
            check(s.Cell(2) == At(1, 6, 2), $"退让后回去：原终点上还停着车时不回去（车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 2, 1) && s.Cell(3) == At(2, 9, 3)), "退让后回去：它走了以后接着去原终点" + await s.WhyAsync());
        }
        // 两台都没有路线，各自要走的路被对方占着
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.AddAsync(2, At(1, 3, 3));
            check((await s.SubmitAsync((1, At(1, 9, 3), "OUT"), (2, At(1, 2, 1), "IN"))).All(r => r.Queued), "互相堵路：两台都在排队");
            bool done = await s.UntilAsync(() => s.Cell(1) == At(1, 9, 3) && s.Cell(2) == At(1, 2, 1));
            check(done, $"互相堵路：一台先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
        }
        // 前车占着提升机：后面的车等多久都不动，不换路、不让路
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP1");
            check(await s.UntilAsync(() => s.Cell(1) == At(1, 2, 0), 30), "等提升机：前车进了轿厢");
            s.Hold.Add(1);
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 1), requestId: "IN");
            await s.UntilAsync(() => false, 30);
            var (at, logs) = (s.Cell(2), (await s.Runtime.QueryAsync()).Alarms.Count);
            await s.UntilAsync(() => false, 60);
            check(s.Cell(2) == at && at != At(1, 9, 3) && (await s.Runtime.QueryAsync()).Alarms.Count == logs, $"等提升机：前车占着提升机，后面的车等 60 拍也不动（车2 在 {s.Cell(2)}）" + await s.WhyAsync());
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 2, 1)), "等提升机：前车一走就接着进");
        }
        // 进了轿厢才发现乘不过去（目标层的梯口还有车）：在轿厢里等，不换路开回来；那台车弄走了接着乘
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
            await s.AddAsync(3, At(2, 2, 0));
            bool inside = await s.UntilAsync(() => s.Cell(1) == At(1, 2, 0), 30);
            await s.UntilAsync(() => false, 60);
            check(inside && s.Cell(1) == At(1, 2, 0) && (await s.Runtime.TakeJamsAsync()).Count == 0, $"轿厢里：乘不过去就在轿厢里等，不从原来那层开出来，任务也不放回（车1 在 {s.Cell(1)}）" + await s.WhyAsync());
            await s.PlaceAsync(3, At(2, 6, 1));   // 人把车弄走
            check(await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3)) && s.Visited.SkipWhile(x => x.Cell != At(1, 2, 0)).Where(x => x.RmsId == 1).All(x => x.Cell == At(1, 2, 0) || x.Cell >= At(2, 0, 0)), $"轿厢里：堵路的车一走就接着乘，走到终点（车1 在 {s.Cell(1)}）" + await s.WhyAsync());
        }
        // 两层各有一台车停在同一台提升机的层间线里，要互换：后到的那单不接。没有单的那台开出来，先到的乘过去
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.AddAsync(2, At(2, 2, 2));
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
            int Goal(int id) => id == 1 ? At(2, 9, 3) : At(1, 9, 3);
            var res = await s.SubmitAsync((1, Goal(1), "UP"), (2, Goal(2), "DOWN"));
            int no = res[1].BlockedBy is null ? 1 : 2, yes = 3 - no;
            check(res[no - 1].BlockedBy == yes && res[yes - 1].BlockedBy is null, $"两层互换：后到的不接（{res[no - 1].Message}）");
            check(await s.UntilAsync(() => s.Cell(yes) == Goal(yes), 120), $"两层互换：先到的乘过去走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
            s.LiftDone(yes, 1);
            check((await s.SubmitAsync((no, Goal(no), "AGAIN")))[0] is { BlockedBy: null } && await s.UntilAsync(() => s.Cell(no) == Goal(no), 120), $"两层互换：另一台再下单，也走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
        // 提升机已经给了要上来的车，出口的层间线里停着的车不能接要坐这台提升机的单
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 9, 3));
            await s.AddAsync(2, At(2, 4, 2));
            s.Hold.Add(1);
            s.Hold.Add(2);
            await s.AddAsync(3, At(2, 2, 2));
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(1), "测试：只留一台"));
            await s.PlaceAsync(2, At(2, 6, 1));
            check((await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP")).Accepted, "提升机给了下面的车");
            await s.PlaceAsync(2, At(2, 4, 2));
            var down = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 9, 3), requestId: "DOWN");
            check(down is { Accepted: false, Queued: false, BlockedBy: 1 }, $"停在它出口层间线里的车，要坐同一台提升机的单先不接（{down.Message}）");
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3), 120), $"里面没有单的车开出来，下面的车上来走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
        // 换了路线、旧路线的"换层结束"才报上来：新路线还要乘这台提升机，不能放给别的车，不然两台车同时叫梯
        await using (var s = await Site.CreateAsync())
        {
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
            await s.AddAsync(1, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
            await s.UntilAsync(() => false, 2);
            s.Hold.Add(1);
            await s.AddAsync(2, At(2, 6, 1));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 6, 1), requestId: "DOWN");
            s.LiftDone(1, 1);
            await s.UntilAsync(() => false, 5);
            check(await s.LiftOwnerAsync(1) == 1, $"晚到的换层结束：提升机还归要乘它的车（现在归车{await s.LiftOwnerAsync(1)}）");
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3)), "晚到的换层结束：乘完走到终点" + await s.WhyAsync());
            s.LiftDone(1, 1);
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 6, 1)), "晚到的换层结束：真乘完再报就放开，后面的车接着乘" + await s.WhyAsync());
        }
        // 计划上甲先走，提升机却先给了乙（甲那时出不来）：甲要等乙用完才能动，乙不能再让甲先走
        await using (var s = await Site.CreateAsync())
        {
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
            await s.AddAsync(3, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, At(2, 4, 2), requestId: "FIRST");
            await s.UntilAsync(() => false, 1);
            s.Hold.Add(3);
            await s.AddAsync(1, At(1, 4, 2));
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "A");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(2, 6, 1), requestId: "B");
            s.Hold.Clear();
            await s.UntilAsync(() => s.Cell(3) == At(2, 4, 2));
            await s.UntilAsync(() => false, 120);   // 等到两台都过了计划出发的时间
            await s.AddAsync(4, At(1, 6, 1));
            await s.PlaceAsync(4, At(1, 4, 3));     // 车1 的门口被挡一下
            s.LiftDone(3, 1);
            await s.UntilAsync(() => false, 1);
            check(await s.LiftOwnerAsync(1) == 2, $"占着提升机的先走：车1 出不来，提升机给了车2（现在归车{await s.LiftOwnerAsync(1)}）");
            await s.PlaceAsync(4, At(1, 6, 1));     // 人把它弄走
            check(await s.UntilAsync(() => s.Cell(2) == At(2, 6, 1), 200), $"占着提升机的先走：车2 不等还没占上提升机的车1（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
            s.LiftDone(2, 1);
            check(await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3)), $"占着提升机的先走：车1 随后也走到终点（车1 在 {s.Cell(1)}）" + await s.WhyAsync());
        }
        // 轿厢里的车要从这个口出来，口里的车刚取完货要往外走：轿厢里的车过不来，它的计划不用让，口里的先走
        await using (var s = await Site.CreateAsync())
        {
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
            await s.AddAsync(3, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, At(2, 4, 2), requestId: "FIRST");
            await s.UntilAsync(() => false, 1);
            await s.AddAsync(1, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");   // 计划排在车3 后面，等提升机
            await s.UntilAsync(() => s.Cell(3) == At(2, 4, 2));
            await s.AddAsync(2, At(2, 2, 1));
            await s.UntilAsync(() => false, 120);   // 车1 过了计划的时间还没坐上
            var up = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(2, 6, 1), requestId: "OUT");
            s.Hold.Add(2);
            s.LiftDone(3, 1);
            await s.AddAsync(5, At(1, 6, 1));
            check(s.ComingOut(5, At(2, 2, 2)) is null, "提升机口：轿厢里还没有车，外面的车可以进口");
            check(await s.UntilAsync(() => s.Cell(1) == At(1, 2, 0), 60), $"口里的先走：车1 进了轿厢，出口里有车2（车1 在 {s.Cell(1)}，车2 {up.Message}）");
            check(s.ComingOut(5, At(2, 2, 2)) == 1 && s.ComingOut(5, At(2, 2, 1)) == 1 && s.ComingOut(5, At(2, 3, 3)) is null && s.ComingOut(5, At(1, 2, 2)) is null, "提升机口：轿厢里的车1 要从 2 层这个口出来，外面的车先不进这个口，别的口、口外不管");
            check(s.ComingOut(2, At(2, 2, 2)) is null, "提升机口：已经在口里的车2 不受限制，先办完先走");
            s.Hold.Clear();
            bool done = await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3) && s.Cell(2) == At(2, 6, 1));
            check(done, $"口里的先走：两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
        }
        // 车占着提升机换了路线，出口层间线里的车接了要坐这台提升机的单；这时不能再换回乘这台提升机的路线
        await using (var s = await Site.CreateAsync())
        {
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(2), "测试：只留一台"));
            await s.AddAsync(4, At(1, 6, 3));
            s.Hold.Add(4);                          // 前面有车没走开，车1 占上提升机后停在半路
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 4, At(1, 4, 2), requestId: "AHEAD");
            await s.AddAsync(1, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
            await s.UntilAsync(() => s.Cell(1) == At(1, 7, 3), 20);
            s.Hold.Add(1);
            var side = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "SIDE");
            check(side.Accepted, $"换回乘梯：车1 改去同层（{side.Message}）");
            await s.AddAsync(2, At(2, 2, 2));
            var down = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 6, 1), requestId: "DOWN");
            check(down.Accepted && await s.LiftOwnerAsync(1) == 1, $"换回乘梯：准备，提升机还没放开，出口里的车已接了单（{down.Message}）");
            var again = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP2");
            check(!again.Accepted && again.Message.Contains("互相等死"), $"换回乘梯：会和出口里的车互相等死，先不换（{again.Message}）");
            s.Hold.Clear();
            s.LiftDone(1, 1);
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 6, 1)), $"换回乘梯：提升机放开后，出口里的车先乘走（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）" + await s.WhyAsync());
            s.LiftDone(2, 1);
            check(await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3)), $"换回乘梯：随后车1 也走到终点（车1 在 {s.Cell(1)}）" + await s.WhyAsync());
        }
        // 出口被一台不动的车堵住：同层移动只能排队，不能坐提升机从别的层绕过去
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.AddAsync(2, At(1, 3, 3));
            var r = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            check(!r.Accepted && r.Queued, "同层移动：本层的路被挡住时排队，不乘提升机绕到别的层");
            r = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
            check(r.Accepted && await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3)), "去别的层照常乘提升机");
        }
    }

    private sealed partial class Site : IAsyncDisposable
    {
        public required SiteRuntime Runtime;
        public required HashSet<int> Lifts;
        public readonly List<(int RmsId, int Cell)> Visited = [];
        public readonly HashSet<int> Hold = [];   // 有许可也先不走的车
        private readonly Dictionary<int, (Route Route, int At, int Granted)> _walking = [];   // 半路换了路线：先把旧路线已放行的格走完
        private readonly FakeVehicles _cars = new();
        private readonly FakeClock _clock = new();
        private SiteSnapshot _snap = null!;

        /// <param name="end">轨道往左多一格 x=1，层间线里的空闲车出来以后有地方去</param>
        public static Task<Site> CreateAsync(bool end = false)
        {
            HashSet<(int, int)> open = [.. end ? new[] { (1, 3) } : [], .. Enumerable.Range(2, 8).Select(x => (x, 3)), (2, 2), (2, 1), (2, 0), (4, 2), (4, 1), (6, 2), (6, 1)];
            var cells = Enumerable.Range(0, 2 * W * H).Select(i => new CellMeta(i, i % W, i % (W * H) / W, open.Contains((i % W, i % (W * H) / W)) ? CellType.Road : CellType.Wall)).ToArray();
            FacilityResource Lift(int id, int cell) => new(ResourceKind.Lift, id, $"L{id}", [new(1, cell), new(2, cell)], LiftSecPerLayer: 5, LiftFixedSec: 5);
            var map = new SiteMap(W, H, cells, Layers: [1, 2], Facilities: [Lift(1, 2), Lift(2, W + 4)]);
            var s = new Site { Runtime = null!, Lifts = map.LiftCells() };
            s.Runtime = new SiteRuntime(map, [new FourWayModelAdapter("m")], s._cars, s._cars, s._clock);
            return Task.FromResult(s);
        }

        /// <summary>内核告警（只在失败时有用）</summary>
        public async Task<string> WhyAsync() => Environment.GetEnvironmentVariable("STANDOFF_TRACE") != "1" ? "" : string.Concat((await Runtime.QueryAsync()).Alarms.Take(40).Select(a => $"\n    {a.UtcAt:mm:ss} {a.Message}"));

        public int Cell(int id) => _snap.Vehicles.Single(v => v.RmsId == id).LastConfirmed.CellIdx;

        /// <summary>车离开层间线、换层结束，提升机放开（平时由执行器报）</summary>
        public void LiftDone(int id, int lift) => _cars.LiftDone(id, lift);

        /// <summary>内核判断：id 这台车想进 cell 这个提升机口时，轿厢里要从这里出来的是哪台车</summary>
        public int? ComingOut(int id, int cell)
        {
            const System.Reflection.BindingFlags Inner = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            object zone = typeof(SiteRuntime).GetField("_lifts", Inner)!.GetValue(Runtime)!;
            var cars = (System.Collections.IDictionary)typeof(SiteRuntime).GetField("_vehicles", Inner)!.GetValue(Runtime)!;
            return (int?)zone.GetType().GetMethod("ComingOut", Inner)!.Invoke(zone, [cars[id], cell]);
        }

        /// <summary>这台提升机现在归哪台车</summary>
        public async Task<int?> LiftOwnerAsync(int lift) => (await Runtime.QueryAsync()).Leases.FirstOrDefault(l => l.Resource.Kind == ResourceKind.Lift && l.Resource.Id == lift && l.Status == LeaseStatus.Held)?.OwnerRmsId;

        /// <summary>人把车弄到别处，登记位置后重新上线</summary>
        public async Task PlaceAsync(int id, int cell)
        {
            await Runtime.ManualAsync(new ManualCommand.RegisterPosition(id, cell));
            _cars.Report(id, null, new Pose(cell / (W * H) + 1, cell, TravelAxis.Main));
            _snap = await Runtime.QueryAsync();
        }

        /// <summary>几单同时下：都进了排队再处理堵车，不会前一单刚排上队就先叫后一台空闲的车让开</summary>
        public async Task<MoveResult[]> SubmitAsync(params (int Id, int Goal, string Request)[] moves)
        {
            var res = await Task.WhenAll(moves.Select(m => Runtime.SubmitMoveAsync(MoveAdmission.Manual, m.Id, m.Goal, requestId: m.Request)));
            _snap = await Runtime.QueryAsync();
            Remember();
            return res;
        }

        private void Remember()
        {
            foreach (var v in _snap.Vehicles.Where(v => v.RouteId is not null && !(_walking.TryGetValue(v.RmsId, out var w) && w.Route.RouteId != v.RouteId && w.At < w.Granted)))
                _walking[v.RmsId] = (_snap.Routes.First(r => r.Route.RouteId == v.RouteId).Route, v.ConfirmedStep, v.GrantedStep);
        }

        public async Task AddAsync(int id, int cell)
        {
            var pose = new Pose(cell / (W * H) + 1, cell, TravelAxis.Main);
            await Runtime.RegisterVehicleAsync(id, "m", pose);
            _cars.Report(id, null, pose);
            _snap = await Runtime.QueryAsync();
        }

        /// <summary>一拍一拍走：有许可的车每拍走一步，到末步报完成；默认最多 5 分钟</summary>
        public async Task<bool> UntilAsync(Func<bool> done, int ticks = 300)
        {
            for (int i = 0; i < ticks && !done(); i++)
            {
                _clock.Advance(1000);
                foreach (int id in _snap.Vehicles.Select(v => v.RmsId).ToList())
                {
                    _snap = await Runtime.QueryAsync();
                    var v = _snap.Vehicles.Single(v => v.RmsId == id);
                    if (v.RouteId is null || Hold.Contains(id)) continue;
                    var route = _snap.Routes.First(r => r.Route.RouteId == v.RouteId).Route;
                    if (_walking.TryGetValue(v.RmsId, out var old) && old.Route.RouteId != v.RouteId && old.At < old.Granted)
                    {
                        _cars.Report(v.RmsId, old.Route.RouteId, old.Route.Poses[old.At + 1]);
                        Visited.Add((v.RmsId, old.Route.Poses[old.At + 1].CellIdx));
                        _walking[v.RmsId] = old with { At = old.At + 1 };
                        continue;
                    }
                    if (v.ConfirmedStep < v.GrantedStep)
                    {
                        var to = route.Poses[v.ConfirmedStep + 1];
                        _cars.Report(v.RmsId, v.RouteId, to);
                        Visited.Add((v.RmsId, to.CellIdx));
                    }
                    else if (v.ConfirmedStep == route.LastStep) _cars.Finish(v.RmsId, route.RouteId, route.LastStep);
                    _snap = await Runtime.QueryAsync();
                    Remember();
                }
                await Runtime.PumpAsync();
                _snap = await Runtime.QueryAsync();
                Remember();
            }
            return done();
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }

    private sealed class FakeClock : IClock
    {
        public DateTime UtcNow { get; private set; } = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        public void Advance(int ms) => UtcNow = UtcNow.AddMilliseconds(ms);
    }

    private sealed partial class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
    {
        private long _seq;
        public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) { TaskProgress?.Invoke(new(rmsId, route.RouteId, KernelTaskStatus.Accepted)); return Task.CompletedTask; }
        public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
        public Task InvalidateCommandsAsync(int rmsId, string requestId, bool offlineByHand, CancellationToken ct = default) { CommandsInvalidated?.Invoke(new(rmsId, requestId, true)); return Task.CompletedTask; }
        public void Report(int id, string? route, Pose pose) => PositionChanged?.Invoke(new(id, route, ++_seq, null, PositionSource.CellArrival, pose));
        public void Finish(int id, string route, int step) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Completed, step));
        public void LiftDone(int id, int lift) => LiftReleased?.Invoke(new(id, lift));
        public event Action<VehicleLiftReleased>? LiftReleased;
        public event Action<VehiclePositionEvent>? PositionChanged;
        public event Action<VehicleTaskProgress>? TaskProgress;
#pragma warning disable CS0067
        public event Action<VehicleOffline>? Offline;
        public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;
        public event Action<VehicleFaulted>? Faulted;
        public event Action<VehicleOnline>? Online;
        public event Action<VehicleTelemetry>? Telemetry;
#pragma warning restore CS0067
    }
}
