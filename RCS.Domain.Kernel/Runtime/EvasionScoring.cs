using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/EvasionScoring.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 避让评分器（方案 v0.7E §11.2）：参数化 + 回放标定。系数全部来自 EvasionScoringWeights（场地配置），代码里不留系数；
// yzc: 相向判定统一用"方向 + 相反判定函数"（GridDirections），不再手写坐标比较。评分越低越好。

/// <summary>yzc: 格间行进方向（地图坐标：East = x+1，West = x-1，South = y+1，North = y-1）；None = 同格（原地动作 / 等待）</summary>
public enum GridDirection { None, East, West, South, North }

/// <summary>yzc: 方向函数（全内核唯一的方向 / 相反判定入口，§11.2）</summary>
public static class GridDirections {
    /// <summary>yzc: 从 from 格到相邻格 to 的方向；同格或不相邻返回 None</summary>
    public static GridDirection Of(SiteMap map, int from, int to) {
        int w = map.Width;
        int dx = to % w - from % w, dy = to / w - from / w;
        return (dx, dy) switch {
            (1, 0) => GridDirection.East,
            (-1, 0) => GridDirection.West,
            (0, 1) => GridDirection.South,
            (0, -1) => GridDirection.North,
            _ => GridDirection.None,
        };
    }

    /// <summary>yzc: 两个方向是否相反（相向）；None 与任何方向都不相反</summary>
    public static bool IsOpposite(GridDirection a, GridDirection b) => (a, b) switch {
        (GridDirection.East, GridDirection.West) or (GridDirection.West, GridDirection.East) => true,
        (GridDirection.South, GridDirection.North) or (GridDirection.North, GridDirection.South) => true,
        _ => false,
    };
}

/// <summary>yzc: 他车剩余路线上的一步移动（相向判定用）</summary>
public record OtherMove(int RmsId, int FromCell, int ToCell, GridDirection Direction);

/// <summary>
/// yzc: 评分上下文（方案 §11.2）：规划器之外评分需要的全部只读输入，由内核在单写者循环里一次组装，评分器不查任何内核状态。
/// yzc: GoalDistance / ConflictDistance 是以原终点 / 冲突格为源的 BFS 格数（DistanceCache），没有时为 null。
/// yzc: CellHeat = 他车剩余路线经过每格的次数；OtherOccupied = 他车执行期占用；LockedLaneOfCell = 他车持有方向锁的巷道（格 → 巷道号）。
/// </summary>
public sealed record EvasionContext(
    SiteMap Map,
    int SelfRmsId,
    Pose Origin,
    int? ConflictCell,
    IReadOnlyList<int>? GoalDistance,
    IReadOnlyList<int>? ConflictDistance,
    IReadOnlyDictionary<int, int> CellHeat,
    IReadOnlySet<int> OtherOccupied,
    IReadOnlyList<OtherMove> OtherMoves,
    IReadOnlyDictionary<int, int> LockedLaneOfCell,
    EvasionConfig Config);

/// <summary>yzc: 评分分量拆解（完整日志与回放标定用）：每项 = 原始量 × 权重，Total 为各项之和（CellTypeBonus 为负数）</summary>
public sealed record EvasionScoreBreakdown(
    double PathSteps, double Congestion, double ZoneHeat, double RetreatDist, double ConflictDist,
    double RelativeHeat, double PreferredMaxSteps, double HeadOn, double LockOverlap, double CellTypeBonus) {
    public double Total => PathSteps + Congestion + ZoneHeat + RetreatDist + ConflictDist
                         + RelativeHeat + PreferredMaxSteps + HeadOn + LockOverlap + CellTypeBonus;

    public string Describe() =>
        $"总分 {Total:F1} = 步数 {PathSteps:F1} + 拥堵 {Congestion:F1} + 热度 {ZoneHeat:F1} + 后退 {RetreatDist:F1} + 离冲突近 {ConflictDist:F1}"
        + $" + 相对热度 {RelativeHeat:F1} + 超步数 {PreferredMaxSteps:F1} + 相向 {HeadOn:F1} + 锁重叠 {LockOverlap:F1} + 避让区 {CellTypeBonus:F1}";
}

/// <summary>yzc: 避让评分器契约（方案 §11.2）：Score 越低越好；Explain 给出分量拆解（完整日志 / 标定用），Score 必须等于 Explain(...).Total</summary>
public interface IEvasionScorer {
    double Score(Route route, EvasionScoringWeights w, EvasionContext ctx);
    EvasionScoreBreakdown Explain(Route route, EvasionScoringWeights w, EvasionContext ctx);
}

