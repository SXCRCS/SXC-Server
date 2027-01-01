using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>任务现在不能执行的原因：Code + 参数，文字由前端按语言翻译（写进 rms_tasks.remark）。Cell = 要等的货位或站台（全局格号），Since = 从什么时候开始等（本地时间），Lift = 提升机设备号，Fault = 它报的故障码</summary>
public sealed record TaskWait(string Code, int? Cell = null, string? Barcode = null, int? RmsId = null, DateTime? Since = null, string? Lift = null, int? Fault = null)
{
    public const string
        Inner = "lane.wait_inner",           // 等里侧货位先入库
        Hole = "lane.inner_empty",           // 里侧货位空着、没有入库任务
        Blocked = "lane.blocked",            // 路被货挡住：Cell = 从车能进来的那头数、最先挡住的货位
        Outbound = "lane.wait_outbound",     // 等货位先出库
        Inbound = "lane.wait_inbound",       // 起点的货还没入库
        Loop = "lane.wait_loop",             // 几张单互相等成一圈，谁都做不了：Barcode = 圈里别的单；只提示，不报警
        NoGoods = "lane.no_goods",           // 起点货位没有货，也没有要放进来的单
        Duplicate = "start.duplicate",       // 同一起点（货位、站台）有 2 张以上还没取的单，分不清货是哪一单的；只提示，不报警
        Endpoint = "endpoint.occupied",      // 起点或终点停着别的车
        NoSpot = "endpoint.no_spot",         // 空闲车挡着起点或终点、想让但让不开：没有能停的地方
        NoPath = "endpoint.no_path",         //   … 有地方停，但开不过去
        LowPower = "endpoint.low_power",     //   … 电量太低，开不动
        Vehicle = "vehicle.blocking",        // 自己走不了的车挡住了任务，或者等的那单在它手上；给人看时换成下面四种，写明为什么走不了。离线、停用也用来写做这一单的车自己
        CarFault = "vehicle.fault",          //   故障
        CarOffline = "vehicle.offline",      //   离线
        CarMaintenance = "vehicle.maintenance", // 停用（维护）
        CarManual = "vehicle.manual",        //   手上的单或车上的货在等人处理
        NotReady = "vehicle.not_ready",      // 做这一单的车 RmsId 报着故障或在手动，指令先不发，好了自动接着做；只提示，不另外报警
        Unbound = "vehicle.unbound",         // 刚和车 RmsId 人工解绑，本层还有别的车，等它忙完来做；只提示，不报警
        NoCar = "vehicle.no_free",           // 在排队，等有空的车（别的层的车先不调过来也算）；派出去才没，不随车忙、车闲来回变；只提示，不报警
        LayerFull = "vehicle.layer_full",    //   … 本层的车都没空，车数又到了上限，别的层的车进不来
        NoPower = "vehicle.no_power",        //   … 本层的车都因为电量做不了（在充电、电量低、读不到电量）
        Traffic = "traffic.blocked",         // 路上被别的车挡住，等它让开；RmsId = 挡路的车
        TrafficQueue = "traffic.queued",     // 停着等路空出来（排队，或让完路等着回去），说不清是哪台车挡着
        NoWay = "traffic.no_way",            // 没有车挡着，就是没有路：格被隔离、有货挡着，或提升机、充电位停用；只提示，不报警
        Stalled = "traffic.stalled",         // 车有路可走却没往前走；只提示，不报警
        Saving = "vehicle.saving",           // 车 RmsId 的数据一直没写进库（数据库慢或被锁住），写成前不给它放行；只提示
        Overlap = "vehicle.overlap",         // 做这一单的车和车 RmsId 占了同一格 Cell，两台都先停住，分开后自动接着做；没有任务的写在车上
        LiftLeaving = "lift.leaving",        // 要取消，但车还在层间线或轿厢里，等它开出来再取消
        LiftBusy = "lift.group_open",        // 要乘的提升机还有没完成的换层任务组（可能是残留的），完成或删除那一组以后才能再换层；只提示，不报警
        LiftWait = "lift.waiting",           // 车停着在等提升机 Lift：等它过来、等它送到、等它允许进出；只提示，不报警
        LiftFault = "lift.fault",            //   … 它正报着故障 Fault
        NoRoute = "route.none",              // 地图上没有路到终点，等人改终点
        PickupNoGoods = "pickup.no_goods",   // 取完货、托板升着，车的有货开关报无货：原地等人处理，报有货了自动出发；只提示，不报警
        NotAtPickup = "pickup.not_at_start", // 车 RmsId 不在取货起点 Cell，取货指令先不发，等车回到起点；只提示，不报警
        NotAtDropoff = "dropoff.not_at_end", // 车 RmsId 不在放货终点 Cell，放货指令先不发，等车回到终点；只提示，不报警
        PortGoods = "port.goods",            // 出口有货，等人取走
        PortLogic = "port.logic",            // 出口没货，但还有逻辑有货
        PortEmpty = "port.empty",            // 入口还没有货
        PortBusy = "port.busy",              // 站台设备没准备好
        PortError = "port.error",            // 站台读不到
        PortCar = "port.car",                // 口里有别的车，或前面的车还没做完
        PortFull = "port.full",              // 去这个出口的车够多了
        // 以下写在车上，不写在任务上（CarWaitsSnapshot）；都只提示，不报警。没有任务号可写的车在路上被挡住，也用上面的 Traffic、TrafficQueue、NoWay 写在车上
        OffRoute = "vehicle.off_route",      // 车报的位置 Cell 不在它的路线上，等它下次上报；对上了就没了
        OffRouteTaken = "vehicle.off_route_taken", // … 那一格现在是车 RmsId 占着
        ChargeNone = "charge.none",          // 想去充电，充电位都停用了，或本层没有又不能换层去充
        ChargeFull = "charge.full",          //   … 充电位上都有车
        ChargeLayerFull = "charge.layer_full", // … 空充电位所在的层车数满了
        ChargeNoPath = "charge.no_path",     //   … 开不过去
        ChargeTooFar = "charge.too_far",     //   … 电量不够开到充电位 Cell
        NotCharging = "charge.not_charging"; // 停在充电位 Cell 上、系统按充电中算，车却没报在充电

