using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>任务现在不能执行的原因：Code + 参数，文字由前端按语言翻译（写进 rms_tasks.remark）。Cell = 要等的货位或站台（全局格号），Since = 从什么时候开始等（本地时间）</summary>
public sealed record TaskWait(string Code, int? Cell = null, string? Barcode = null, int? RmsId = null, DateTime? Since = null)
{
    public const string
        Inner = "lane.wait_inner",           // 等里侧货位先入库
        Hole = "lane.inner_empty",           // 里侧货位空着、没有入库任务
        Blocked = "lane.blocked",            // 路被货挡住：Cell = 从车能进来的那头数、最先挡住的货位
        Outbound = "lane.wait_outbound",     // 等货位先出库
        Inbound = "lane.wait_inbound",       // 起点的货还没入库
        NoGoods = "lane.no_goods",           // 起点货位没有货，也没有要放进来的单
        Duplicate = "start.duplicate",       // 同一起点（货位、站台）有 2 张以上还没取的单，分不清货是哪一单的；只提示，不报警
        Endpoint = "endpoint.occupied",      // 起点或终点停着别的车
        Vehicle = "vehicle.blocking",        // 故障、离线、手动的车挡住了任务，或者等的那单在它手上
        Traffic = "traffic.blocked",         // 路上被别的车挡住，等它让开；RmsId = 挡路的车
        TrafficQueue = "traffic.queued",     // 停着等路空出来（排队，或让完路等着回去），说不清是哪台车挡着
        Stalled = "traffic.stalled",         // 车有路可走却没往前走；只提示，不报警
        LiftLeaving = "lift.leaving",        // 要取消，但车还在层间线或轿厢里，等它开出来再取消
        NoRoute = "route.none",              // 地图上没有路到终点，等人改终点
        PickupNoGoods = "pickup.no_goods",   // 取完货、托板升着，车的有货开关报无货：原地等人处理，报有货了自动出发；只提示，不报警
        PortGoods = "port.goods",            // 出口有货，等人取走
        PortLogic = "port.logic",            // 出口没货，但还有逻辑有货
        PortEmpty = "port.empty",            // 入口还没有货
        PortBusy = "port.busy",              // 站台设备没准备好
        PortError = "port.error",            // 站台读不到
        PortCar = "port.car",                // 口里有别的车，或前面的车还没做完
        PortFull = "port.full";              // 去这个出口的车够多了

    /// <summary>等站台口：排队、等人取货都是正常的，不算异常</summary>
    public bool IsPort => Code.StartsWith("port.", StringComparison.Ordinal);
}

/// <summary>还没做完的货：入库 = 正要放到这一格，出库 = 正要从这一格取走</summary>
public sealed record PlannedCargo(string? Barcode);

/// <summary>
/// 同一通道（巷道）的出入库先后，适配任何深度：单通道（一头进）从最里侧放起、从最外侧取起；双通道（两头进）从中间放起，有一头通就能取放。
/// 判据是"挡不挡路"：载货车穿不过有货的格，所以从哪一头都到不了就不能执行；放下这托会把还空着的货位堵死，也不能放。
/// 谁先谁后只看通道方向和位置，不看下单时间：WMS 下单不一定按深度来（用户 2026-12-23 定，同老程序 CheckTwoTaskABBA）。
/// 纯函数，只看货位有没有货和还没做完的单，不看车。
/// </summary>
public sealed class LaneOrder
{
    private readonly SiteMap _map;
    private readonly IReadOnlySet<int> _notStorage;
    private readonly Dictionary<int, (IReadOnlyList<int> Cells, int Index, bool Low, bool High)> _at = new();

