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
        var t0 = new DateTime(2026, 12, 20);
        IReadOnlyDictionary<int, PlannedCargo> P(params int[] cells) => cells.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => new PlannedCargo("P" + x.c, t0.AddMinutes(x.i)));
        string In(int to, int[] goods, int[]? incoming = null, int[]? outgoing = null) => lane.Dropoff(to, t0.AddHours(1), goods.ToHashSet(), P([to, .. incoming ?? []]), P(outgoing ?? [])) is { } w ? $"{w.Code}@{w.Cell}" : "放";
        string Out(int from, int[] goods, int[]? incoming = null, int[]? outgoing = null) => lane.Pickup(from, t0.AddHours(1), goods.ToHashSet(), P(incoming ?? []), P([from, .. outgoing ?? []])) is { } w ? $"{w.Code}@{w.Cell}" : "取";

        check(In(One[4], []) == "放" && In(One[3], [One[4]]) == "放", "单通道：最里侧、或里侧都有货，直接放");
        check(In(One[3], [], [One[4]]) == $"lane.wait_inner@{One[4]}", "单通道：里侧有任务正在来，等里侧");
        check(In(One[3], []) == $"lane.inner_empty@{One[4]}", "单通道：里侧空着没有任务，不放");
        check(In(One[4], [One[3]]) == $"lane.blocked@{One[3]}" && In(One[4], [One[3]], null, [One[3]]) == $"lane.wait_outbound@{One[3]}", "单通道：被外侧的货挡住，有出库任务就等、没有就提示");
        check(In(One[3], [One[4]], null, [One[4]]) == $"lane.wait_outbound@{One[4]}", "单通道：里侧的货先下单要出库，等它出来再放");
        check(Out(One[4], [One[3], One[4]], null, [One[3]]) == $"lane.wait_outbound@{One[3]}" && Out(One[3], [One[3], One[4]]) == "取", "单通道出库：外侧先取，里侧等外侧");

        check(In(One[4], [One[1], One[3]]) == $"lane.blocked@{One[1]}", "单通道：挡路的有好几托，提示从口上数最先挡住的货位");

        var (a, b, c, d, e, f) = (Two[0], Two[1], Two[2], Two[3], Two[4], Two[5]);
        check(In(c, []) == "放" && In(d, []) == "放" && In(a, []) == "放", "双通道全空：单独一单都能放，另一头还通着");
        check(In(a, [], [c, b]) == $"lane.wait_inner@{c}" && In(c, [], [a, f]) == "放", "双通道全空：几单里最靠中间的先放");
        check(In(b, [c]) == "放" && In(e, [c, d]) == "放" && In(a, [b, c]) == "放", "双通道：从中间往两头放，两侧互不影响");
        check(In(a, [c], [b]) == $"lane.wait_inner@{b}" && In(a, [c]) == $"lane.inner_empty@{b}", "双通道：会把里侧空格两头堵死的不放");
        check(In(d, [c, e]) == $"lane.blocked@{c}" || In(d, [c, e]) == $"lane.blocked@{e}", "双通道：两头都被挡住，提示挡路的货位");
        check(Out(c, [a, c]) == "取" && Out(c, [b, c, d]) is var x && x.StartsWith("lane.blocked@"), "双通道出库：有一头通就能取，两头都挡着不能取");
        check(Out(c, [a, b, c, e]) == $"lane.blocked@{e}", "双通道：两头都挡着，提示要移走的货少的那一头");
        check(lane.Dropoff(At(0, 0), t0, new HashSet<int>(), P(), P()) is null, "终点是主轨道、站台：不管先后");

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
