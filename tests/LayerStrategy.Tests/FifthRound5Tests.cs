using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>第五轮第 5 轮：避让（R9-06、R9-07、R9-23、R9-25～R9-28）</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> Round5Cases(Action<bool, string> check) => [() => UnclearGoodsStaysAsync(check), () => HeldCarStepsAsideAsync(check), () => NextToPortAsync(check), () => AcrossTickAsync(check), () => StoppedHalfwayAsync(check), () => StillCarHintAsync(check), () => StalledCarHintAsync(check)];

    /// <summary>R9-06 停在轨道上挡路的空闲车：托板升着、没检测到货的不叫它让（当空车走会从有货的格下面过）；空车、明确驮着货的照常让</summary>
    private static async Task UnclearGoodsStaysAsync(Action<bool, string> check)
    {
        foreach (string how in new[] { "空车", "驮着货", "托板升着没检测到货" })
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(1, 4));
            await s.AddAsync(2, At(5, 4));
            var (_, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            if (how == "驮着货") await s.LoadAsync(2);
            if (how == "托板升着没检测到货") s.Unclear.Add(2);
            await s.RunAsync(() => false, 3);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(8, 4), requestId: "GO");
            bool passed = await s.RunAsync(() => s.Completed(1, "GO"), 40);
            check(passed == (how != "托板升着没检测到货") && (passed || s.Cell(2) == At(5, 4)), $"挡路的空闲车{how}：{(passed ? "叫它让开" : "不叫它动，等人核对")}（车2 在 {s.Cell(2)}）");
        }
    }

    /// <summary>R9-07 取了货在原地等的车，挡住别的车，只剩轨道可让：要走到选好的那一格；终点能放以后接着送</summary>
    private static async Task HeldCarStepsAsideAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync(Storage.Except(Down[0]));
        await s.AddAsync(1, At(4, 4));
        s.Stations = StationState.Ready;
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("MV", Down[1][0], Down[0][4]);
        await s.RunAsync(() => s.Cell(1) == Down[1][0] && s.Idle(1), 40);
        foreach (int c in Down[0]) await s.Runtime.SetGoodsStateAsync(c, true);   // 取货这会儿终点那边放满了
        await s.Runtime.SetGoodsStateAsync(Down[1][0], false);
        await s.PickedUpAsync(1, "MV");
        await s.RunAsync(() => co.IsHolding("MV"), 20);
        bool waiting = co.IsHolding("MV") && s.Cell(1) == Down[1][0] && s.Idle(1);
        await s.AddAsync(2, At(6, 4));
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Down[1][2], requestId: "GO");
        bool passed = await s.RunAsync(() => s.Completed(2, "GO") && s.Idle(1), 60);
        check(waiting && passed, $"驮着货等的车让到轨道上：走到位、停下来，别的车过得去（等着 {waiting}，车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
        foreach (int c in Down[0]) await s.Runtime.SetGoodsStateAsync(c, false);
        check(await s.RunAsync(() => s.Cell(1) == Down[0][4], 60), $"终点能放了：接着送过去（车1 在 {s.Cell(1)}，{store.Get("MV")!.Status}）");
    }

    /// <summary>R9-23 前一台正送往出口、还在路上：去同一出口的下一单照样派，两台先后进；前一台已经停在站台上的照旧等</summary>
    private static async Task NextToPortAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Up[0][0], Up[1][0], Up[2][0]]);
        await s.AddAsync(1, Up[0][1]);
        s.Stations = StationState.Ready;
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("OUT1", Up[0][0], Line[0]);
        await s.RunAsync(() => store.Get("OUT1")!.ClaimedBy == 1 && s.Cell(1) == Up[0][0] && s.Idle(1), 40);
        await s.PickedUpAsync(1, "OUT1");
        await s.RunAsync(() => Row(0, 4).Contains(s.Cell(1)), 40);
        s.Hold.Add(1);   // 停在半路上，看这时下一单派不派
        await s.AddAsync(2, Up[1][1]);
        await s.JobAsync("OUT2", Up[1][0], Line[0]);
        bool early = await s.RunAsync(() => store.Get("OUT2")!.ClaimedBy == 2, 15);
        check(early && !Line.Contains(s.Cell(1)), $"前一台还在去出口的路上：下一单照样派（{store.Get("OUT2")!.Status}，{Text(co.WaitsSnapshot().GetValueOrDefault("OUT2"))}，车1 在 {s.Cell(1)}）");
        s.Hold.Remove(1);
        bool together = false, taken = false;
        await s.RunAsync(() =>
        {
            together |= Line.Contains(s.Cell(1)) && Line.Contains(s.Cell(2));
            return s.Cell(1) == Line[0] && s.Idle(1);
        }, 60);
        await s.AddAsync(3, Up[2][1]);
        await s.JobAsync("OUT3", Up[2][0], Line[0]);
        await s.RunAsync(() => store.Get("OUT3")!.ClaimedBy is not null, 10);
        check(store.Get("OUT3")!.ClaimedBy is null, $"前一台已经停在站台上放货：再下的单照旧等（{store.Get("OUT3")!.Status}）");
        await s.DroppedAsync(1, "OUT1");
        await s.Runtime.SetGoodsStateAsync(Line[0], false);   // 站台上的货被接走了
        await s.RunAsync(() =>
        {
            together |= Line.Contains(s.Cell(1)) && Line.Contains(s.Cell(2));
            if (!taken && s.Cell(2) == Up[1][0] && s.Idle(2) && store.Get("OUT2")!.Segment == 1) { taken = true; s.PickedUpAsync(2, "OUT2").GetAwaiter().GetResult(); }
            return s.Cell(2) == Line[0] && s.Idle(2);
        }, 120);
        check(s.Cell(2) == Line[0] && !together, $"两台先后送到，没有同时在层间线里（车2 在 {s.Cell(2)}，车1 在 {s.Cell(1)}）");
    }

    /// <summary>R9-25 被坏车挡住、换路算到一半跨了一拍：下一拍接着试，不能当成没办法一直停着</summary>
    private static async Task AcrossTickAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([], through: true);
        await s.AddAsync(1, At(4, 4), "bad");   // 这个车型算路时能插一脚
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, Down[0][4], requestId: "GO");
        await s.UntilAsync(() => s.Cell(1) == At(3, 4), 20);
        await s.AddAsync(9, Down[0][1]);
        s.Break(9);
        int crossed = 0;
        s.Planning = () =>
        {
            if (crossed > 0 || !new System.Diagnostics.StackTrace().ToString().Contains("UnblockAsync")) return;
            crossed++;
            s.NextTick();
        };
        bool done = await s.UntilAsync(() => s.Completed(1, "GO"), 80);
        check(crossed == 1 && done, $"换路算到一半跨了一拍：下一拍接着换，绕到终点（跨了 {crossed} 次，车1 在 {s.Cell(1)}）");
    }

    /// <summary>R9-26 堵死过别的单的空闲车，让位走到一半停下、还挡着那条路：场上变了再叫它让</summary>
    private static async Task StoppedHalfwayAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[0][4]]);
        await s.AddAsync(1, At(7, 4));
        await s.AddAsync(2, Up[1][0]);
        s.Soc[2] = 25;   // 自己不接单
        IReadOnlyList<JamReport> jam = [];
        var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true), jams: () => { var x = jam; jam = []; return x; });
        s.Hold.Add(1);
        s.Hold.Add(2);
        await s.JobAsync("OUT", Down[0][4], Line[1]);
        await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched, 10);
        jam = [new JamReport([1], [2], Swap: false, new Dictionary<int, IReadOnlySet<int>> { [1] = new HashSet<int>() })];   // 车1 去取货的路被车2 堵死，放回
        s.Hold.Remove(1);
        IEnumerable<JobRecord> Asked() => store.All().Where(j => j.JobId.StartsWith("YLD-2-"));
        await s.RunAsync(() => Asked().Any(j => j.Status == JobStatus.Dispatched), 30);
        s.Hold.Remove(2);
        await s.RunAsync(() => s.Cell(2) == Up[1][1], 20);
        int stopped = s.Cell(2), before = Asked().Count();
        await s.RegisterAsync(2, stopped);   // 移动没了，停在通道里
        await s.RunAsync(() => false, 8);
        await s.Runtime.SetGoodsStateAsync(Up[2][0], true);   // 场上有变化
        bool left = await s.RunAsync(() => !Up[1].Contains(s.Cell(2)) && store.Get("OUT")!.ClaimedBy == 1, 60);
        check(stopped == Up[1][1] && before == 1 && left, $"让位走到一半停在 {stopped}、还挡着同一单：再叫它让，单派得出去（车2 在 {s.Cell(2)}，{store.Get("OUT")!.Status} 车{store.Get("OUT")!.ClaimedBy}，叫了 {Asked().Count()} 次）");
    }

    /// <summary>R9-27 路上被不会让的空闲车挡住：写明为什么，不写“等它让开”</summary>
    private static async Task StillCarHintAsync(Action<bool, string> check)
    {
        foreach (var (soc, unclear, code) in new[] { (3.0, false, TaskWait.LowPower), (80.0, true, TaskWait.CarManual), (80.0, false, "") })
        {
            await using var s = await Site.CreateAsync([Up[0][0]]);
            await s.AddAsync(1, Up[0][1]);
            var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true));
            s.ReportIdle = true;
            await s.JobAsync("OUT", Up[0][0], Line[1]);
            await s.RunAsync(() => store.Get("OUT")!.ClaimedBy == 1 && s.Cell(1) == Up[0][0] && s.Idle(1), 40);
            await s.PickedUpAsync(1, "OUT");
            s.Soc[2] = soc;
            if (unclear) s.Unclear.Add(2);
            await s.AddAsync(2, At(4, 4));
            var seen = new HashSet<string>();
            await s.RunAsync(() => { if (co.WaitsSnapshot().TryGetValue("OUT", out var w)) seen.Add($"{w.Code} 车{w.RmsId}"); return s.Cell(1) == Line[1]; }, 40);
            check(code == "" ? s.Cell(1) == Line[1] : seen.Contains($"{code} 车2") && !seen.Contains(TaskWait.Traffic + " 车2"), $"挡路的车{(code == "" ? "能让：让开，送到了" : unclear ? "说不清有没有货" : "电量太低")}：提示 {string.Join("、", seen)}（车2 在 {s.Cell(2)}）");
        }
    }

    /// <summary>R9-28 没有搬运单的车有路可走却不往前走：写在车上</summary>
    private static async Task StalledCarHintAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([]);
        await s.AddAsync(1, At(1, 4));
        var (_, co) = s.StartDispatch(null);
        co.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
        await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(8, 4), requestId: "GO");
        await s.RunAsync(() => s.Cell(1) == At(2, 4), 10);
        s.Hold.Add(1);
        await s.RunAsync(() => s.Car(1).Stalled, 200);
        await s.RunAsync(() => false, 2);
        var w = co.CarWaitsSnapshot().GetValueOrDefault(1);
        check(s.Car(1).Stalled && w is { Code: TaskWait.Stalled, RmsId: 1 }, $"有放行却停着不动：写在车上（{Text(w)}，停滞 {s.Car(1).Stalled}）");
        s.Hold.Remove(1);
        await s.RunAsync(() => s.Completed(1, "GO"), 40);
        check(!co.CarWaitsSnapshot().ContainsKey(1), "接着走以后：提示没了");
    }
}

