using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 路段：两个路口之间的一段轨道、一条货位通道各算一段，路口自己算一段；用这一段里最小的格号当编号。只看地图，启动时算一次。
/// 直的轨道段有方向：格号变大（向右、向下）= 正向。避让统计和软单向都按它记（docs/避让综合设计.md 第 10 节）
/// </summary>
internal sealed class RoadSegments
{
    private readonly SiteMap _map;
    private readonly SpotMap _spots;
    private readonly Dictionary<int, int[]> _cells = new();
    private readonly Dictionary<int, int> _of = new();
    private readonly HashSet<int> _straight = new();

    public RoadSegments(SiteMap map, SpotMap spots)
    {
        (_map, _spots) = (map, spots);
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>()) if (!lane.Cells.Any(_of.ContainsKey)) Add(lane.Cells);
        for (int c = 0; c < map.Cells.Count; c++)
        {
            if (map.Cells[c].Type != CellType.Road || _of.ContainsKey(c)) continue;
            if (spots.IsJunction(c)) { Add([c]); continue; }
            var seen = new List<int> { c };
            for (int i = 0; i < seen.Count; i++)
                foreach (int n in spots.Around(seen[i]).Where(n => map.Cells[n].Type == CellType.Road && !spots.IsJunction(n) && !_of.ContainsKey(n) && !seen.Contains(n))) seen.Add(n);
            Add(seen);
        }
        foreach (int s in _cells.Keys) if (DetourCells(s) is not null) _straight.Add(s);

        void Add(IEnumerable<int> cells) { var a = cells.Order().ToArray(); _cells[a[0]] = a; foreach (int x in a) _of[x] = a[0]; }
    }

    public int Of(int cell) => _of.GetValueOrDefault(cell, cell);
    public IReadOnlyList<int> CellsOf(int segment) => _cells.TryGetValue(segment, out var a) ? a : [segment];

    /// <summary>能设单向的段：两格以上、一条直线、两头都接着轨道，而且有别的路能绕过去</summary>
    public bool CanBeOneWay(int segment) => _straight.Contains(segment);

    private (int Before, int After)? Ends(int segment)
    {
        var a = CellsOf(segment);
        if (a.Count < 2 || a.Any(c => _map.Cells[c].Type != CellType.Road)) return null;
        int step = a[1] - a[0];
        if (step != 1 && step != _map.Width || a.Zip(a.Skip(1)).Any(p => p.Second - p.First != step)) return null;
        return _spots.Around(a[0]).Contains(a[0] - step) && _spots.Around(a[^1]).Contains(a[^1] + step) ? (a[0] - step, a[^1] + step) : null;
    }

    /// <summary>离这一段最近、可以改成预留货位的通道口货位：通道深 2 格以上，优先一头不通的；taken = 已经预留的。找不到返回 null</summary>
    public int? ReserveCell(int segment, IReadOnlySet<int> taken)
    {
        var from = CellsOf(segment);
        var seen = new HashSet<int>(from);
        var queue = new Queue<int>(from);
        int? through = null;
        while (queue.TryDequeue(out int c))
            foreach (int n in _spots.Around(c).Where(n => _map.LayerOf(n) == _map.LayerOf(from[0]) && seen.Add(n)))
            {
                if (_map.Cells[n].Type == CellType.Road) { queue.Enqueue(n); continue; }
                var lane = CellsOf(Of(n));
                if (_map.Cells[n].Type != CellType.Cell || _map.Cells[n].NoStop || lane.Count < 2 || lane.Any(taken.Contains)) continue;
                if (!_spots.IsThroughLane(n)) return n;
                through ??= n;
            }
        return through;
    }

    /// <summary>不走这一段、从一头到另一头要多走几格；绕不过去返回 null</summary>
    public int? DetourCells(int segment)
    {
        if (Ends(segment) is not (int from, int to)) return null;
        var closed = CellsOf(segment).ToHashSet();
        var dist = new Dictionary<int, int> { [from] = 0 };
        var queue = new Queue<int>([from]);
        while (queue.TryDequeue(out int c))
        {
            if (c == to) return Math.Max(0, dist[c] - closed.Count - 1);
            foreach (int n in _spots.Around(c)) if (!closed.Contains(n) && _map.LayerOf(n) == _map.LayerOf(from) && dist.TryAdd(n, dist[c] + 1)) queue.Enqueue(n);
        }
        return null;
    }
}

