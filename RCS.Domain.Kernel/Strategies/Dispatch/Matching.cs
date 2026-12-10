using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Dispatch/Matching.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Dispatch，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Strategies.Dispatch;

// yzc: 策略规格 §3.5 —— 派车两级目标的纯数学部分：
//      第一级"保序选行"= 横贯拟阵上的贪心（按行键序逐行尝试增广），
//      第二级"定车"= 选定行集 S 上的矩形最小 Σ 代价指派（Hungarian/JV，n ≤ m）。
//      本文件只处理固定已知二部图（行=作业，列=车），不做试算、不读快照，便于小图穷举对拍（ST-9/10/11/12）。

/// <summary>yzc: 一条已验证可行的边（行 r 可由列 c 承担，代价 Cost ≥ 0，单位拍）。</summary>
public readonly record struct MatchEdge(int Row, int Col, long Cost);

/// <summary>yzc: 匹配预算耗尽（MaxMatchingOperations）。内部用于跳出，调用方据此降级。</summary>
public sealed class MatchingBudgetExceededException : Exception
{
    public MatchingBudgetExceededException() : base("yzc: 匹配操作预算耗尽") { }
}

/// <summary>yzc: 匹配操作计数器：所有匹配算法共享同一 MaxMatchingOperations 预算（规格 §3.8）。</summary>
public sealed class OperationCounter(long limit)
{
    public long Limit { get; } = limit;
    public long Used { get; private set; }

    // yzc: 每次"看一条边/一个列"计 1 次；越界即抛异常，由调用方降级，保证不越预算（ST-2）。
    public void Tick(long n = 1)
    {
        if (Used + n > Limit) { Used = Limit; throw new MatchingBudgetExceededException(); }
        Used += n;
    }
}

/// <summary>yzc: 第一级选行结果。</summary>
public sealed record RowSelectionResult(
    IReadOnlyList<int> SelectedRows,          // yzc: 按行键序（行下标升序）入选的行
    IReadOnlyDictionary<int, int> Matching,   // yzc: 一个饱和 SelectedRows 的匹配（行→列）
    bool SelectionComplete,                   // yzc: 是否完整扫描了所有行（未因预算截断）
    int? StoppedAtRow);                       // yzc: 预算截断时停在哪一行（便于记录范围）

/// <summary>
/// yzc: 第一级：横贯拟阵贪心。行下标即行键序（调用方须先按 优先级降序→OrderTimeUtc 升序→JobId 排好）。
///      S=∅；按序遍历行 r，若从 r 出发能找到增广路（即 S∪{r} 可饱和）则纳入。
///      结论：得到字典序最优基，|S| = 固定已知图的最大匹配数；无边行直接跳过、不占名额。
/// </summary>
public static class RowSelector
{
    public static RowSelectionResult Select(int rowCount, int colCount, IReadOnlyList<MatchEdge> edges, OperationCounter ops)
    {
        // yzc: 邻接表按列下标升序，保证增广路搜索顺序确定（同输入同输出，ST-5）。
        var adj = BuildAdjacency(rowCount, edges);
        var rowOfCol = new int[colCount];
        Array.Fill(rowOfCol, -1);
        var colOfRow = new int[rowCount];
        Array.Fill(colOfRow, -1);
        var selected = new List<int>();

        for (int r = 0; r < rowCount; r++)
        {
            if (adj[r].Count == 0) continue; // yzc: 无边行跳过，继续扫描后续行，避免头部堵塞
            // yzc: 增广失败时匹配不变（Try 只在找到路径时才沿路翻转），所以保留的始终是"已确认覆盖匹配"。
            var visited = new bool[colCount];
            bool ok;
            try
            {
                ok = TryAugment(r, adj, rowOfCol, colOfRow, visited, ops);
            }
            catch (MatchingBudgetExceededException)
            {
                // yzc: 预算截断：只交付已确认的匹配前缀，并记停止位置（规格 §3.8 降级第三条）。
                return new RowSelectionResult(selected, ToDict(colOfRow), false, r);
            }
            if (ok) selected.Add(r);
        }
        return new RowSelectionResult(selected, ToDict(colOfRow), true, null);
    }

    /// <summary>
    /// yzc: 交替可达行集合 H（规格 §3.5 扩 K 边界）：从未入选的有边行出发，沿"行→相邻列→该列当前匹配行"交替走到的全部行。
    ///      扩 K 时须对 H 内的行补试新车，而不是只给失败行补到空车（ST-11）。
    /// </summary>
    public static IReadOnlySet<int> AlternatingReachableRows(int rowCount, IReadOnlyList<MatchEdge> edges,
        IReadOnlyDictionary<int, int> matching, IEnumerable<int> failedRows)
    {
        var adj = BuildAdjacency(rowCount, edges);
        var rowOfCol = new Dictionary<int, int>();
        foreach (var (row, col) in matching) rowOfCol[col] = row;
        var seen = new HashSet<int>();
        var stack = new Stack<int>();
        foreach (var r in failedRows) if (seen.Add(r)) stack.Push(r);
        while (stack.Count > 0)
        {
            var r = stack.Pop();
            foreach (var e in adj[r])
                if (rowOfCol.TryGetValue(e.Col, out var r2) && seen.Add(r2)) stack.Push(r2);
        }
        return seen;
    }

