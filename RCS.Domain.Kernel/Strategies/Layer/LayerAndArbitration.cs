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
