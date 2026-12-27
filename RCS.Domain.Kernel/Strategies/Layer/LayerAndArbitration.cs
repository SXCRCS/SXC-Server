using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
namespace Kean.Domain.Kernel.Strategies;

// 自动调车 + 跨策略仲裁（每车一个活动意图，固定裁决顺序）。

// 自动调车（层均衡）：能派的任务由派车直接叫车（可跨层），不用等这里；这里只管两种情况：
// 某层有任务但现在还不能派（起终点被占、前置没满足），先放车过去等着；保留层没车了，补 1 台。
// 不按历史来单预先调车：仿真（tests/LayerStrategy.Tests）里那样只增加乘梯次数，等待时间没有变短。
// 纯决策：只读快照 + 内存记忆，给出让哪几台车去哪一层的哪个停车格；建作业、认领、提交、到位收尾由 DispatchCoordinator 完成。

/// <summary>自动调车建议：RmsId 这台车从 FromLayer 调到 ToLayer，终点 = 目标层的一个停车格（Goal）</summary>
public sealed record LayerRebalanceAdvice(int RmsId, int FromLayer, int ToLayer, PoseGoal Goal, string Reason);

/// <summary>一次评估的结果：Advices 为空 = 本轮不调车；Warnings = 需要告警的配置问题（同一问题只出一次）</summary>
public sealed record LayerRebalanceResult(IReadOnlyList<LayerRebalanceAdvice> Advices, IReadOnlyList<string> Warnings);

/// <summary>自动调车的内存记忆（由执行器持有、策略读写），重启后重新计</summary>
public sealed class LayerRebalanceMemory
{
    internal readonly Dictionary<int, DateTime> ShortSince = new();                 // 层 → 从何时起连续缺车
    internal readonly Dictionary<int, (int Layer, DateTime Since)> OnLayer = new(); // 车 → 所在层、何时到的
    internal readonly Dictionary<int, DateTime> AdvisedAt = new();                  // 车 → 上次被调的时间（提交失败时不马上再挑同一台）
    internal readonly HashSet<string> Warned = new(StringComparer.Ordinal);
}

public interface ILayerRebalancePolicy
{
    /// <summary>inFlight = 正在途中的自动调车数</summary>
    LayerRebalanceResult Advise(StrategySnapshot snap, LayerRebalanceMemory memory, int inFlight);
}