    /// <summary>等站台口：排队、等人取货都是正常的，不算异常</summary>
    public bool IsPort => Code.StartsWith("port.", StringComparison.Ordinal);
}

/// <summary>还没做完的货：入库 = 正要放到这一格，出库 = 正要从这一格取走</summary>
public sealed record PlannedCargo(string? Barcode);

/// <summary>查互相等用的单：From = 起点，已取走的为空</summary>
public sealed record LaneJob(string Id, int? From, int To);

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
    public IEnumerable<int> ToClear(int cell) => !_at.TryGetValue(cell, out var l) ? [] : l is { Low: true, High: true } ? Beside(cell) : l.Cells;

    /// <summary>cell 和通道里前后相邻的格：车停在这几格，别的车就停不进 cell。不在通道里返回空</summary>
    public IEnumerable<int> Beside(int cell) => !_at.TryGetValue(cell, out var l) ? [] : l.Cells.Skip(Math.Max(0, l.Index - 1)).Take(l.Index == 0 ? 2 : 3);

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

    /// <summary>
    /// 互相等成一圈、谁都做不了的单 → 圈里的单，按谁等谁排，从它自己开始。
    /// 先把能做的单（包括做完一张才轮到的）都当成做完，剩下的还绕成圈才算：双通道一头被圈住、另一头能让开的不算
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<LaneJob>> Loops(IEnumerable<LaneJob> jobs, IReadOnlySet<int> goods, IReadOnlyDictionary<int, PlannedCargo> incoming, IReadOnlyDictionary<int, PlannedCargo> outgoing)
    {
        var left = jobs.ToList();
        var (now, inc, outg) = (goods.ToHashSet(), incoming.ToDictionary(), outgoing.ToDictionary());
        TaskWait? Wait(LaneJob j) => (j.From is int f ? Pickup(f, now, inc, outg) : null) ?? Dropoff(j.To, now, inc, outg);
        Dictionary<string, IReadOnlyList<LaneJob>> Rings()
        {
            var next = new Dictionary<LaneJob, LaneJob>();
            var (from, to) = (left.ToLookup(x => x.From), left.ToLookup(x => (int?)x.To));   // 单子多，先分好组再查
            foreach (var j in left)
                if (Wait(j) is { Code: TaskWait.Inner or TaskWait.Outbound or TaskWait.Inbound, Cell: int c } w && (w.Code == TaskWait.Outbound ? from : to)[c].FirstOrDefault(x => x != j) is { } owner) next[j] = owner;
            var rings = new Dictionary<string, IReadOnlyList<LaneJob>>(StringComparer.Ordinal);
            foreach (var j in left)
            {
                var ring = new List<LaneJob> { j };
                while (next.TryGetValue(ring[^1], out var owner) && !ring.Contains(owner)) ring.Add(owner);
                if (next.GetValueOrDefault(ring[^1]) == j) rings[j.Id] = ring;
            }
            return rings;
        }
        if (Rings().Count == 0) return Rings();   // 平时没有圈，到这里就完
        // 还没变成任务的 WMS 出库单，当成会取走
        foreach (int c in outg.Keys.Where(c => !left.Any(j => j.From == c)).ToList()) { now.Remove(c); outg.Remove(c); }
        while (left.RemoveAll(j =>
               {
                   if (Wait(j) is not null) return false;
                   if (j.From is int f) { now.Remove(f); outg.Remove(f); }
                   if (_map.Cells[j.To].Type == CellType.Cell) { inc.Remove(j.To); now.Add(j.To); }
                   return true;
               }) > 0) { }
        return Rings();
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