    // yzc: 递归增广（Kuhn）；每看一条边计 1 次操作。
    private static bool TryAugment(int r, List<MatchEdge>[] adj, int[] rowOfCol, int[] colOfRow, bool[] visited, OperationCounter ops)
    {
        foreach (var e in adj[r])
        {
            ops.Tick();
            if (visited[e.Col]) continue;
            visited[e.Col] = true;
            if (rowOfCol[e.Col] < 0 || TryAugment(rowOfCol[e.Col], adj, rowOfCol, colOfRow, visited, ops))
            {
                rowOfCol[e.Col] = r;
                colOfRow[r] = e.Col;
                return true;
            }
        }
        return false;
    }

    internal static List<MatchEdge>[] BuildAdjacency(int rowCount, IReadOnlyList<MatchEdge> edges)
    {
        var adj = new List<MatchEdge>[rowCount];
        for (int i = 0; i < rowCount; i++) adj[i] = new List<MatchEdge>();
        foreach (var e in edges) adj[e.Row].Add(e);
        foreach (var l in adj) l.Sort((a, b) => a.Col.CompareTo(b.Col));
        return adj;
    }

    private static IReadOnlyDictionary<int, int> ToDict(int[] colOfRow)
    {
        var d = new SortedDictionary<int, int>();
        for (int r = 0; r < colOfRow.Length; r++) if (colOfRow[r] >= 0) d[r] = colOfRow[r];
        return d;
    }
}

/// <summary>yzc: 第二级结果。</summary>
public sealed record CostAssignmentResult(
    IReadOnlyDictionary<int, int> Assignment, // yzc: 行→列
    long TotalCost,
    bool CostOptimal,     // yzc: 在该已知图、该行集内达到最小 Σ
    bool TieCanonical);   // yzc: 是否完成"最小 Σ 后车号序列字典序最小"的平局规范化

