// dotnet run --project tests/WmsSimulation.Tests
// 验证模拟出入库快照归一化（低端/高端单端巷道、双端巷道、非货位格）、选位器策略与目标内核 LaneOrder 一致性。
using Kean.Application.Query.Implements;
using Kean.Application.Query.ViewModels;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Simulation;
using Kean.Domain.Kernel.Strategies.Rules;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过：" + what);
    Console.WriteLine("通过：" + what);
}

// 地图布局：W = 10, H = 9（y = 0 和 y = 8 为横主轨）
// x = 1：低端开口单端巷道 y = 1..4（死头 y = 4）
// x = 3：高端开口单端巷道 y = 4..7（死头 y = 4，开口 y = 7 接横主轨 y = 8）
// x = 5：双端巷道 y = 1..7（两头通 y = 0 和 y = 8）
// x = 7：高端开口单端巷道 y = 4..7，其中 y = 5 为充电位（Charger），y = 6 为纵向子轨（Road），仅 y = 4、y = 7 为货位
// x = 9：低端开口单端巷道 y = 1..4，其中 y = 4 为自由避让点（FreeParkingCells），y = 3 为 LoadedNoEntry，y = 2 被隔离
const int W = 10, H = 9;
static int At(int x, int y) => y * W + x;
static string Code(int x, int y) => $"01-{x + 1:D2}-{y + 1:D2}";

static (SiteMap Map, CellCodeIndex Codes, HashSet<int> FreeParking, HashSet<int> Quarantined) BuildTestSite()
{
    var lowOpen = Enumerable.Range(1, 4).Select(y => At(1, y)).ToArray();
    var highOpen = Enumerable.Range(4, 4).Select(y => At(3, y)).ToArray();
    var dual = Enumerable.Range(1, 7).Select(y => At(5, y)).ToArray();
    var mixed = Enumerable.Range(4, 4).Select(y => At(7, y)).ToArray();
    var restricted = Enumerable.Range(1, 4).Select(y => At(9, y)).ToArray();

    int charger = At(7, 5);
    int subTrack = At(7, 6);
    int freePark = At(9, 4);
    int loadedNoEntry = At(9, 3);
    int quarantined = At(9, 2);

    var cells = new CellMeta[W * H];
    var codePairs = new List<(string Code, int Cell)>();
    for (int y = 0; y < H; y++)
    {
        for (int x = 0; x < W; x++)
        {
            int id = At(x, y);
            bool isMainRoad = y == 0 || y == H - 1;
            bool isSubTrack = id == subTrack;
            bool isCharger = id == charger;
            bool isStorage = !isMainRoad && !isSubTrack && !isCharger
                && (lowOpen.Contains(id) || highOpen.Contains(id) || dual.Contains(id) || mixed.Contains(id) || restricted.Contains(id));

            CellType type = isMainRoad || isSubTrack ? CellType.Road
                : isCharger ? CellType.Charger
                : isStorage ? CellType.Cell
                : CellType.Wall;
            EdgeMask edges = isMainRoad ? EdgeMask.All
                : isSubTrack || isCharger || isStorage ? EdgeMask.Vertical
                : EdgeMask.None;

            cells[id] = new CellMeta(id, x, y, type, edges, LoadedNoEntry: id == loadedNoEntry);
            if (isStorage || isCharger) codePairs.Add((Code(x, y), id));
        }
    }

    var lanes = new Lane[]
    {
        new(1, 1, lowOpen, TravelAxis.Cross, DeadEnd: true),
        new(2, 1, highOpen, TravelAxis.Cross, DeadEnd: true),
        new(3, 1, dual, TravelAxis.Cross, DeadEnd: false),
        new(4, 1, mixed, TravelAxis.Cross, DeadEnd: true),
        new(5, 1, restricted, TravelAxis.Cross, DeadEnd: true),
    };
    var map = new SiteMap(W, H, cells, Lanes: lanes, Layer: 1, Layers: [1]);
    return (map, new CellCodeIndex(codePairs), [freePark], [quarantined]);
}

var (map, codes, freeParking, quarantined) = BuildTestSite();

