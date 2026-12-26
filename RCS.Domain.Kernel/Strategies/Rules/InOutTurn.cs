using Kean.Domain.Kernel.Models;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>任务方向：从站台取货是入库，往站台放货是出库，货位到货位是移库；站台到站台不参与轮流</summary>
public enum JobFlow { Other, In, Out, Move }

/// <summary>
/// 一层的入库、出库、移库轮到谁（Kernel:Dispatch:InOutRatio）。每派一台车，那一种就记 1 / 份额；有活的几种里记得最少的先派，一样多的按入库、出库、移库的次序轮。
/// 比例是相对的，通道深浅在前：按深浅还轮不到的单不参与，别的种类在等的单先派，剩下的才按比例。只有一种有活时全给它；落下的最多补一轮，后来才有活的不会连着派很多单。
/// </summary>
public readonly record struct InOutTurn(double In, double Out, double Move, JobFlow Last)
{
    /// <summary>"入库:出库:移库"，如 "1:1:1"、"2:1:1"；只写两项时移库不参与轮流；写错返回 null</summary>
    public static (int In, int Out, int Move)? Parse(string? text)
    {
        var parts = text?.Split(':', StringSplitOptions.TrimEntries).Select(x => int.TryParse(x, out int n) && n > 0 ? n : 0).ToArray();
        return parts is not { Length: 2 or 3 } || parts.Contains(0) ? null : (parts[0], parts[1], parts.Length == 3 ? parts[2] : 0);
    }

    public static JobFlow FlowOf(SiteMap map, int pickup, int dropoff) => (PortGate.IsPort(map, pickup), PortGate.IsPort(map, dropoff)) switch
    {
        (true, false) => JobFlow.In,
        (false, true) => JobFlow.Out,
        (false, false) => JobFlow.Move,
        _ => JobFlow.Other,
    };

    private double Used(JobFlow flow) => flow switch { JobFlow.In => In, JobFlow.Out => Out, _ => Move };

    private static int Share(JobFlow flow, (int In, int Out, int Move) ratio) => flow switch { JobFlow.In => ratio.In, JobFlow.Out => ratio.Out, JobFlow.Move => ratio.Move, _ => 0 };

    /// <summary>有活的几种里，下一台车给哪一种</summary>
    public JobFlow Next(IEnumerable<JobFlow> waiting)
    {
        var turn = this;
        return waiting.OrderBy(f => Math.Round(turn.Used(f), 6)).ThenBy(f => ((int)f - (int)turn.Last + 2) % 3).First();
    }

    /// <summary>派出一单以后</summary>
    public InOutTurn After(JobFlow flow, (int In, int Out, int Move) ratio)
    {
        if (Share(flow, ratio) is not (> 0 and var share)) return this;
        double Add(JobFlow f, double used) => f == flow ? used + 1.0 / share : used;
        var (i, o, m) = (Add(JobFlow.In, In), Add(JobFlow.Out, Out), Add(JobFlow.Move, Move));
        double floor = Math.Max(i, Math.Max(o, m)) - 1;
        (i, o, m) = (Math.Max(i, floor), Math.Max(o, floor), Math.Max(m, floor));
        double least = Math.Min(i, Math.Min(o, m));
        return new(i - least, o - least, m - least, flow);
    }

    /// <summary>
    /// jobs 已按优先级和时间排好：同优先级、同一层的入库、出库、移库单在它们自己占的位置上轮流，别的单不动。
    /// 现在不能派的单（前置不满足）不参与，免得占着轮次；别的种类在等的单（Awaited）排在前面，照样记账；last = 排在最后的单（通道里有车在忙），前面的轮完才轮到
    /// </summary>
    public static List<StrategyJob> Order(IReadOnlyList<StrategyJob> jobs, (int In, int Out, int Move) ratio, IReadOnlyDictionary<int, InOutTurn>? turns, IReadOnlySet<string>? last = null)
    {
        var result = jobs.ToList();
        var now = turns is null ? new Dictionary<int, InOutTurn>() : new Dictionary<int, InOutTurn>(turns);
        foreach (var g in Enumerable.Range(0, jobs.Count).Where(i => jobs[i].PreconditionsMet && Share(jobs[i].Flow, ratio) > 0)
                     .GroupBy(i => (jobs[i].Priority, jobs[i].Pickup.Layer, Last: last?.Contains(jobs[i].JobId) == true)))
        {
            var turn = now.GetValueOrDefault(g.Key.Layer);
            var slots = new Queue<int>(g);
            foreach (int i in g.Where(i => jobs[i].Awaited))
            {
                result[slots.Dequeue()] = jobs[i];
                turn = turn.After(jobs[i].Flow, ratio);
            }
            var waiting = g.Where(i => !jobs[i].Awaited).GroupBy(i => jobs[i].Flow).ToDictionary(x => x.Key, x => new Queue<int>(x));
            foreach (int slot in slots)
            {
                var flow = turn.Next(waiting.Keys);
                result[slot] = jobs[waiting[flow].Dequeue()];
                if (waiting[flow].Count == 0) waiting.Remove(flow);
                turn = turn.After(flow, ratio);
            }
            now[g.Key.Layer] = turn;
        }
        return result;
    }
}
