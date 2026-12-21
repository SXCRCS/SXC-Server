using Kean.Domain.Kernel.Models;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>
/// 按路段统计给建议（docs/避让综合设计.md 第 10 节，纯函数）。
/// 软单向：逆向只加代价、不禁止。建议：相向退让每天耽误的秒数 大于 少数方向的车绕行每天多走的秒数。停用：启用后每天耽误 + 绕行的秒数比启用前还多。
/// 预留货位：每天退让耽误超过设定值，而且多半是附近没有空位可退。
/// </summary>
public static class SegmentAdvisor
{
    public const int MinDays = 3;   // 启用前后都至少有这么多天的数据才比较

    /// <summary>一个路段的结论。Forward = 建议 / 已启用的方向是不是格号变大的方向；Before、After = 每天耽误的秒数</summary>
    public sealed record Verdict(int Segment, bool Forward, double Before, double After);

    /// <summary>rows = 近几天的统计；detourSeconds = 不走这一段要多花几秒，null = 绕不过去或不是直的轨道段；enabled = 已启用的路段 → 是不是正向</summary>
    public static (IReadOnlyList<Verdict> Suggest, IReadOnlyList<Verdict> Stop) OneWay(IReadOnlyList<SegmentDay> rows, Func<int, double?> detourSeconds, IReadOnlyDictionary<int, bool> enabled)
    {
        var suggest = new List<Verdict>();
        var stop = new List<Verdict>();
        foreach (var g in rows.GroupBy(r => r.Stat.Segment).OrderBy(g => g.Key))
        {
            if (detourSeconds(g.Key) is not double detour) continue;
            var off = g.Where(r => !r.OneWay).ToList();
            var on = g.Where(r => r.OneWay).ToList();
            if (enabled.TryGetValue(g.Key, out bool forward))
            {
                if (Days(off) < MinDays || Days(on) < MinDays) continue;
                double diverted = Math.Max(0, PerDay(off, s => forward ? s.Backward : s.Forward) - PerDay(on, s => forward ? s.Backward : s.Forward));
                double before = PerDay(off, s => s.DelaySeconds), after = PerDay(on, s => s.DelaySeconds) + diverted * detour;
                if (after > before) stop.Add(new Verdict(g.Key, forward, before, after));
                continue;
            }
            if (Days(off) < MinDays || off.Sum(r => r.Stat.HeadOn) == 0) continue;
            double up = PerDay(off, s => s.Forward), down = PerDay(off, s => s.Backward), evades = off.Sum(r => r.Stat.Evades);
            double saved = PerDay(off, s => s.DelaySeconds) * Math.Min(1, off.Sum(r => r.Stat.HeadOn) / Math.Max(1, evades)), extra = Math.Min(up, down) * detour;
            if (saved > extra) suggest.Add(new Verdict(g.Key, up >= down, saved, extra));
        }
        return (suggest, stop);
    }

    /// <summary>要加预留货位的路段 → 每天耽误的秒数</summary>
    public static IReadOnlyDictionary<int, double> Reserve(IReadOnlyList<SegmentDay> rows, double delaySeconds)
    {
        var result = new Dictionary<int, double>();
        foreach (var g in rows.GroupBy(r => r.Stat.Segment))
        {
            var all = g.ToList();
            double perDay = PerDay(all, s => s.DelaySeconds);
            if (Days(all) >= MinDays && perDay > delaySeconds && all.Sum(r => r.Stat.NoSpot) * 2 >= all.Sum(r => r.Stat.Evades)) result[g.Key] = perDay;
        }
        return result;
    }

    private static int Days(List<SegmentDay> rows) => rows.Select(r => r.Day).Distinct().Count();
    private static double PerDay(List<SegmentDay> rows, Func<SegmentStat, double> value) => rows.Sum(r => value(r.Stat)) / Math.Max(1, Days(rows));
}