/// <summary>
/// yzc: 默认评分器。各分量的原始量（再乘对应权重）：
/// yzc:   步数       = 路线移动步数（换格的步）；
/// yzc:   拥堵       = 目标格 HeatRadius 内被他车占着的格数；
/// yzc:   热度       = 目标格 HeatRadius 内他车剩余路线经过次数之和；
/// yzc:   后退       = max(0, 目标到原终点格数 − 起点到原终点格数)，没有原终点为 0；
/// yzc:   离冲突近   = max(0, ConflictClearCells − 目标到冲突格格数)，没有冲突格为 0；
/// yzc:   相对热度   = 目标热度 − 起点热度（可为负：退到更冷的地方更好）；
/// yzc:   超步数     = max(0, 步数 − PreferredMaxSteps)；
/// yzc:   相向       = 路线上与他车剩余路线共用格、方向相反的步数（GridDirections.IsOpposite）；
/// yzc:   锁重叠     = 路线进入的、他车持有方向锁的巷道条数；
/// yzc:   避让区     = 目标在专用避让区时为 1，取负（奖励）。
/// </summary>
public sealed class DefaultEvasionScorer : IEvasionScorer {
    public double Score(Route route, EvasionScoringWeights w, EvasionContext ctx) => Explain(route, w, ctx).Total;

    public EvasionScoreBreakdown Explain(Route route, EvasionScoringWeights w, EvasionContext ctx) {
        var map = ctx.Map; var cfg = ctx.Config;
        int target = route.Poses[route.LastStep].CellIdx;
        int origin = ctx.Origin.CellIdx;

        int steps = 0, headOn = 0;
        var lanes = new HashSet<int>();
        for (int i = 1; i < route.Poses.Count; i++) {
            int a = route.Poses[i - 1].CellIdx, b = route.Poses[i].CellIdx;
            if (ctx.LockedLaneOfCell.TryGetValue(b, out int lane)) lanes.Add(lane);
            if (a == b) continue;
            steps++;
            var dir = GridDirections.Of(map, a, b);
            // yzc: 相向：他车剩余路线在同一段（共用起止格之一）上走相反方向
            if (ctx.OtherMoves.Any(m => GridDirections.IsOpposite(dir, m.Direction)
                                        && (m.FromCell == a || m.FromCell == b || m.ToCell == a || m.ToCell == b)))
                headOn++;
        }

        int heatTarget = HeatAround(map, ctx.CellHeat, target, cfg.HeatRadius);
        int heatOrigin = HeatAround(map, ctx.CellHeat, origin, cfg.HeatRadius);
        int congestion = Around(map, target, cfg.HeatRadius).Count(ctx.OtherOccupied.Contains);
        int retreat = ctx.GoalDistance is { } gd && gd[target] < DistanceCache.Unreachable && gd[origin] < DistanceCache.Unreachable
            ? Math.Max(0, gd[target] - gd[origin]) : 0;
        int nearConflict = ctx.ConflictDistance is { } cd && cd[target] < DistanceCache.Unreachable
            ? Math.Max(0, cfg.ConflictClearCells - cd[target]) : 0;
        int overSteps = Math.Max(0, steps - cfg.PreferredMaxSteps);
        bool preferred = cfg.PreferredCells?.Contains(target) ?? false;

        return new EvasionScoreBreakdown(
            PathSteps: steps * w.PathSteps,
            Congestion: congestion * w.Congestion,
            ZoneHeat: heatTarget * w.ZoneHeat,
            RetreatDist: retreat * w.RetreatDist,
            ConflictDist: nearConflict * w.ConflictDist,
            RelativeHeat: (heatTarget - heatOrigin) * w.RelativeHeat,
            PreferredMaxSteps: overSteps * w.PreferredMaxStepsPenalty,
            HeadOn: headOn * w.HeadOnPenalty,
            LockOverlap: lanes.Count * w.LockOverlapPenalty,
            CellTypeBonus: preferred ? -w.CellTypeBonus : 0);
    }

    private static int HeatAround(SiteMap map, IReadOnlyDictionary<int, int> heat, int cell, int radius) =>
        Around(map, cell, radius).Sum(c => heat.TryGetValue(c, out int h) ? h : 0);

    /// <summary>yzc: 曼哈顿半径内的格（含自身）</summary>
    private static IEnumerable<int> Around(SiteMap map, int cell, int radius) {
        int w = map.Width, x0 = cell % w, y0 = cell / w;
        for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius + Math.Abs(dy); dx <= radius - Math.Abs(dy); dx++) {
                int x = x0 + dx, y = y0 + dy;
                if (x >= 0 && y >= 0 && x < w && y < map.Height) yield return y * w + x;
            }
    }
}