// 1. 快照开口方向归一化
{
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int>(), quarantined, freeParking);
    Check(snap.Lanes.Count == 5, "快照包含全部 5 条有效巷道");

    var lowLane = snap.Lanes[0];
    Check(!lowLane.Through && lowLane.Cells[0] == At(1, 1) && lowLane.Cells[^1] == At(1, 4),
        "低端开口单端巷道保持 Cells[0]=开口(y=1), Cells[^1]=死头(y=4)");

    var highLane = snap.Lanes[1];
    Check(!highLane.Through && highLane.Cells[0] == At(3, 7) && highLane.Cells[^1] == At(3, 4),
        "高端开口单端巷道已翻转为 Cells[0]=开口(y=7), Cells[^1]=死头(y=4)");

    var dualLane = snap.Lanes[2];
    Check(dualLane.Through && dualLane.Cells[0] == At(5, 1) && dualLane.Cells[^1] == At(5, 7),
        "双端巷道 Through=true");

    Check(snap.Cells[At(9, 4)].IsStorage && !snap.Cells[At(9, 4)].IsSlot, "自由避让点 IsStorage=true 但 IsSlot=false");
    Check(!snap.Cells[At(9, 3)].IsSlot && snap.Cells[At(9, 3)].LoadedNoEntry, "LoadedNoEntry 格 IsSlot=false");
    Check(snap.Cells[At(9, 2)].Blocked, "隔离格 Blocked=true");
    Check(!snap.Cells[At(7, 5)].IsSlot && !snap.Cells[At(7, 5)].Blocked && !snap.Cells[At(7, 5)].LoadedNoEntry,
        "充电位 IsSlot=false 且不阻挡载货通行");
    Check(snap.Cells.TryGetValue(At(7, 6), out var st) && !st.IsSlot && !st.Blocked && !st.LoadedNoEntry && st.Code == "",
        "无格码的纵向子轨保留在 Cells 中，IsSlot=false 且不阻挡载货通行");
}

// 2. 高端开口单端巷道：入库从死头(y=4)往开口(y=7)放，出库从开口(y=7)往死头(y=4)取
{
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int>(), quarantined, freeParking);
    var picker = new WmsSlotPicker(snap, 1, []);
    var inOrder = new List<int>();
    while (picker.Take(WmsLaneWork.In, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 4) is int cell)
        inOrder.Add(cell);
    Check(inOrder.SequenceEqual([At(3, 4), At(3, 5), At(3, 6), At(3, 7)]),
        $"高端开口单端巷道入库从死头放起，实际：{string.Join(",", inOrder.Select(c => codes.CodeOf(c)))}");

    var fullSnap = WmsSimulationSnapshot.BuildFrom(map, codes, inOrder.ToHashSet(), quarantined, freeParking);
    var outPicker = new WmsSlotPicker(fullSnap, 1, []);
    var outOrder = new List<int>();
    while (outPicker.Take(WmsLaneWork.Out, WmsPickStrategy.Lane, c => fullSnap.Cells[c].Bay == 4) is int cell)
        outOrder.Add(cell);
    Check(outOrder.SequenceEqual([At(3, 7), At(3, 6), At(3, 5), At(3, 4)]),
        $"高端开口单端巷道出库从开口取起，实际：{string.Join(",", outOrder.Select(c => codes.CodeOf(c)))}");
}

// 3. 低端开口单端巷道：入库从死头(y=4)往开口(y=1)放，出库从开口(y=1)往死头(y=4)取
{
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int>(), quarantined, freeParking);
    var picker = new WmsSlotPicker(snap, 1, []);
    var inOrder = new List<int>();
    while (picker.Take(WmsLaneWork.In, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 2) is int cell)
        inOrder.Add(cell);
    Check(inOrder.SequenceEqual([At(1, 4), At(1, 3), At(1, 2), At(1, 1)]),
        $"低端开口单端巷道入库从死头放起，实际：{string.Join(",", inOrder.Select(c => codes.CodeOf(c)))}");

    var fullSnap = WmsSimulationSnapshot.BuildFrom(map, codes, inOrder.ToHashSet(), quarantined, freeParking);
    var outPicker = new WmsSlotPicker(fullSnap, 1, []);
    var outOrder = new List<int>();
    while (outPicker.Take(WmsLaneWork.Out, WmsPickStrategy.Lane, c => fullSnap.Cells[c].Bay == 2) is int cell)
        outOrder.Add(cell);
    Check(outOrder.SequenceEqual([At(1, 1), At(1, 2), At(1, 3), At(1, 4)]),
        $"低端开口单端巷道出库从开口取起，实际：{string.Join(",", outOrder.Select(c => codes.CodeOf(c)))}");
}

