using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/LivenessPolicy.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节9.1-Shk-死锁与活性】§9 活性策略的纯函数模块（L9 解耦）：等待图分析、挂起超时阈值、阻塞方异常判定、重规划间隔闸门、牺牲车排序、环登记簿。
// yzc: 全部无副作用，只吃输入记录，不引用 SiteRuntime / VehicleRuntime，可脱离规划器单测。SiteRuntime.Liveness.cs 只做编排（收集输入 → 调这里 → 执行动作）

/// <summary>
/// yzc: 【章节9.1-Shk-死锁与活性】等待图节点：一台在等的车。Blockers = 全部阻塞车；AnyOf = true 表示"任一阻塞车离开即可前进"（区域满额），
/// yzc: false 表示"要全部阻塞车都让开才能前进"（巷道方向、设施、他车占用、顺序让行）
/// </summary>
public sealed record WaitNode(int RmsId, IReadOnlyList<int> Blockers, bool AnyOf, int Step, WaitReason Reason);

/// <summary>yzc: 【章节9.1-Shk-死锁与活性】一个等待环（死锁集合上的强连通分量）：Members 升序，Fingerprint = "C:" + 升序逗号拼接</summary>
public sealed record WaitCycle(IReadOnlyList<int> Members, string Fingerprint);

/// <summary>yzc: 【章节9.1-Shk-死锁与活性】等待图分析结果：Deadlocked = 永远走不动的车（含受牵连的）；Cycles = 其中的环（处置单位），按指纹排序</summary>
public sealed record WaitGraphAnalysis(IReadOnlySet<int> Deadlocked, IReadOnlyList<WaitCycle> Cycles);

/// <summary>yzc: 【章节9.1-Shk-死锁与活性】与 / 或等待图：图约简求死锁集合，再在死锁集合上求强连通分量。内核与策略模块 DeadlockSupervisor 共用（单一真源）</summary>
public static class WaitGraph {
    /// <summary>yzc: 区域满额 = "任一"（任一计入车离开即可进），其余原因 = "全部"</summary>
    public static bool IsAnyOf(WaitReason r) => r == WaitReason.ZoneFull;

    /// <summary>yzc: 环指纹："C:" + 成员升序逗号拼接（与策略模块原格式一致）</summary>
    public static string Fingerprint(IEnumerable<int> members) => "C:" + string.Join(",", members.OrderBy(x => x));

    /// <summary>yzc: 快照边 → 节点：按 From 分组合并阻塞车（去重保序），AnyOf 由第一条边的原因派生，Step / Reason 取第一条</summary>
    public static IReadOnlyList<WaitNode> FromEdges(IEnumerable<WaitEdgeView> edges) {
        var order = new List<int>();
        var groups = new Dictionary<int, List<WaitEdgeView>>();
        foreach (var e in edges) {
            if (!groups.TryGetValue(e.FromRmsId, out var l)) { groups[e.FromRmsId] = l = new(); order.Add(e.FromRmsId); }
            l.Add(e);
        }
        return order.Select(id => {
            var l = groups[id];
            return new WaitNode(id, l.Select(e => e.ToRmsId).Distinct().ToList(), IsAnyOf(l[0].Reason), l[0].Step, l[0].Reason);
        }).ToList();
    }