/// <summary>
/// 默认自动调车策略：缺车的层（和派车同一条账，见 LayerShortage）从让得起的层调一台空闲车过来，每台车摊的单最多的层先挑。
/// 保留层（用户 2026-12-26 定）：只剩 1 台时不调走；没车时必须补 1 台，不算让不让得起：先从没单的层调，没有就从有 2 台以上车的层里挑摊单最少的，只剩 1 台又有单的层不动。
/// 防止来回跑：缺车要连续满 DebounceSeconds；车到一层后至少停 MinStaySeconds；同时在途不超过 MaxConcurrentMoves 台。
/// </summary>
public sealed class DefaultLayerRebalancePolicy(StrategyConfig config, SiteMap map) : ILayerRebalancePolicy
{
    public LayerRebalanceResult Advise(StrategySnapshot snap, LayerRebalanceMemory memory, int inFlight)
    {
        var c = config.Layer;
        var warnings = new List<string>();
        void Warn(string key, string msg) { if (memory.Warned.Add(key)) warnings.Add(msg); }
        LayerRebalanceResult None() => new(Array.Empty<LayerRebalanceAdvice>(), warnings);

        if (!c.LayerRebalanceEnabled) return None();
        var layers = map.Layers is { Count: > 0 } ls ? ls.OrderBy(l => l).ToList() : new List<int> { map.Layer };
        if (layers.Count < 2) return None();
        var now = snap.NowUtc;
        foreach (var v in snap.Vehicles)   // 各车何时到本层；第一次见到的车按早就在这一层算
            if (!memory.OnLayer.TryGetValue(v.RmsId, out var on)) memory.OnLayer[v.RmsId] = (v.Pose.Layer, DateTime.MinValue);
            else if (on.Layer != v.Pose.Layer) memory.OnLayer[v.RmsId] = (v.Pose.Layer, now);
        if (c.AllowChangeLayerSoc is not double minSoc)
        {
            Warn("params", "自动调车停用：旧字典\"允许换层电量\"没有有效值，请先配置");
            return None();
        }

        // ---------- 每层任务数、可用车 ----------
        var orders = LayerCapacity.Orders(snap);
        var demand = layers.ToDictionary(l => l, l => orders.GetValueOrDefault(l));

        double? SocOf(StrategyVehicle v) => EnergyEstimator.Of(v, snap, config.Charging).SocPercent;
        var usable = snap.Vehicles.Where(v => DispatchEligibility.CanWork(v, SocOf(v), config.Charging)).ToList();
        var have = layers.ToDictionary(l => l, l => usable.Count(v => DispatchEligibility.FinalLayer(v) == l));   // 在途的算到要去的层

        // ---------- 缺车的层；连续满 DebounceSeconds 才调，中途不缺了就清掉重新计 ----------
        var capacity = new LayerCapacity(snap, c);
        // 还能进几台；没单独设上限的层，自动调车以 MaxVehiclesPerLayer 为限
        int Room(int l) => c.MaxVehicles?.ContainsKey(l) == true ? capacity.Room(l) : Math.Max(0, c.MaxVehiclesPerLayer - capacity.Count(l));
        var refill = layers.Where(l => c.Reserved(l) && !DispatchEligibility.Staffed(snap, l, config.Charging)).ToHashSet();   // 没车的保留层
        var lacking = layers.Where(l => Room(l) > 0 && (LayerShortage.Short(demand[l], have[l]) || refill.Contains(l))).ToList();
        foreach (int l in memory.ShortSince.Keys.Where(l => !lacking.Contains(l)).ToList()) memory.ShortSince.Remove(l);
        foreach (int l in lacking) memory.ShortSince.TryAdd(l, now);

        // ---------- 选车：没车的保留层先补，再是每台车摊的单最多的层；从让得起的层里挑最近的（乘梯时间按层数算），再看哪一层闲、电量；补保留层先看哪一层闲 ----------
        bool Gives(int from, int to) => from != to && !(c.Reserved(from) && have[from] <= 1)
            && (refill.Contains(to) ? demand[from] == 0 || have[from] >= 2 : LayerShortage.Gives(demand[from], have[from], demand[to], have[to]));
        double Load(StrategyVehicle v) => (double)demand[v.Pose.Layer] / have[v.Pose.Layer];
        var advices = new List<LayerRebalanceAdvice>();
        foreach (int to in lacking.OrderByDescending(refill.Contains).ThenByDescending(l => (double)demand[l] / (have[l] + 1)).ThenBy(l => l))
        {
            if (inFlight + advices.Count >= c.MaxConcurrentMoves) break;
            if ((now - memory.ShortSince[to]).TotalSeconds < c.DebounceSeconds) continue;
            var v = usable.Where(v => DispatchEligibility.IsCandidate(v) && v.Context.Load == LoadState.Empty && Gives(v.Pose.Layer, to)
                    && advices.All(a => a.RmsId != v.RmsId) && SocOf(v) > minSoc
                    && (now - memory.OnLayer[v.RmsId].Since).TotalSeconds >= c.MinStaySeconds
                    && (!memory.AdvisedAt.TryGetValue(v.RmsId, out var t) || (now - t).TotalSeconds >= c.MinStaySeconds)
                    && (v.Capability.ReachableLayers is not { } rl || rl.Contains(to)))
                .OrderBy(v => refill.Contains(to) ? Load(v) : 0).ThenBy(v => Math.Abs(v.Pose.Layer - to)).ThenBy(Load).ThenByDescending(v => SocOf(v)).ThenBy(v => v.RmsId).FirstOrDefault();
            if (v is null) continue;
            if (!LayerParking.Configured(c, to))
            {
                Warn($"park:{to}", $"第 {to} 层没有可用的自由避让点（字典\"X层自由避让点\"没配或格码不在地图上），不向该层调车");
                continue;
            }
            if (LayerParking.Pick(snap, map, c, to) is not { } goal) continue;
            advices.Add(new LayerRebalanceAdvice(v.RmsId, v.Pose.Layer, to, goal,
                $"第 {to} 层{(refill.Contains(to) ? "是保留层、没有车" : "缺车")}（任务 {demand[to]} 个、现有 {have[to]} 台），第 {v.Pose.Layer} 层让得起（任务 {demand[v.Pose.Layer]} 个、现有 {have[v.Pose.Layer]} 台）"));
            have[v.Pose.Layer]--; have[to]++;
            memory.AdvisedAt[v.RmsId] = now;
            memory.ShortSince.Remove(to);   // 这一层下一台重新计时
        }
        return new LayerRebalanceResult(advices, warnings);
    }

}