// 4. 双端巷道：从中间(y=4)往两头放，有待出库单时禁止再入库
{
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int>(), quarantined, freeParking);
    var picker = new WmsSlotPicker(snap, 1, []);
    var first = picker.Take(WmsLaneWork.In, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 6);
    Check(first == At(5, 4), $"双端巷道全空时先放正中 y=4，实际：{first}");

    var leavingPicker = new WmsSlotPicker(
        WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int> { At(5, 4) }, quarantined, freeParking),
        1,
        [new WmsOpenOrder(At(5, 4), null, false)]);
    Check(leavingPicker.Take(WmsLaneWork.In, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 6) is null,
        "双端巷道存在未完成出库任务时禁止入库");
}

// 5. 混合巷道（含充电位、纵向子轨）与限制巷道（自由避让点、LoadedNoEntry、隔离格）
{
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int>(), quarantined, freeParking);
    var mixedPicker = new WmsSlotPicker(snap, 1, []);
    var mixedIn = new List<int>();
    while (mixedPicker.Take(WmsLaneWork.In, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 8) is int cell)
        mixedIn.Add(cell);
    Check(mixedIn.SequenceEqual([At(7, 4), At(7, 7)]),
        $"混合巷道穿过充电位和纵向子轨，先放死头 y=4 再放 y=7，不选非货位格，实际：{string.Join(",", mixedIn.Select(c => codes.CodeOf(c)))}");

    var restrictedPicker = new WmsSlotPicker(snap, 1, []);
    var restrictedIn = new List<int>();
    while (restrictedPicker.Take(WmsLaneWork.In, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 10) is int cell)
        restrictedIn.Add(cell);
    Check(restrictedIn.SequenceEqual([At(9, 1)]),
        $"限制巷道仅选开口端 y=1，跳过隔离格、LoadedNoEntry 与自由避让点，实际：{string.Join(",", restrictedIn.Select(c => codes.CodeOf(c)))}");
}

// 6. Spread 策略分散多巷道
{
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int>(), quarantined, freeParking);
    var picker = new WmsSlotPicker(snap, 1, []);
    var bays = new List<int>();
    for (int i = 0; i < 3; i++)
        if (picker.Take(WmsLaneWork.In, WmsPickStrategy.Spread, c => snap.Cells[c].Bay is 2 or 4 or 6) is int cell)
            bays.Add(snap.Cells[cell].Bay);
    Check(bays.Distinct().Count() == 3, $"Spread 策略前 3 单分散到 3 条不同巷道，实际：{string.Join(",", bays)}");
}

// 7. 与目标内核 LaneOrder 随机对拍（350 组，涵盖低端开口单巷道、高端开口单巷道、双端巷道）
{
    var laneOrder = new LaneOrder(map, freeParking);
    var rng = new Random(20261224);
    var cleanLanes = new[] { 1, 2, 3 }; // 低端开口、高端开口、双端（不含隔离/LoadedNoEntry）
    var candidateCells = map.Lanes!
        .Where(l => cleanLanes.Contains(l.LaneId))
        .SelectMany(l => l.Cells)
        .Where(c => map.Cells[c].Type == CellType.Cell)
        .ToArray();

    int checkedIn = 0, checkedOut = 0;
    for (int trial = 0; trial < 350; trial++)
    {
        var goods = new HashSet<int>();
        foreach (var c in candidateCells)
            if (rng.NextDouble() < 0.35) goods.Add(c);

        var snap = WmsSimulationSnapshot.BuildFrom(map, codes, goods, new HashSet<int>(), freeParking);
        var picker = new WmsSlotPicker(snap, 1, []);

        // 连选最多 6 单入库，每单用 LaneOrder.Dropoff 校验
        var inPicked = new List<int>();
        for (int k = 0; k < 6; k++)
        {
            var strat = (WmsPickStrategy)(k % 3);
            if (picker.Take(WmsLaneWork.In, strat, c => snap.Cells[c].Bay is 2 or 4 or 6) is not int cell) break;
            inPicked.Add(cell);
        }
        var inPlan = new Dictionary<int, PlannedCargo>();
        var outPlan = new Dictionary<int, PlannedCargo>();
        var simGoods = goods.ToHashSet();
        foreach (var c in inPicked) inPlan[c] = new PlannedCargo("IN-" + c);
        foreach (var c in inPicked)
        {
            var wait = laneOrder.Dropoff(c, simGoods, inPlan, outPlan);
            if (wait is not null)
                throw new InvalidOperationException($"对拍失败（第 {trial} 组入库 {codes.CodeOf(c)}）：LaneOrder 返回 {wait.Code}@{codes.CodeOf(wait.Cell ?? -1)}");
            inPlan.Remove(c);
            simGoods.Add(c);
            checkedIn++;
        }

        // 连选最多 6 单出库，每单用 LaneOrder.Pickup 校验
        var outPicker = new WmsSlotPicker(snap, 1, []);
        var outPicked = new List<int>();
        for (int k = 0; k < 6; k++)
        {
            var strat = (WmsPickStrategy)((trial + k) % 3);
            if (outPicker.Take(WmsLaneWork.Out, strat, c => snap.Cells[c].Bay is 2 or 4 or 6) is not int cell) break;
            outPicked.Add(cell);
        }
        inPlan.Clear();
        outPlan.Clear();
        simGoods = goods.ToHashSet();
        foreach (var c in outPicked) outPlan[c] = new PlannedCargo("OUT-" + c);
        foreach (var c in outPicked)
        {
            var wait = laneOrder.Pickup(c, simGoods, inPlan, outPlan);
            if (wait is not null)
                throw new InvalidOperationException($"对拍失败（第 {trial} 组出库 {codes.CodeOf(c)}）：LaneOrder 返回 {wait.Code}@{codes.CodeOf(wait.Cell ?? -1)}");
            outPlan.Remove(c);
            simGoods.Remove(c);
            checkedOut++;
        }
    }
    Check(checkedIn > 500 && checkedOut > 500, $"LaneOrder 随机对拍 350 组全部一致（入库 {checkedIn} 次，出库 {checkedOut} 次）");
}

