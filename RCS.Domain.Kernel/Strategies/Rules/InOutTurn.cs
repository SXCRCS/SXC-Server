namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>任务方向：从站台取货是入库，往站台放货是出库，其余（移库、站台到站台）不参与轮流</summary>
public enum JobFlow { Other, In, Out }

/// <summary>
/// 一层的出入库轮到谁（Kernel:Dispatch:InOutRatio）。每派一单按份额记账：Owed &gt; 0 欠出库，&lt; 0 欠入库；不欠时派和上一单相反的。
/// 只有一边有活时全给它，欠账最多记一轮，另一边来活后不会连着补很多单。
/// </summary>
public readonly record struct InOutTurn(double Owed, bool LastIn)
{
    /// <summary>"入库:出库"，如 "1:1"、"2:1"；写错返回 null</summary>
    public static (int In, int Out)? Parse(string? text) =>
        text?.Split(':', StringSplitOptions.TrimEntries) is [var a, var b] && int.TryParse(a, out int i) && int.TryParse(b, out int o) && i > 0 && o > 0 ? (i, o) : null;

    public JobFlow Next => Owed > 1e-6 ? JobFlow.Out : Owed < -1e-6 ? JobFlow.In : LastIn ? JobFlow.Out : JobFlow.In;

    /// <summary>派出一单以后</summary>
    public InOutTurn After(JobFlow flow, (int In, int Out) ratio) => flow switch
    {
        JobFlow.In => new(Math.Min(1, Owed + 1.0 / ratio.In), true),
        JobFlow.Out => new(Math.Max(-1, Owed - 1.0 / ratio.Out), false),
        _ => this,
    };

    /// <summary>
    /// jobs 已按优先级和时间排好：同优先级、同一层的出入库单在它们自己占的位置上交替，别的单不动。
    /// 现在不能派的单（前置不满足）不参与，免得占着轮次；last = 排在最后的单（通道里有车在忙），前面的轮完才轮到
    /// </summary>
    public static List<StrategyJob> Order(IReadOnlyList<StrategyJob> jobs, (int In, int Out) ratio, IReadOnlyDictionary<int, InOutTurn>? turns, IReadOnlySet<string>? last = null)
    {
        var result = jobs.ToList();
        var now = turns is null ? new Dictionary<int, InOutTurn>() : new Dictionary<int, InOutTurn>(turns);
        foreach (var g in Enumerable.Range(0, jobs.Count).Where(i => jobs[i].PreconditionsMet && jobs[i].Flow != JobFlow.Other)
                     .GroupBy(i => (jobs[i].Priority, jobs[i].Pickup.Layer, Last: last?.Contains(jobs[i].JobId) == true)))
        {
            var ins = new Queue<int>(g.Where(i => jobs[i].Flow == JobFlow.In));
            var outs = new Queue<int>(g.Where(i => jobs[i].Flow == JobFlow.Out));
            var turn = now.GetValueOrDefault(g.Key.Layer);
            foreach (int slot in g)
            {
                var flow = ins.Count == 0 ? JobFlow.Out : outs.Count == 0 ? JobFlow.In : turn.Next;
                result[slot] = jobs[(flow == JobFlow.In ? ins : outs).Dequeue()];
                turn = turn.After(flow, ratio);
            }
            now[g.Key.Layer] = turn;
        }
        return result;
    }
}