/// <summary>按路段攒避让统计，派车层每分钟取走落库</summary>
internal sealed class EvasionStats(RoadSegments segments)
{
    public RoadSegments Segments => segments;
    private readonly Dictionary<int, SegmentStat> _stats = new();
    private readonly Dictionary<int, (int Segment, int First, int Last)> _on = new();   // 车 → 正在走的路段、进来的格、最近的格

    private readonly Dictionary<int, int> _noSpotAt = new();                           // 车 → 上次没处退时停的格
    private int? _at;                                                                  // 上次看车的那一拍

    private void Add(int segment, Func<SegmentStat, SegmentStat> change) => _stats[segment] = change(_stats.GetValueOrDefault(segment) ?? new SegmentStat(segment));

    /// <summary>退让了一次；cell = 堵住的地方，far = 附近没有空位、停到了远处或轨道上。耽误的时间从现在算到它接着去原终点</summary>
    public void Evaded(VehicleRuntime v, int cell, bool far, int now)
    {
        v.EvadeSince ??= (segments.Of(cell), now);
        Add(segments.Of(cell), s => s with { Evades = s.Evades + 1, NoSpot = s.NoSpot + (far ? 1 : 0) });
    }

    /// <summary>根本没有地方退；车没挪过位置就只记一次（会反复重试）</summary>
    public void NoSpot(VehicleRuntime v, int cell)
    {
        if (_noSpotAt.TryGetValue(v.RmsId, out int at) && at == v.LastConfirmed.CellIdx) return;
        _noSpotAt[v.RmsId] = v.LastConfirmed.CellIdx;
        Add(segments.Of(cell), s => s with { NoSpot = s.NoSpot + 1 });
    }

    public void HeadOn(int cell) => Add(segments.Of(cell), s => s with { HeadOn = s.HeadOn + 1 });

    /// <summary>
    /// 每拍看一眼车：离开一个能设单向的路段时按进、出的格记方向；退让结束的记耽误秒数；停等记在它进不去的那一段，排队记在它停着的那一段。
    /// 正在退让的已经算在耽误里，不再记。conflict = 被挡住的车要进、进不去的格
    /// </summary>
    public void Track(IEnumerable<VehicleRuntime> vehicles, int now, double tickSeconds, Func<VehicleRuntime, int?> conflict)
    {
        double passed = (now - (_at ?? now)) * tickSeconds;
        _at = now;
        foreach (var v in vehicles)
        {
            if (v.EvadeSince is var (at, since) && v.Continuation is null) { v.EvadeSince = null; Add(at, s => s with { DelaySeconds = s.DelaySeconds + (now - since) * tickSeconds }); }
            if (v.LastConfirmed is null) continue;
            int cell = v.LastConfirmed.CellIdx, segment = segments.Of(cell);
            if (passed > 0 && v.EvadeSince is null)
            {
                if (v.IsHalted && v.HoldBlocker!.Blockers.Count > 0) Add(segments.Of(conflict(v) ?? cell), s => s with { HoldSeconds = s.HoldSeconds + passed });
                else if (v.Route is null && RequestTracker.WaitingGoal(v) is not null) Add(segment, s => s with { QueueSeconds = s.QueueSeconds + passed });
            }
            if (_on.TryGetValue(v.RmsId, out var on) && on.Segment == segment) { _on[v.RmsId] = on with { Last = cell }; continue; }
            if (on.First != on.Last && segments.CanBeOneWay(on.Segment)) Add(on.Segment, s => on.Last > on.First ? s with { Forward = s.Forward + 1 } : s with { Backward = s.Backward + 1 });
            _on[v.RmsId] = (segment, cell, cell);
        }
    }

    public IReadOnlyList<SegmentStat> Drain() { var all = _stats.Values.OrderBy(s => s.Segment).ToList(); _stats.Clear(); return all; }
}