// 8. 同一条巷道里哪些单能同时有（双端巷道 y = 1..7，货在 3、4、5）
{
    const WmsLaneWork In = WmsLaneWork.In, Out = WmsLaneWork.Out, MoveIn = WmsLaneWork.MoveIn, MoveOut = WmsLaneWork.MoveOut;
    var snap = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int> { At(5, 3), At(5, 4), At(5, 5) }, quarantined, freeParking);
    int far = At(1, 4);   // 移库的另一头，在别的巷道
    WmsOpenOrder Open(WmsLaneWork kind, bool taken = false) => kind switch
    {
        In => new(null, At(5, 6), taken),
        MoveIn => new(far, At(5, 6), taken),
        Out => new(At(5, 5), null, taken),
        _ => new(At(5, 5), far, taken)
    };
    (int? Cell, bool Conflict) Pick(WmsLaneWork kind, params WmsOpenOrder[] orders)
    {
        var picker = new WmsSlotPicker(snap, 1, orders);
        return (picker.Take(kind, WmsPickStrategy.Lane, c => snap.Cells[c].Bay == 6), picker.Conflict);
    }

    var rules = new Dictionary<WmsLaneWork, WmsLaneWork[]>
    {
        [Out] = [Out, MoveOut],
        [In] = [In, MoveIn],
        [MoveIn] = [MoveIn, MoveOut, In],
        [MoveOut] = [MoveOut, MoveIn, Out]
    };
    foreach (var (has, may) in rules)
        foreach (var next in new[] { In, Out, MoveIn, MoveOut })
        {
            bool ok = may.Contains(next);
            var (cell, conflict) = Pick(next, Open(has));
            Check(cell is not null == ok && conflict == !ok, $"巷道里有 {has} 没做完时{(ok ? "可以" : "不能")}再选 {next}");
        }
    Check(Pick(MoveOut, Open(In), Open(MoveIn) with { To = At(5, 7) }) is (null, true), "入库和移进都在时不能再选移出");
    Check(Pick(In, Open(MoveIn), Open(MoveOut) with { From = At(5, 3) }) is (null, true), "移进和移出都在时不能再选入库");
    Check(Pick(MoveIn, Open(Out), Open(MoveOut) with { From = At(5, 3) }) is (null, true), "出库和移出都在时不能再选移进");
    Check(Pick(Out, Open(MoveOut), Open(MoveIn)) is (null, true), "移出和移进都在时不能再选出库");
    Check(Pick(In, Open(Out, taken: true)) is (null, true), "出库的货已取走、整单没做完，仍不能选入库");
    Check(Pick(In, new WmsOpenOrder(At(1, 1), null, false)) is (not null, false), "别的巷道有出库不影响这条巷道");

    var batch = new WmsSlotPicker(snap, 1, []);
    bool Here(int c) => snap.Cells[c].Bay == 6;
    Check(batch.Take(Out, WmsPickStrategy.Lane, Here) is not null && batch.Take(In, WmsPickStrategy.Lane, Here) is null, "同一批刚选过出库的巷道不再选入库");
    batch = new WmsSlotPicker(snap, 1, []);
    Check(batch.Take(MoveOut, WmsPickStrategy.Lane, Here) is not null && batch.Take(MoveIn, WmsPickStrategy.Lane, Here) is null, "同一批移库的起点巷道不当终点");

    var hole = WmsSimulationSnapshot.BuildFrom(map, codes, new HashSet<int> { At(1, 4), At(1, 3) }, quarantined, freeParking);
    Check(new WmsSlotPicker(hole, 1, [new WmsOpenOrder(At(1, 3), At(5, 4), false)]).Take(MoveIn, WmsPickStrategy.Lane, c => hole.Cells[c].Bay == 2) == At(1, 3),
        "有移出时，移进先补最里面空出来的那一格");
    var full = WmsSimulationSnapshot.BuildFrom(map, codes, Enumerable.Range(1, 7).Select(y => At(5, y)).ToHashSet(), quarantined, freeParking);
    var none = new WmsSlotPicker(full, 1, []);
    Check(none.Take(In, WmsPickStrategy.Lane, Here) is null && !none.Conflict, "只是没有空位时，不提示有别的任务");
}

