using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Layer/LayerAndArbitration.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Strategies;

// yzc: 策略规格 §5.3 换层策略（首版只出偏好，不出动作）+ §8 跨策略仲裁（每车一个活动意图，固定裁决顺序）。

/// <summary>yzc: 换层偏好：AllowChangeLayer=false 是展开硬过滤；true 时偏好只进 TotalCost，绝不进 TotalDuration。</summary>
public sealed record LayerPreference(bool AllowChangeLayer, long CrossLayerPenaltyTicks, IReadOnlyDictionary<int, IReadOnlyList<int>> PreferredLayers);

public sealed class DefaultLayerChangePolicy(StrategyConfig config) : ILayerChangePolicy
{
    public LayerPreference Preference(StrategySnapshot snap)
    {
        var layers = snap.Vehicles.Select(v => v.Pose.Layer).Distinct().OrderBy(x => x).ToList();
        var pref = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var v in snap.Vehicles.OrderBy(v => v.RmsId))
        {
            // yzc: 当前层优先；不允许换层时只给当前层（另期 LayerRebalanceAdvice 才提出层平衡动作）
            var list = new List<int> { v.Pose.Layer };
            if (config.Layer.AllowChangeLayer) list.AddRange(layers.Where(l => l != v.Pose.Layer));
            pref[v.RmsId] = list;
        }
        return new LayerPreference(config.Layer.AllowChangeLayer, config.Layer.CrossLayerPreferencePenalty, pref);
    }
}

// 自动调车（层均衡）：能派的任务由派车直接叫车（可跨层），不用等这里；这里只管两种情况：
// 某层有任务但现在还不能派（起终点被占、前置没满足），先放车过去等着；保留车层没车了，补 1 台。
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
/// 默认自动调车策略：先按各层未完成的任务数把全部可用车分一遍（应有几台），再让多车层的空闲车去缺车层。
///   分车 = 保留车层先各 1 台；其余一台一台分，每次给"任务数 ÷（已分台数 + 1）"最大的层，一层的车不多于任务数，直到车分完。
///          多层同时缺车时由此按任务数分，不会都涌向一层；车比层少时，任务少的层分不到车，等派车跨层叫车。
/// 防止来回跑：缺车要连续满 DebounceSeconds；车到一层后至少停 MinStaySeconds；本层原有的车分车时按 1.5 倍任务数算，别层明显更忙才调走；
///            同时在途不超过 MaxConcurrentMoves 台。
/// </summary>
public sealed class DefaultLayerRebalancePolicy(StrategyConfig config, SiteMap map) : ILayerRebalancePolicy
{
    private const double KeepFactor = 1.5;   // 本层原有的车分车时任务数按几倍算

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
        var demand = layers.ToDictionary(l => l, _ => 0);
        foreach (var j in snap.Jobs.Where(j => j.Status is JobStatus.New or JobStatus.Claimed or JobStatus.Queued or JobStatus.Dispatched or JobStatus.PickedUp))
        {
            int at = j.Segment == 2 || j.Status == JobStatus.PickedUp ? j.Dropoff.Layer : j.Pickup.Layer;
            if (demand.ContainsKey(at)) demand[at]++;
        }

        double? SocOf(StrategyVehicle v) => EnergyEstimator.Of(v, snap, config.Charging).SocPercent;
        // 可用车：在线、没故障、不在充电（闲充可叫走的不算在充电）、电量够接单；在途的算到要去的层
        bool Usable(StrategyVehicle v) => v.State is VehicleState.Idle or VehicleState.Working && v.ActivePurpose != DispatchPurpose.Charging
            && (v.Blocks & (VehicleBlock.ManualRequired | VehicleBlock.Frozen | VehicleBlock.DispatchUnknown)) == 0
            && (!config.Charging.Enabled || SocOf(v) >= config.Charging.ChargeThreshold);
        static int FinalLayer(StrategyVehicle v) => v.HeadingLayers is { Count: > 0 } h ? h[^1] : v.Pose.Layer;
        var usable = snap.Vehicles.Where(Usable).ToList();
        var have = layers.ToDictionary(l => l, l => usable.Count(v => FinalLayer(v) == l));

        // ---------- 分车：每层应有几台 ----------
        var capacity = new LayerCapacity(snap, c);
        // 已有的 + 还能进的；没单独设上限的层，自动调车以 MaxVehiclesPerLayer 为限
        var most = layers.ToDictionary(l => l, l => have[l] + (c.MaxVehicles?.ContainsKey(l) == true ? capacity.Room(l) : Math.Max(0, c.MaxVehiclesPerLayer - capacity.Count(l))));
        var plan = layers.ToDictionary(l => l, _ => 0);
        int left = have.Values.Sum();
        foreach (int l in c.EffectiveReservedLayers.Where(l => plan.ContainsKey(l) && most[l] > 0).Distinct().Take(left).ToList()) { plan[l] = 1; left--; }
        for (; left > 0; left--)
        {
            int best = layers.Where(l => plan[l] < most[l] && demand[l] > plan[l])
                .OrderByDescending(l => (double)demand[l] / (plan[l] + 1) * (plan[l] < have[l] ? KeepFactor : 1)).ThenBy(l => l).FirstOrDefault(int.MinValue);
            if (best == int.MinValue) break;
            plan[best]++;
        }