    /// <param name="notStorage">通道里不放货的格（自由避让点）</param>
    public LaneOrder(SiteMap map, IEnumerable<int>? notStorage = null)
    {
        _map = map;
        _notStorage = notStorage?.ToHashSet() ?? new HashSet<int>();
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>())
        {
            bool low = OpenEnd(lane.Cells[0], -1), high = OpenEnd(lane.Cells[^1], 1);
            for (int i = 0; i < lane.Cells.Count; i++) _at[lane.Cells[i]] = (lane.Cells, i, low, high);
        }
    }

    // 通道这一头外面是不是能横着走的主轨道（与 SiteMapBuilder 建巷道同一口径）
    private bool OpenEnd(int cell, int dir)
    {
        var c = _map.Cells[cell];
        int y = c.Y + dir;
        if (y < 0 || y >= _map.Height) return false;
        var m = _map.Cells[cell + dir * _map.Width];
        return m.Type == CellType.Road && (m.AllowedOut & EdgeMask.Horizontal) != 0;
    }

    /// <summary>别的车要让开哪些格才进得了 cell 这条通道：单通道是整条；双通道能从另一头出去，只要让开这一格和前后各一格。不在通道里返回空</summary>
    public IEnumerable<int> ToClear(int cell) => !_at.TryGetValue(cell, out var l) ? [] : l is { Low: true, High: true } ? l.Cells.Skip(Math.Max(0, l.Index - 1)).Take(l.Index == 0 ? 2 : 3) : l.Cells;

    /// <summary>走 way 要经过双通道的哪一头：那一头的格 → 整条通道。里面的车要从这一头出来，就是迎面开过来的</summary>
    public IReadOnlyList<(int Mouth, IReadOnlyList<int> Lane)> Mouths(IEnumerable<int> way) =>
        [.. way.Distinct().Where(c => _at.TryGetValue(c, out var l) && l is { Low: true, High: true } && (l.Index == 0 || l.Index == l.Cells.Count - 1)).Select(c => (c, _at[c].Cells))];

    /// <summary>送到 to 现在能不能放；null = 能放。to 不是通道里的货位（站台、主轨道）不管先后</summary>
    public TaskWait? Dropoff(int to, IReadOnlySet<int> goods, IReadOnlyDictionary<int, PlannedCargo> incoming, IReadOnlyDictionary<int, PlannedCargo> outgoing)
    {
        if (_map.Cells[to].Type != CellType.Cell || !_at.TryGetValue(to, out var l)) return null;
        if (goods.Contains(to)) return Obstacle(to, outgoing);
        if (Blocker(l, to, goods) is int b) return Obstacle(b, outgoing);

        // 放下这一托会把哪些格堵死，近的在前：里面有货要出库的先出来，有单要来的先放，空着又没有单的提示。
        // 别的要出库的货迟早会让开，不算挡路；但里面还有单要来时按现在能不能到算，里侧一定先放
        var now = l.Cells.Where(goods.Contains).ToHashSet();   // 只看这条通道
        var stay = now.Where(c => !outgoing.ContainsKey(c)).ToHashSet();
        bool Seals(int c, IReadOnlySet<int> blocks) => Blocker(l, c, blocks) is null && Blocker(l, c, blocks.Append(to).ToHashSet()) is not null;
        var inside = l.Cells.Where(c => c != to && _map.Cells[c].Type == CellType.Cell && !_notStorage.Contains(c)).OrderBy(c => Math.Abs(_at[c].Index - l.Index)).ToList();
        // 这一托放下后自己也要出库的，先进先出，不等里面的出库（见 Pickup）
        if (!outgoing.ContainsKey(to)) foreach (int c in inside)
            if (goods.Contains(c) && outgoing.TryGetValue(c, out var o) && Seals(c, stay)) return new TaskWait(TaskWait.Outbound, c, o.Barcode);
        foreach (int c in inside)
            if (!goods.Contains(c) && incoming.TryGetValue(c, out var i) && (Seals(c, now) || Seals(c, stay))) return new TaskWait(TaskWait.Inner, c, i.Barcode);
        foreach (int c in inside)
            if (!goods.Contains(c) && Seals(c, stay)) return new TaskWait(TaskWait.Hole, c);

        // 通道全空、两头都通：已有的单里最靠中间的先放
        if (l is { Low: true, High: true } && now.Count == 0)
        {
            int Depth(int c) => Math.Min(_at[c].Index, l.Cells.Count - 1 - _at[c].Index);
            var first = l.Cells.Where(c => c != to && incoming.ContainsKey(c) && Depth(c) > Depth(to)).OrderByDescending(Depth).Cast<int?>().FirstOrDefault();
            if (first is int f) return new TaskWait(TaskWait.Inner, f, incoming[f].Barcode);
        }
        return null;
    }

    /// <summary>从 from 取货现在能不能取出来；null = 能取</summary>
    public TaskWait? Pickup(int from, IReadOnlySet<int> goods, IReadOnlyDictionary<int, PlannedCargo> incoming, IReadOnlyDictionary<int, PlannedCargo> outgoing)
    {
        if (_map.Cells[from].Type != CellType.Cell || !_at.TryGetValue(from, out var l)) return null;
        if (!goods.Contains(from)) return incoming.TryGetValue(from, out var self) ? new TaskWait(TaskWait.Inbound, from, self.Barcode) : new TaskWait(TaskWait.NoGoods, from);
        if (Blocker(l, from, goods) is int b) return Obstacle(b, outgoing);
        // 有一托要放到外侧、之后也要出库，而且现在就能放：让它先进先出，不然这里取空了它就放不下去
        foreach (int c in l.Cells)
            if (c != from && incoming.TryGetValue(c, out var i) && outgoing.ContainsKey(c) && Blocker(l, from, l.Cells.Where(x => x == c || goods.Contains(x)).ToHashSet()) is not null
                && Dropoff(c, goods, incoming, outgoing) is null) return new TaskWait(TaskWait.Inbound, c, i.Barcode);
        return null;
    }

    /// <summary>通道里这些格不能过时，要去 cell 最先碰到哪一格；去得了为 null。不在通道里的格只看它自己</summary>
    public int? BlockedBy(int cell, IReadOnlySet<int> blocks) => blocks.Contains(cell) ? cell : _at.TryGetValue(cell, out var l) ? Blocker(l, cell, blocks) : null;

    private static TaskWait Obstacle(int cell, IReadOnlyDictionary<int, PlannedCargo> outgoing) =>
        outgoing.TryGetValue(cell, out var o) ? new TaskWait(TaskWait.Outbound, cell, o.Barcode) : new TaskWait(TaskWait.Blocked, cell);

    /// <summary>载货车从通道两头都到不了这一格时，返回从车能进来的那头数、最先挡住路的货位（两头都能进时取要移走的货少的一头）；到得了为 null</summary>
    private static int? Blocker((IReadOnlyList<int> Cells, int Index, bool Low, bool High) l, int cell, IReadOnlySet<int> goods)
    {
        int at = -1;
        for (int i = 0; i < l.Cells.Count; i++) if (l.Cells[i] == cell) { at = i; break; }
        int? first = null;
        int least = int.MaxValue;
        foreach (var (open, dir) in new[] { (l.Low, -1), (l.High, 1) })
        {
            if (!open) continue;
            int? outer = null;
            int count = 0;
            for (int i = at + dir; i >= 0 && i < l.Cells.Count; i += dir) if (goods.Contains(l.Cells[i])) { outer = l.Cells[i]; count++; }
            if (outer is null) return null;
            if (count < least) (least, first) = (count, outer);
        }
        return first;
    }
}