// 9. 随机混下四种单，再按 LaneOrder 一单一单做完：不能有做不了、互相等死的
{
    var laneOrder = new LaneOrder(map, freeParking);
    var rng = new Random(20261224);
    var cells = map.Lanes!.Where(l => l.LaneId <= 3).SelectMany(l => l.Cells).ToArray();
    int mixed = 0, total = 0;
    for (int trial = 0; trial < 3000; trial++)
    {
        var goods = cells.Where(_ => rng.NextDouble() < 0.4).ToHashSet();
        var snap = WmsSimulationSnapshot.BuildFrom(map, codes, goods, new HashSet<int>(), freeParking);
        var orders = new List<WmsOpenOrder>();
        bool Allowed(int c) => snap.Cells[c].Bay is 2 or 4 or 6;
        for (int batch = 0; batch < 6; batch++)
        {
            var picker = new WmsSlotPicker(snap, 1, orders);
            var strategy = (WmsPickStrategy)rng.Next(3);
            int type = rng.Next(4), count = rng.Next(1, 4);
            List<int> Take(WmsLaneWork kind, int n)
            {
                var list = new List<int>();
                while (list.Count < n && picker.Take(kind, strategy, Allowed) is int c) list.Add(c);
                return list;
            }
            if (type == 0) orders.AddRange(Take(WmsLaneWork.In, count).Select(c => new WmsOpenOrder(null, c, false)));
            else if (type == 1) orders.AddRange(Take(WmsLaneWork.Out, count).Select(c => new WmsOpenOrder(c, null, false)));
            else
            {
                var starts = Take(WmsLaneWork.MoveOut, count);
                orders.AddRange(starts.Zip(Take(WmsLaneWork.MoveIn, starts.Count), (s, e) => new WmsOpenOrder(s, e, false)));
            }
        }
        foreach (var lane in map.Lanes!)
            if (orders.Any(o => o.From is int f && o.To is not null && lane.Cells.Contains(f)) && orders.Any(o => o.From is not null && o.To is int t && lane.Cells.Contains(t))) mixed++;

        var left = orders.ToList();
        var now = goods.ToHashSet();
        while (left.Count > 0)
        {
            var incoming = left.Where(o => o.To is not null).ToDictionary(o => o.To!.Value, _ => new PlannedCargo("货"));
            var outgoing = left.Where(o => o.From is not null).ToDictionary(o => o.From!.Value, _ => new PlannedCargo("货"));
            var ready = left.Where(o => (o.From is not int f || laneOrder.Pickup(f, now, incoming, outgoing) is null) && (o.To is not int t || laneOrder.Dropoff(t, now, incoming, outgoing) is null)).ToList();
            if (ready.Count == 0)
                throw new InvalidOperationException($"第 {trial} 组剩 {left.Count} 单互相等：货 {string.Join(",", now.Order().Select(c => codes.CodeOf(c)))}；单 {string.Join("，", left.Select(o => $"{(o.From is int a ? codes.CodeOf(a) : "站台")}→{(o.To is int b ? codes.CodeOf(b) : "站台")}"))}");
            var next = ready[rng.Next(ready.Count)];
            left.Remove(next);
            if (next.From is int from) now.Remove(from);
            if (next.To is int to) now.Add(to);
            total++;
        }
    }
    Check(mixed > 100, $"随机混下 3000 组、{total} 单全部能做完（其中 {mixed} 条巷道同时有移进和移出）");
}

Console.WriteLine("模拟出入库选位与对齐测试全部通过。");