/// <summary>
/// yzc: 第二级：覆盖全部选定行的矩形最小 Σ 代价指派（n=|S| ≤ m=车数）。
///      不可行/Unknown 不连边；矩阵实现用哨兵 M = checked(|S|·Cmax + 1) 表示无边，
///      第一级已保证存在全有限匹配，故返回结果若命中 M 即判不可行（不会静默选 M，ST-10）。
/// </summary>
public static class MinCostAssigner
{
    /// <param name="rows">选定行（第一级 S，按行键序）。</param>
    /// <param name="colOrder">列的规范顺序（按 RmsId 升序给出的列下标），用于平局规范化。</param>
    /// <param name="fallback">第一级已得到的覆盖匹配；优化器预算耗尽时原样保留（规格 §3.4 ④）。</param>
    public static CostAssignmentResult Solve(IReadOnlyList<int> rows, IReadOnlyList<int> colOrder,
        IReadOnlyList<MatchEdge> edges, IReadOnlyDictionary<int, int> fallback, OperationCounter ops)
    {
        int n = rows.Count;
        if (n == 0) return new CostAssignmentResult(new Dictionary<int, int>(), 0, true, true);

        // yzc: 只保留与 S 相关、列在 colOrder 中的边；压缩成 n×m 稠密矩阵（缺边 = 哨兵）。
        var rowIndex = new Dictionary<int, int>();
        for (int i = 0; i < n; i++) rowIndex[rows[i]] = i;
        var colIndex = new Dictionary<int, int>();
        for (int j = 0; j < colOrder.Count; j++) colIndex[colOrder[j]] = j;
        int m = colOrder.Count;

        long cmax = 0;
        foreach (var e in edges)
        {
            if (e.Cost < 0) throw new ArgumentException("yzc: 代价必须非负（规格 §3.3）");
            if (rowIndex.ContainsKey(e.Row) && colIndex.ContainsKey(e.Col)) cmax = Math.Max(cmax, e.Cost);
        }
        long sentinel = checked(n * cmax + 1);
        // yzc: 势与双变量上界约为 n·M 量级，先校验不溢出 long（规格 §3.5"校验双变量/势的溢出上界"）。
        _ = checked(sentinel * (n + 1) * 2);

        var a = new long[n, m];
        for (int i = 0; i < n; i++) for (int j = 0; j < m; j++) a[i, j] = sentinel;
        foreach (var e in edges)
            if (rowIndex.TryGetValue(e.Row, out var i) && colIndex.TryGetValue(e.Col, out var j))
                a[i, j] = Math.Min(a[i, j], e.Cost);

        int[] best;
        long bestCost;
        try
        {
            best = Hungarian(a, n, m, null, ops);
            bestCost = SumOrSentinel(a, best, sentinel);
        }
        catch (MatchingBudgetExceededException)
        {
            // yzc: 优化器预算耗尽 → 保留第一级覆盖匹配，标 CostOptimal=false；不退回"逐行最近车"（规格 §3.5 预算降级反例）。
            return new CostAssignmentResult(fallback, SumOf(edges, fallback), false, false);
        }
        if (bestCost < 0) throw new InvalidOperationException("yzc: 第二级命中哨兵 M —— 第一级未保证可饱和，属实现错误");

        // yzc: 平局规范化：最小 Σ 不变的前提下，按行键序逐行取能保持最优的最小车号（重复受限求解，上界 ≤ |S|·V+1 次）。
        //      预算耗尽 → 保留当前已求出的最优解（已含已定前缀，算法确定性保证同输入同输出），标 TieCanonical=false。
        var fixedCol = new int[n];
        Array.Fill(fixedCol, -1);
        bool canonical = true;
        try
        {
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < m; j++)
                {
                    if (a[i, j] >= sentinel) continue;
                    if (j == best[i]) { fixedCol[i] = j; break; } // yzc: 当前最优解在此行恰取最小可行车号之前的都已排除
                    fixedCol[i] = j;
                    var trial = Hungarian(a, n, m, fixedCol, ops);
                    var c = SumOrSentinel(a, trial, sentinel);
                    if (c == bestCost) { best = trial; break; }
                    fixedCol[i] = -1;
                }
                if (fixedCol[i] < 0) fixedCol[i] = best[i];
            }
        }
        catch (MatchingBudgetExceededException)
        {
            canonical = false;
        }

        var result = new SortedDictionary<int, int>();
        for (int i = 0; i < n; i++) result[rows[i]] = colOrder[best[i]];
        return new CostAssignmentResult(result, bestCost, true, canonical);
    }

    // yzc: 结果中任一行落在哨兵上 → 返回 -1（表示不是全有限匹配）。
    private static long SumOrSentinel(long[,] a, int[] asg, long sentinel)
    {
        long s = 0;
        for (int i = 0; i < asg.Length; i++)
        {
            if (asg[i] < 0 || a[i, asg[i]] >= sentinel) return -1;
            s = checked(s + a[i, asg[i]]);
        }
        return s;
    }

    private static long SumOf(IReadOnlyList<MatchEdge> edges, IReadOnlyDictionary<int, int> asg)
    {
        long s = 0;
        foreach (var (r, c) in asg)
        {
            long best = long.MaxValue;
            foreach (var e in edges) if (e.Row == r && e.Col == c) best = Math.Min(best, e.Cost);
            s = checked(s + best);
        }
        return s;
    }

    /// <summary>
    /// yzc: 矩形 Hungarian（最短增广路 + 势，n ≤ m），O(n²m)。fixedCol[i]≥0 表示第 i 行被固定到该列（其他行不得使用该列）。
    ///      固定通过把该行其他列、其他行该列抬成"禁用"实现，禁用值用 long.MaxValue/4 并在比较中单独处理。
    /// </summary>
    private static int[] Hungarian(long[,] src, int n, int m, int[]? fixedCol, OperationCounter ops)
    {
        const long Forbid = long.MaxValue / 4;
        long Cost(int i, int j)
        {
            if (fixedCol != null)
            {
                if (fixedCol[i] >= 0 && fixedCol[i] != j) return Forbid;
                for (int k = 0; k < n; k++) if (k != i && fixedCol[k] == j) return Forbid;
            }
            return src[i, j];
        }

        // yzc: 1-based 实现：u 行势、v 列势、p[j] 列 j 匹配的行、way 回溯。
        var u = new long[n + 1];
        var v = new long[m + 1];
        var p = new int[m + 1];
        var way = new int[m + 1];
        for (int i = 1; i <= n; i++)
        {
            p[0] = i;
            int j0 = 0;
            var minv = new long[m + 1];
            Array.Fill(minv, long.MaxValue);
            var used = new bool[m + 1];
            do
            {
                used[j0] = true;
                int i0 = p[j0], j1 = 0;
                long delta = long.MaxValue;
                for (int j = 1; j <= m; j++)
                {
                    ops.Tick();
                    if (used[j]) continue;
                    long c = Cost(i0 - 1, j - 1);
                    long cur = c >= Forbid ? Forbid : checked(c - u[i0] - v[j]);
                    if (cur < minv[j]) { minv[j] = cur; way[j] = j0; }
                    if (minv[j] < delta) { delta = minv[j]; j1 = j; }
                }
                if (delta >= Forbid) return Enumerable.Repeat(-1, n).ToArray(); // yzc: 受限后无可行完美覆盖
                for (int j = 0; j <= m; j++)
                {
                    if (used[j]) { u[p[j]] = checked(u[p[j]] + delta); v[j] = checked(v[j] - delta); }
                    else if (minv[j] != long.MaxValue && minv[j] < Forbid) minv[j] = checked(minv[j] - delta);
                }
                j0 = j1;
            } while (p[j0] != 0);
            do { int j1 = way[j0]; p[j0] = p[j1]; j0 = j1; } while (j0 != 0);
        }
        var ans = new int[n];
        Array.Fill(ans, -1);
        for (int j = 1; j <= m; j++) if (p[j] != 0) ans[p[j] - 1] = j - 1;
        return ans;
    }
}