    /// <summary>
    /// yzc: 【章节9.1-Shk-死锁与活性】图约简求死锁集合。不在等的车（被引用但不是节点）视为"能前进"；Blockers 为空的节点也视为能前进。
    /// yzc: 反复把"能前进"的节点并入 free：AnyOf 节点任一阻塞车 ∈ free；"全部"节点全部阻塞车 ∈ free；不动点后 Deadlocked = 节点 − free。
    /// yzc: 再在 Deadlocked 子图（只保留指向 Deadlocked 成员的边）上用 Tarjan 求强连通分量，规模 ≥ 2 或有自环的分量即一个环。
    /// yzc: 对每车单出边（每个节点只有一个阻塞车）的图，这与"找有向环"的结果完全一致（死锁集合里的环 = 原图的环，受牵连的车在死锁集合但不在环上）。
    /// yzc: 同一 RmsId 的多个节点按阻塞车并集合并（AnyOf / Step / Reason 取第一个）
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
        var cycles = new List<WaitCycle>();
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
            if (comp.Count > 1 || adj[v].Contains(v)) { comp.Sort(); cycles.Add(new WaitCycle(comp, Fingerprint(comp))); }
        }
        foreach (var v in dead.OrderBy(x => x)) if (!idx.ContainsKey(v)) Strong(v);
        cycles.Sort((a, b) => string.CompareOrdinal(a.Fingerprint, b.Fingerprint));
        return new WaitGraphAnalysis(dead, cycles);
    }
}

/// <summary>yzc: 【章节9.2-Shk-死锁与活性】阻塞方状态摘要（纯数据）：由编排层从车辆运行态收集，"阻塞方异常"统一由 LivenessRules.IsAbnormal 判定（L4）</summary>
public readonly record struct BlockerStatus(bool Frozen, bool Closing, bool CancelRequested, bool HasRoute, bool PendingLinger, bool FinishLinger, bool HoldTimedOut);

/// <summary>yzc: 【章节9.2-Shk-死锁与活性】活性规则（纯函数）</summary>
public static class LivenessRules {
    /// <summary>
    /// yzc: 挂起超时阈值：有阻塞车 → max(下限, ceil(max(1, est) × 系数))；无阻塞车（est == null）= 固定超时（#30）
    /// </summary>
    // yzc: 【章节9.2】口径：阻塞方不在作业中由调用方传 est = 0（落到 #35 下限），只有没有阻塞车（人工隔离格等）才传 null 用 #30
    public static int HoldTimeoutTicks(int? blockerRemainingTicks, double factor, int floorTicks, int fixedTimeoutTicks) =>
        blockerRemainingTicks is int est ? Math.Max(floorTicks, (int)Math.Ceiling(Math.Max(1, est) * factor)) : fixedTimeoutTicks;

    /// <summary>yzc: 阻塞方异常：冻结 / 收尾中 / 已请求取消 / 无活跃路线 / 待重评估滞留 / 完成滞留 / 自己也挂起超时，任一成立</summary>
    public static bool IsAbnormal(BlockerStatus s) =>
        s.Frozen || s.Closing || s.CancelRequested || !s.HasRoute || s.PendingLinger || s.FinishLinger || s.HoldTimedOut;

    /// <summary>
    /// yzc: 是否应绕行：null 元素 = 没有阻塞车（隔离格等）视为异常；空列表 → true；
    /// yzc: "全部"边（要全部阻塞方让开）：任一异常即应绕行；"任一"边（区域满额）：全部异常才应绕行
    /// </summary>
    public static bool ShouldDetour(IReadOnlyList<BlockerStatus?> blockers, bool anyOf) {
        if (blockers.Count == 0) return true;
        bool Abn(BlockerStatus? s) => s is not { } v || IsAbnormal(v);
        return anyOf ? blockers.All(Abn) : blockers.Any(Abn);
    }

    /// <summary>yzc: 重规划间隔闸门（附录 #19③）：死锁解除不受限（由环登记簿节流），其余要求距上次重规划 ≥ 最小间隔</summary>
    // yzc: 【章节9.2】原名 ReplanAllowed，改名为文档同名的纯函数闸门 ReplanGate(当前拍, 上次重规划拍, 下限 #19③, 是否死锁解除)；挂起超时绕行、晚点重排、死锁解除共用
    public static bool ReplanGate(int now, int lastReplanTick, int minIntervalTicks, bool cycleResolution) =>
        cycleResolution || now - lastReplanTick >= minIntervalTicks;
}