        // ---------- 缺车层防抖：连续满 DebounceSeconds 才调，中途不缺了就清掉重新计 ----------
        var lacking = layers.Where(l => plan[l] > have[l]).ToList();
        foreach (int l in memory.ShortSince.Keys.Where(l => !lacking.Contains(l)).ToList()) memory.ShortSince.Remove(l);
        foreach (int l in lacking) memory.ShortSince.TryAdd(l, now);

        // ---------- 选车：任务最多的缺车层先挑；从有多余车的层里挑最近的（乘梯时间按层数算），再看多余台数、电量 ----------
        var spare = layers.ToDictionary(l => l, l => have[l] - plan[l]);
        var advices = new List<LayerRebalanceAdvice>();
        foreach (int to in lacking.OrderByDescending(l => (double)demand[l] / (have[l] + 1)).ThenBy(l => l))
        {
            if (inFlight + advices.Count >= c.MaxConcurrentMoves) break;
            if ((now - memory.ShortSince[to]).TotalSeconds < c.DebounceSeconds) continue;
            var v = usable.Where(v => DispatchEligibility.IsCandidate(v) && v.Context.Load == LoadState.Empty && spare.GetValueOrDefault(v.Pose.Layer) > 0
                    && advices.All(a => a.RmsId != v.RmsId) && SocOf(v) > minSoc
                    && (now - memory.OnLayer[v.RmsId].Since).TotalSeconds >= c.MinStaySeconds
                    && (!memory.AdvisedAt.TryGetValue(v.RmsId, out var t) || (now - t).TotalSeconds >= c.MinStaySeconds)
                    && (v.Capability.ReachableLayers is not { } rl || rl.Contains(to)))
                .OrderBy(v => Math.Abs(v.Pose.Layer - to)).ThenByDescending(v => spare[v.Pose.Layer]).ThenByDescending(v => SocOf(v)).ThenBy(v => v.RmsId).FirstOrDefault();
            if (v is null) continue;
            if (!LayerParking.Configured(c, to))
            {
                Warn($"park:{to}", $"第 {to} 层没有可用的自由避让点（字典\"X层自由避让点\"没配或格码不在地图上），不向该层调车");
                continue;
            }
            if (LayerParking.Pick(snap, map, c, to) is not { } goal) continue;
            advices.Add(new LayerRebalanceAdvice(v.RmsId, v.Pose.Layer, to, goal,
                $"第 {to} 层缺车（任务 {demand[to]} 个、现有 {have[to]} 台、应有 {plan[to]} 台），第 {v.Pose.Layer} 层多 {spare[v.Pose.Layer]} 台"));
            spare[v.Pose.Layer]--;
            memory.AdvisedAt[v.RmsId] = now;
            memory.ShortSince.Remove(to);   // 这一层下一台重新计时
        }
        return new LayerRebalanceResult(advices, warnings);
    }

}

/// <summary>
/// shk 2026-12-18：层的停车格选点（从层均衡 DefaultLayerRebalancePolicy.ParkingGoal 抽出，层均衡与人工按层移车 MoveToLayer 共用，规则不变）：
/// shk：该层自由避让点（字典"X层自由避让点"）里没被占（占用投影窗还没结束）、没被隔离、不是充电 / 禁停格的，离本层提升机格最近（曼哈顿距离）的一个；同距离取格号小的。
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
        var liftCells = (map.Facilities ?? Array.Empty<FacilityResource>()).Where(f => f.Kind == ResourceKind.Lift)
            .SelectMany(f => f.Cells).Where(r => r.Layer == layer).Select(r => map.Cells[r.CellIdx]).ToList();
        int Dist(int cell) => liftCells.Count == 0 ? 0 : liftCells.Min(lc => Math.Abs(lc.X - map.Cells[cell].X) + Math.Abs(lc.Y - map.Cells[cell].Y));
        var pick = cells.Where(cell => !blocked.Contains(cell) && !busy.Contains(cell)
                && map.Cells[cell] is { Type: not CellType.Charger, NoStop: false })
            .OrderBy(cell => Dist(cell)).ThenBy(cell => cell).Cast<int?>().FirstOrDefault();
        return pick is int g ? new PoseGoal(layer, g) : null;
    }
}

/// <summary>yzc: 意图来源，数值越小优先级越高（§8：人工授权 > 内核活性 > MustCharge > 普通作业 > ShouldCharge > 空闲移位 > 层平衡）。</summary>
public enum IntentSource { ManualAuthorized = 0, KernelLiveness = 1, MustCharge = 2, Job = 3, ShouldCharge = 4, IdleRelocation = 5, LayerRebalance = 6 }

public sealed record IntentCandidate(int RmsId, IntentSource Source, string Key, string DecisionId);

public static class IntentArbiter
{
    /// <summary>
    /// yzc: 集中裁决：每车最多一个意图；已有活动意图（作业库认领 / 内核退让续程 / 充电中 / 载货 / 人工接管）的车不参与，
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
