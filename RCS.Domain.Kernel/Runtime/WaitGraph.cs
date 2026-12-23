using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/LivenessPolicy.cs（693e0a4），只留等待图；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


/// <summary>等待图节点：一台在等的车。Blockers = 全部阻塞车；AnyOf = true 表示任一阻塞车离开即可前进（区域满额），false 表示要全部让开</summary>
public sealed record WaitNode(int RmsId, IReadOnlyList<int> Blockers, bool AnyOf);

/// <summary>等待图分析结果：Deadlocked = 永远走不动的车（含受牵连的）；Cycles = 其中连成圈的（每圈车号从小到大）</summary>
public sealed record WaitGraphAnalysis(IReadOnlySet<int> Deadlocked, IReadOnlyList<IReadOnlyList<int>> Cycles);

/// <summary>yzc: 【章节9.1-Shk-死锁与活性】与 / 或等待图：图约简求死锁集合，再在死锁集合上求强连通分量。纯函数</summary>
public static class WaitGraph {
    /// <summary>yzc: 区域满额 = "任一"（任一计入车离开即可进），其余原因 = "全部"</summary>
    public static bool IsAnyOf(WaitReason r) => r == WaitReason.ZoneFull;

    /// <summary>
    /// yzc: 【章节9.1-Shk-死锁与活性】图约简求死锁集合。不在等的车（被引用但不是节点）视为"能前进"；Blockers 为空的节点也视为能前进。
    /// yzc: 反复把"能前进"的节点并入 free：AnyOf 节点任一阻塞车 ∈ free；"全部"节点全部阻塞车 ∈ free；不动点后 Deadlocked = 节点 − free。
    /// yzc: 再在 Deadlocked 子图（只保留指向 Deadlocked 成员的边）上用 Tarjan 求强连通分量，规模 ≥ 2 或有自环的分量即一个环。
    /// yzc: 对每车单出边（每个节点只有一个阻塞车）的图，这与"找有向环"的结果完全一致（死锁集合里的环 = 原图的环，受牵连的车在死锁集合但不在环上）。
    /// yzc: 同一 RmsId 的多个节点按阻塞车并集合并（AnyOf 取第一个）
    /// </summary>
    public static WaitGraphAnalysis Analyze(IReadOnlyCollection<WaitNode> nodes) {
        var merged = new Dictionary<int, (List<int> Blockers, bool AnyOf)>();
        foreach (var n in nodes) {
            if (!merged.TryGetValue(n.RmsId, out var m)) merged[n.RmsId] = m = (new List<int>(), n.AnyOf);
            foreach (var b in n.Blockers) if (!m.Blockers.Contains(b)) m.Blockers.Add(b);
        }
        var free = new HashSet<int>();
        foreach (var kv in merged) foreach (var b in kv.Value.Blockers) if (!merged.ContainsKey(b)) free.Add(b);
        foreach (var kv in merged) if (kv.Value.Blockers.Count == 0) free.Add(kv.Key);
        bool changed = true;
        while (changed) {
            changed = false;
            foreach (var kv in merged) {
                if (free.Contains(kv.Key)) continue;
                var (bl, anyOf) = kv.Value;
                bool ok = anyOf ? bl.Any(free.Contains) : bl.All(free.Contains);
                if (ok) { free.Add(kv.Key); changed = true; }
            }
        }
        var dead = merged.Keys.Where(k => !free.Contains(k)).ToHashSet();

        // 死锁子图上的 Tarjan（节点按升序遍历，确定性）
        var adj = dead.ToDictionary(d => d, d => merged[d].Blockers.Where(dead.Contains).OrderBy(x => x).ToList());
        int index = 0;
        var idx = new Dictionary<int, int>(); var low = new Dictionary<int, int>();
        var onStack = new HashSet<int>(); var stack = new Stack<int>();
        var cycles = new List<IReadOnlyList<int>>();
        void Strong(int v) {
            idx[v] = low[v] = index++;
            stack.Push(v); onStack.Add(v);
            foreach (var w in adj[v]) {
                if (!idx.ContainsKey(w)) { Strong(w); low[v] = Math.Min(low[v], low[w]); }
                else if (onStack.Contains(w)) low[v] = Math.Min(low[v], idx[w]);
            }
            if (low[v] != idx[v]) return;
            var comp = new List<int>(); int x;
            do { x = stack.Pop(); onStack.Remove(x); comp.Add(x); } while (x != v);
            if (comp.Count > 1 || adj[v].Contains(v)) { comp.Sort(); cycles.Add(comp); }
        }
        foreach (var v in dead.OrderBy(x => x)) if (!idx.ContainsKey(v)) Strong(v);
        return new WaitGraphAnalysis(dead, cycles);
    }
}