/// <summary>第五轮第 5 轮：派车（R9-08、R9-09、R9-24）</summary>
static partial class KernelTests
{
    public static IEnumerable<Func<Task>> Round5Cases(Action<bool, string> check) => [() => RefusedOnceAsync(check), () => StoppedChargerAsync(check), () => ChargeThenRebalanceAsync(check)];

    /// <summary>R9-08 只有一台能派的车、一张单，写完库再提交时被内核拒绝：过一会儿要再派，不能一直等别的变化</summary>
    private static async Task RefusedOnceAsync(Action<bool, string> check)
    {
        int refused = 0;
        await using var s = await Rig.CreateAsync([], new ChargingConfig(Enabled: true), known: [1],
            refuse: r => r.JobId == "A" && refused < 1 ? new SubmitOutcome(SubmitStatus.Rejected, $"测试：依据过期 {++refused}") : null);
        s.Store.Slow = to => to == JobStatus.Claimed;   // 认领晚一点写成，写成后才提交
        await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60)), Dropoff = new PoseGoal(1, World.Cell(1, 80)), OrderTimeUtc = DateTime.UtcNow });
        string end = "";
        try { await s.RunAsync(() => { _ = s.Store.FinishAsync(true); return s.Store.Get("A")?.Status is JobStatus.Dispatched or JobStatus.Queued; }, 6000); } catch (InvalidOperationException ex) { end = ex.Message; }
        check(refused == 1 && end == "", $"唯一的车派出后被内核拒绝一次：自己再派，不用等别的变化（拒绝 {refused} 次，{s.Store.Get("A")?.Status}）");
    }

    /// <summary>R9-09 核实（不成立）：充电的车所在的桩停用了，电量够的照样派得出去</summary>
    private static async Task StoppedChargerAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 140))], Fast, known: [2]);
        await s.ChargingAsync(2, "C1");
        await s.StopChargerAsync(World.Cell(1, 140));
        await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60)), Dropoff = new PoseGoal(1, World.Cell(1, 80)), OrderTimeUtc = DateTime.UtcNow });
        await s.RunAsync(() => s.Store.Get("A") is { Status: JobStatus.Dispatched, ClaimedBy: 2 }, 10000);
        check(true, "停用的桩上还停着车：电量够的照样派单");
    }

    /// <summary>R9-24 同一拍先安排跨层充电、再调车：充电作业还没建好时不调，不超那一层的上限</summary>
    private static async Task ChargeThenRebalanceAsync(Action<bool, string> check)
    {
        // 第 2 层上限 1 台、缺车；1 号车低电量，桩在第 2 层；2 号车是能调去的
        await using var s = await Rig.CreateAsync([new("C1", 2, World.Cell(2, 60))], new ChargingConfig(Enabled: true), known: [1, 2], layer: new LayerConfig(AllowChangeLayer: true, MaxVehicles: new Dictionary<int, int> { [2] = 1 },
            LayerRebalanceEnabled: true, AllowChangeLayerSoc: 45, ReservedLayers: [2], EvalPeriodSeconds: 1, DebounceSeconds: 0, MinStaySeconds: 0, FreeParkingCells: new Dictionary<int, IReadOnlyList<int>> { [2] = [World.Cell(2, 45)] }));
        s.Telemetry.Report(1, 25, DateTime.UtcNow, 2);
        s.Store.DelayMs = 150;   // 建作业、认领都要一会儿才写成
        await s.RunAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Charging, ClaimedBy: 1 }));
        await s.RunAsync(null, 1500);
        var moves = s.Store.All().Where(j => j.JobId.StartsWith("LYR-")).Select(j => $"{j.JobId} {j.Status}").ToList();
        check(moves.Count == 0, $"1 号车正安排去第 2 层充电、名额只有 1 台：不再调别的车过去（{string.Join("、", moves)}）");
    }
}
