using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>停车规则要用的地图特征（只看地图，启动时算一次）：路口、提升机口的层间线和它对着的轨道格、两头通的通道</summary>
internal sealed class SpotMap
{
    private static readonly (int Dx, int Dy, EdgeMask Edge)[] Sides = [(1, 0, EdgeMask.R), (-1, 0, EdgeMask.L), (0, -1, EdgeMask.U), (0, 1, EdgeMask.D)];
    private readonly SiteMap _map;
    private readonly HashSet<int> _junctions = new(), _through = new(), _mouths = new();
    private readonly Dictionary<int, int> _liftLines = new();   // 层间线的格 → 它连着的轿厢格

    public SpotMap(SiteMap map)
    {
        _map = map;
        for (int c = 0; c < map.Cells.Count; c++)
            if (map.Cells[c].Type == CellType.Road && Open(c, true).Any(IsRoad) && Open(c, false).Any(IsRoad)) _junctions.Add(c);
        // 提升机格往外一直到第一个路口，都是层间线（取放货格）
        foreach (int lift in map.LiftCells())
        {
            var queue = new Queue<int>(Around(lift));
            while (queue.TryDequeue(out int c))
            {
                if (!IsRoad(c)) continue;
                if (_junctions.Contains(c)) _mouths.Add(c);
                else if (_liftLines.TryAdd(c, lift)) foreach (int n in Around(c)) queue.Enqueue(n);
            }
        }
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>())
            if (Around(lane.Cells[0]).Concat(Around(lane.Cells[^1])).Where(IsRoad).Except(lane.Cells).Distinct().Count() > 1) _through.UnionWith(lane.Cells);
    }

    public bool IsJunction(int cell) => _junctions.Contains(cell);
    public bool IsLiftLine(int cell) => _liftLines.ContainsKey(cell);
    /// <summary>层间线口对着的那格轨道：只能经过、不能停，停了里面的车就出不来（用户 2026-12-26 定）</summary>
    public bool IsMouth(int cell) => _mouths.Contains(cell);
    /// <summary>这一格是哪个轿厢格外面的层间线；不是层间线为 null</summary>
    public int? LiftOfLine(int cell) => _liftLines.TryGetValue(cell, out int lift) ? lift : null;
    public bool IsThroughLane(int cell) => _through.Contains(cell);

    private bool IsRoad(int c) => _map.Cells[c].Type == CellType.Road;
    internal IEnumerable<int> Around(int c) => Open(c, true).Concat(Open(c, false));

    // 横向 / 纵向开得过去的相邻格
    private IEnumerable<int> Open(int c, bool horizontal)
    {
        int local = _map.LocalOf(c), x = local % _map.Width, y = local / _map.Width;
        foreach (var (dx, dy, edge) in Sides)
            if (dx != 0 == horizontal && (_map.Cells[c].AllowedOut & edge) != 0 && x + dx >= 0 && x + dx < _map.Width && y + dy >= 0 && y + dy < _map.Height
                && _map.Cells[c + dy * _map.Width + dx].Type != CellType.Wall) yield return c + dy * _map.Width + dx;
    }
}

/// <summary>避让点的代价（秒，越小越好，docs/避让综合设计.md 第 3 节）</summary>
internal sealed record SpotCost(double Travel, double Return, double Overlap, double Stop)
{
    public double Total => Travel + Return + Overlap + Stop;
    public override string ToString() => $"{Total:F1} 秒 = 去程 {Travel:F1} + 回程多走 {Return:F1} + 影响别人 {Overlap:F1} + 停放 {Stop:F1}";

    /// <summary>路线和别的车剩余路线的重叠：同一段反着走算相向，否则进入别人要走的格算同向</summary>
    public static double OverlapOf(Route route, EvasionConfig cfg, IReadOnlySet<int> otherCells, IReadOnlySet<(int From, int To)> otherMoves)
    {
        double sum = 0;
        for (int i = 1; i < route.Poses.Count; i++)
        {
            int a = route.Poses[i - 1].CellIdx, b = route.Poses[i].CellIdx;
            if (a != b) sum += otherMoves.Contains((b, a)) ? cfg.HeadOnSeconds : otherCells.Contains(b) ? cfg.SameWaySeconds : 0;
        }
        return sum;
    }
}