/// <summary>
/// 层的停车格选点（层均衡与人工按层移车 MoveToLayer 共用）：
/// 该层自由避让点（字典"X层自由避让点"）里没被占（占用投影窗还没结束）、没被隔离、不是充电 / 禁停格的，离本层提升机格最近（曼哈顿距离）的一个；同距离取格号小的。
/// </summary>
public static class LayerParking
{
    /// <summary>该层是否配了自由避让点（没配时层均衡告警、人工按层移车拒绝）</summary>
    public static bool Configured(LayerConfig c, int layer) =>
        c.FreeParkingCells is { } all && all.TryGetValue(layer, out var cells) && cells.Count > 0;

    /// <summary>选该层的停车格；没配避让点或全部不可用时返回 null</summary>
    public static PoseGoal? Pick(StrategySnapshot snap, SiteMap map, LayerConfig c, int layer)
    {
        if (c.FreeParkingCells is not { } all || !all.TryGetValue(layer, out var cells) || cells.Count == 0) return null;
        var blocked = snap.BlockedCells.ToHashSet();
        var busy = snap.Occupancy.Where(o => o.Layer == layer && o.To > snap.NowTick).Select(o => o.CellIdx).ToHashSet();
        var liftCells = map.LiftCells().Where(cell => map.LayerOf(cell) == layer).Select(cell => map.Cells[cell]).ToList();
        int Dist(int cell) => liftCells.Count == 0 ? 0 : liftCells.Min(lc => Math.Abs(lc.X - map.Cells[cell].X) + Math.Abs(lc.Y - map.Cells[cell].Y));
        var pick = cells.Where(cell => !blocked.Contains(cell) && !busy.Contains(cell)
                && map.Cells[cell] is { Type: not CellType.Charger, NoStop: false })
            .OrderBy(cell => Dist(cell)).ThenBy(cell => cell).Cast<int?>().FirstOrDefault();
        return pick is int g ? new PoseGoal(layer, g) : null;
    }
}

/// <summary>意图来源，数值越小优先级越高（人工授权 > 内核活性 > MustCharge > 普通作业 > ShouldCharge > 空闲移位 > 层平衡）。</summary>
public enum IntentSource { ManualAuthorized = 0, KernelLiveness = 1, MustCharge = 2, Job = 3, ShouldCharge = 4, IdleRelocation = 5, LayerRebalance = 6 }

public sealed record IntentCandidate(int RmsId, IntentSource Source, string Key);

public static class IntentArbiter
{
    /// <summary>
    /// 集中裁决：每车最多一个意图；已有活动意图（作业库认领 / 内核退让续程 / 充电中 / 载货 / 人工接管）的车不参与，
    ///      优先序只在"有资格的意图之间"裁决，不授权覆盖正在载货/充电/提升机动作（首版不抢占任何活动认领）。
    ///      同一作业 Key 只能给一辆车（充电桩的"1 台 + 有界排队"容量已由充电策略分配，这里不再按桩去重）。同输入同输出。
    /// </summary>
    public static IReadOnlyList<IntentCandidate> Arbitrate(IEnumerable<IntentCandidate> candidates, IReadOnlySet<int> vehiclesWithActiveIntent)
    {
        var usedVehicles = new HashSet<int>(vehiclesWithActiveIntent);
        var usedKeys = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<IntentCandidate>();
        foreach (var c in candidates.OrderBy(c => c.Source).ThenBy(c => c.RmsId).ThenBy(c => c.Key, StringComparer.Ordinal))
        {
            if (usedVehicles.Contains(c.RmsId) || (c.Source == IntentSource.Job && usedKeys.Contains(c.Key))) continue;
            usedVehicles.Add(c.RmsId);
            if (c.Source == IntentSource.Job) usedKeys.Add(c.Key);
            result.Add(c);
        }
        return result;
    }
}