/// <summary>
/// yzc: 【章节9.2】重规划尝试结果：区分"闸门拒绝（间隔太短，没真正规划）"与"真正规划失败（绕不开）"。
/// yzc: 挂起超时绕行据此决定：Gated → 不告警、不重置挂起计时、不写 HoldTimeoutStuck 审计，下拍再判；Failed → 绕不开继续等并告警
/// </summary>
public enum ReplanOutcome {
    /// <summary>yzc: 【章节9.2】重规划（或临时退让）已下发</summary>
    Replanned,
    /// <summary>yzc: 【章节9.2】被 ReplanGate 拒绝：距上次重规划不足下限 #19③，本次没有规划，不算"绕不开"</summary>
    Gated,
    /// <summary>yzc: 【章节9.2】不合格（无路线 / 冻结 / 收尾 / 缺作业 / 预算耗尽等）或规划 / 提交失败：真正"绕不开"</summary>
    Failed,
}

/// <summary>yzc: 【章节9.3-Shk-死锁与活性】牺牲车候选：Ineligible = 不合格原因（null = 合格），进审计，现场能看出为什么这台没试；Burden = 退让负担（EvasionService.BurdenOf，没算的填 0）</summary>
public readonly record struct VictimCandidate(int RmsId, OrderKey Key, string? Ineligible, double Burden = 0);

/// <summary>yzc: 【章节9.3-Shk-死锁与活性】牺牲车选择（纯函数）</summary>
public static class VictimSelection {
    /// <summary>退让负担小的在前；相同时按统一优先序从低到高（下单晚的、车号大的先退）。资格由调用方按 Ineligible 过滤</summary>
    public static IReadOnlyList<VictimCandidate> Order(IEnumerable<VictimCandidate> members) =>
        members.OrderBy(m => m.Burden).ThenByDescending(m => m.Key).ToList();
}

/// <summary>
/// yzc: 【章节9.2-Shk-死锁与活性】环登记簿（L3）：按成员指纹记首见拍 / 尝试次数 / 下次可试拍 / 是否已升级。观测 / 节流数据，不落库
/// （重启后从零计，只会更晚触发处置，不影响安全）。同一环按重试间隔重试，首见只告警一次，首次全员失败才升级 Critical，环消失即删
/// </summary>
public sealed class CycleRegistry {
    public sealed class Entry { public required WaitCycle Cycle; public int FirstSeenTick; public int Attempts; public int NextAttemptTick; public bool Escalated; }
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>yzc: 本轮判环：返回每个环的登记项与 (是否新环, 本拍是否该尝试 = now ≥ NextAttemptTick)；本轮不再出现的旧环删除</summary>
    public IReadOnlyList<(Entry Entry, bool IsNew, bool ShouldAttempt)> Begin(IReadOnlyList<WaitCycle> cycles, int now) {
        var seen = cycles.Select(c => c.Fingerprint).ToHashSet(StringComparer.Ordinal);
        foreach (var k in _entries.Keys.Where(k => !seen.Contains(k)).ToList()) _entries.Remove(k);
        var result = new List<(Entry, bool, bool)>();
        foreach (var c in cycles) {
            bool isNew = !_entries.TryGetValue(c.Fingerprint, out var e);
            if (isNew) _entries[c.Fingerprint] = e = new Entry { Cycle = c, FirstSeenTick = now, NextAttemptTick = now };
            result.Add((e!, isNew, now >= e!.NextAttemptTick));
        }
        return result;
    }

    /// <summary>yzc: 一轮尝试全员失败：Attempts++，NextAttemptTick = now + retryTicks；返回是否首次升级</summary>
    public bool OnFailed(Entry e, int now, int retryTicks) {
        e.Attempts++; e.NextAttemptTick = now + retryTicks;
        if (e.Escalated) return false;
        e.Escalated = true; return true;
    }

    /// <summary>yzc: 环已解除：删除登记</summary>
    public void OnResolved(string fingerprint) => _entries.Remove(fingerprint);

    public IReadOnlyCollection<Entry> Entries => _entries.Values;

    /// <summary>yzc: 场地重置 / 恢复重建时清空</summary>
    public void Clear() => _entries.Clear();
}
