using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>通道先后判断（纯函数）和子通道里两台车不能挨着（真实内核）</summary>
static class LaneTests
{

    // 5 列：x=1 双通道深 6（两头通主轨道 y=0、y=7），x=3 单通道深 5（y=1 进、y=5 到底，y=6 是墙）
    private const int W = 5, H = 8;
    private static int At(int x, int y) => y * W + x;
    private static readonly int[] Two = [.. Enumerable.Range(1, 6).Select(y => At(1, y))];
    private static readonly int[] One = [.. Enumerable.Range(1, 5).Select(y => At(3, y))];
    private static SiteMap Map() => new(W, H, Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W,
            i / W is 0 or H - 1 ? CellType.Road : Two.Contains(i) || One.Contains(i) ? CellType.Cell : CellType.Wall,
            i / W is 0 or H - 1 ? EdgeMask.All : EdgeMask.Vertical)).ToArray(),
        Lanes: [new Lane(1, 0, Two, TravelAxis.Cross), new Lane(2, 0, One, TravelAxis.Cross, DeadEnd: true)]);

    public static async Task RunAsync(Action<bool, string> check)
    {
        var lane = new LaneOrder(Map());
        IReadOnlyDictionary<int, PlannedCargo> P(params int[] cells) => cells.ToDictionary(c => c, c => new PlannedCargo("P" + c));
        string In(int to, int[] goods, int[]? incoming = null, int[]? outgoing = null) => lane.Dropoff(to, goods.ToHashSet(), P([to, .. incoming ?? []]), P(outgoing ?? [])) is { } w ? $"{w.Code}@{w.Cell}" : "放";
        string Out(int from, int[] goods, int[]? incoming = null, int[]? outgoing = null) => lane.Pickup(from, goods.ToHashSet(), P(incoming ?? []), P([from, .. outgoing ?? []])) is { } w ? $"{w.Code}@{w.Cell}" : "取";

        check(In(One[4], []) == "放" && In(One[3], [One[4]]) == "放", "单通道：最里侧、或里侧都有货，直接放");
        check(In(One[3], [], [One[4]]) == $"lane.wait_inner@{One[4]}", "单通道：里侧有任务正在来，等里侧");
        check(In(One[3], []) == $"lane.inner_empty@{One[4]}", "单通道：里侧空着没有任务，不放");
        check(In(One[4], [One[3]]) == $"lane.blocked@{One[3]}" && In(One[4], [One[3]], null, [One[3]]) == $"lane.wait_outbound@{One[3]}", "单通道：被外侧的货挡住，有出库任务就等、没有就提示");
        check(In(One[3], [One[4]], null, [One[4]]) == $"lane.wait_outbound@{One[4]}", "单通道：里侧的货要出库，不管谁先下单，等它出来再放");
        check(Out(One[4], [One[4]], [One[3]]) == "取", "单通道：外侧有入库任务，里侧照样先出，不等它");
        check(In(One[3], [One[4]], null, [One[3], One[4]]) == "放" && Out(One[4], [One[4]], [One[3]], [One[3]]) == $"lane.wait_inbound@{One[3]}", "单通道：放到外侧的这一托接着也要出库，先进先出，里侧等它");
        check(Out(One[4], [One[4]], [One[2], One[3]], [One[2]]) == "取", "单通道：外侧那一托自己还放不了，里侧就先出，不会互相等");
        check(In(One[2], [One[3], One[4]], null, [One[3], One[4]]) == $"lane.wait_outbound@{One[3]}", "单通道：里侧有好几托要出库，先等最外面的那一托");
        check(lane.ToClear(One[2]).SequenceEqual(One) && lane.ToClear(Two[2]).SequenceEqual([Two[1], Two[2], Two[3]]) && lane.ToClear(Two[0]).SequenceEqual([Two[0], Two[1]]) && !lane.ToClear(At(0, 0)).Any(), "别的车要让开的格：单通道整条，双通道这一格和前后各一格，主轨道没有");
        check(Out(One[4], [One[3], One[4]], null, [One[3]]) == $"lane.wait_outbound@{One[3]}" && Out(One[3], [One[3], One[4]]) == "取", "单通道出库：外侧先取，里侧等外侧");

        check(In(One[4], [One[1], One[3]]) == $"lane.blocked@{One[1]}", "单通道：挡路的有好几托，提示从口上数最先挡住的货位");

        var (a, b, c, d, e, f) = (Two[0], Two[1], Two[2], Two[3], Two[4], Two[5]);
        check(In(c, []) == "放" && In(d, []) == "放" && In(a, []) == "放", "双通道全空：单独一单都能放，另一头还通着");
        check(In(a, [], [c, b]) == $"lane.wait_inner@{c}" && In(c, [], [a, f]) == "放", "双通道全空：几单里最靠中间的先放");
        check(In(b, [c]) == "放" && In(e, [c, d]) == "放" && In(a, [b, c]) == "放", "双通道：从中间往两头放，两侧互不影响");
        check(In(a, [c], [b]) == $"lane.wait_inner@{b}" && In(a, [c]) == $"lane.inner_empty@{b}", "双通道：会把里侧空格两头堵死的不放");
        check(In(b, [c, d, e], null, [c, d, e]) == "放" && In(b, [c, d, e], null, [c]) == $"lane.wait_outbound@{c}", "双通道：里侧要出库的货能从另一头走，另一头外面的也都要出库，就不用等；另一头出不去的才等");
        check(In(a, [d, e, f], [b], [d, e, f]) == $"lane.wait_inner@{b}" && In(a, [e, f], null, [e, f]) == "放", "双通道：里侧还有入库单时一律先放里侧；里侧空着没有单、另一头的货都要出库，就不用等");
        check(In(d, [c, e]) == $"lane.blocked@{c}" || In(d, [c, e]) == $"lane.blocked@{e}", "双通道：两头都被挡住，提示挡路的货位");
        check(Out(c, [a, c]) == "取" && Out(c, [b, c, d]) is var x && x.StartsWith("lane.blocked@"), "双通道出库：有一头通就能取，两头都挡着不能取");
        check(Out(c, [a, b, c, e]) == $"lane.blocked@{e}", "双通道：两头都挡着，提示要移走的货少的那一头");
        check(lane.Dropoff(At(0, 0), new HashSet<int>(), P(), P()) is null, "终点是主轨道、站台：不管先后");

        // ---------- 互相等成一圈 ----------
        // x=1 整条满 → 另一张图上整条空的，见 Pair；单子写成 起点→终点，通道里从 0 数
        var pairMap = new SiteMap(W, H, Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, i / W is 0 or H - 1 ? CellType.Road : i % W is 1 or 3 ? CellType.Cell : CellType.Wall, i / W is 0 or H - 1 ? EdgeMask.All : EdgeMask.Vertical)).ToArray(),
            Lanes: [new Lane(1, 0, Two, TravelAxis.Cross), new Lane(2, 0, [.. Enumerable.Range(1, 6).Select(y => At(3, y))], TravelAxis.Cross)]);
        var pairs = new LaneOrder(pairMap);
        int L(int i) => At(1, i + 1);
        int R(int i) => At(3, i + 1);
        string Loop(int[] goods, params (int From, int To)[] list)
        {
            var jobs = list.Select(x => new LaneJob($"{(x.From % W == 1 ? "L" : "R")}{x.From / W - 1}", x.From, x.To)).ToList();
            return string.Join(" ", pairs.Loops(jobs, goods.ToHashSet(), P([.. list.Select(x => x.To)]), P([.. list.Select(x => x.From)])).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => string.Join(">", x.Value.Select(j => j.Id))));
        }
        int[] full = [.. Enumerable.Range(0, 6).Select(L)];
        check(Loop(full, (L(0), R(0)), (L(1), R(1)), (L(3), R(2)), (L(4), R(3)), (L(5), R(4))) == "L3>L5 L5>L3", $"整条满的搬到整条空的、起终点配反：成圈的两张互相写着（{Loop(full, (L(0), R(0)), (L(1), R(1)), (L(3), R(2)), (L(4), R(3)), (L(5), R(4)))}）");
        check(Loop(full, (L(5), R(2)), (L(0), R(3)), (L(4), R(1)), (L(1), R(4)), (L(3), R(0))) == "", "同样 5 托，按先外后里配先里后外：没有圈");
        check(Loop([L(0), R(0)], (L(0), R(0)), (R(0), L(0))) == "L0>R0 R0>L0", "两托对调：成圈");
        check(Loop([L(0), R(0)], (L(0), R(0)), (R(0), L(5))) == "", "终点上的货会先移走：不算圈");
        check(Loop([L(0), L(1), L(2), R(2)], (L(1), R(1)), (R(2), L(1))) == "", "起点被没单的货挡死：不是互相等，照旧提示挡在哪");

        // ---------- 两台车不能挨着 ----------
        async Task<MoveResult> TryAsync(int parked, int goal)
        {
            var io = new FakeVehicles();
            await using var rt = new SiteRuntime(Map(), [new FourWayModelAdapter("m")], io, io, new SystemClock());
            foreach (var (id, cell) in new[] { (1, parked), (2, At(2, 0)) }) { await rt.RegisterVehicleAsync(id, "m", new Pose(0, cell, TravelAxis.Main)); io.Report(id, cell); }
            return await rt.SubmitMoveAsync(MoveAdmission.Manual, 2, goal);
        }
        check(!(await TryAsync(c, b)).Accepted, "子通道：不能停到别的车旁边");
        check((await TryAsync(c, a)).Accepted, "子通道：中间隔一格可以");
        check((await TryAsync(At(0, 0), At(1, 0))).Accepted, "主轨道：不加保护格");
    }
}
