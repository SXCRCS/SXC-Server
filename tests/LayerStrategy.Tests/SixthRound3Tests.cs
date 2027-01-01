using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;

/// <summary>第六轮第 3 轮（送货）的用例，已并进全套；参数 round6-3 单独跑；下发、取放货的在 ManualCommand.Tests 里</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> Round63Cases(Action<bool, string> check) => [() => BothHoldAsync(check, false), () => BothHoldAsync(check, true)];

    /// <summary>一层最多 2 台车，要留一台干活：车 1 送货途中终点被货占了、改去空货位等，车 2 又正要去取一张也放不了的货。两台都驮着货的话，没有车干活，别的车也进不来，整层停死</summary>
    private static async Task BothHoldAsync(Action<bool, string> check, bool sameTick)
    {
        await using var s = await Site.CreateAsync([Down[0][4]]);
        await s.AddAsync(1, Line[1]);
        await s.AddAsync(2, At(0, 4));
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("A", Line[1], Down[0][3]);
        await s.RunAsync(() => store.Get("A")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
        await s.PickedUpAsync(1, "A");
        await s.RunAsync(() => s.Cell(1) == At(6, 4), 40);
        if (sameTick) await s.Runtime.SetGoodsStateAsync(Down[0][3], true);   // 同一拍里：新单来了，在途那台的终点也被占了
        await s.JobAsync("B", Line2[1], Down[1][3]);   // 里侧 Down[1][4] 空着：取了也要等；起点是入口，照常派去取
        if (!sameTick)
        {
            await s.RunAsync(() => store.Get("B")!.ClaimedBy == 2, 10);
            await s.Runtime.SetGoodsStateAsync(Down[0][3], true);
        }
        await s.RunAsync(() => store.Get("B")!.ClaimedBy == 2 && s.Cell(2) == Line2[1] && s.Idle(2), 40);
        if (store.Get("B") is { ClaimedBy: 2, Status: JobStatus.Dispatched }) await s.PickedUpAsync(2, "B");
        await s.RunAsync(() => false, 20);
        check(new[] { "A", "B" }.Count(co.IsHolding) == 1, $"在途的车终点被占、改去等（{(sameTick ? "和新单同一拍" : "新单已经派了车、还没取货")}）：同层只有一台驮着货等，另一台留着干活（在等的 {string.Join("、", new[] { "A", "B" }.Where(co.IsHolding))}；B {store.Get("B")!.Status}）");
    }
}
