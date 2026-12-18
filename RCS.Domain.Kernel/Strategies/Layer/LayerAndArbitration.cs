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

// shk：【TCP车辆链路补齐方案 L6】层均衡（旧 AutoChangeLayerTaskCommandHandler 的内核版，用户 2026-12-10 要求本版做）：
// shk：【TCP车辆链路补齐方案 L6】纯决策——只读快照 + 防抖记忆，给出"这一轮让哪台车去哪一层的哪个停车格"，每轮最多 1 台；
// shk：【TCP车辆链路补齐方案 L6】执行（建意图作业、认领、经 KernelMoveGateway 提交、到位收尾）由 DispatchCoordinator 完成，跨层路线由内核运行时规划、经提升机完成。
// shk：【TCP车辆链路补齐方案 L6】不单独设开关：LayerConfig.LayerRebalanceEnabled 由 StartKernel 与 AllowChangeLayer（提升机端口是否接上）设成一致。

/// <summary>shk：【TCP车辆链路补齐方案 L6】层均衡建议：RmsId 这台车从 FromLayer 调到 ToLayer，终点 = 目标层的一个停车格（Goal）</summary>
public sealed record LayerRebalanceAdvice(int RmsId, int FromLayer, int ToLayer, PoseGoal Goal, string Reason);

/// <summary>shk：【TCP车辆链路补齐方案 L6】一次评估的结果：Advice 为空 = 本轮不换层；Warnings = 需要告警的配置 / 现场问题（按键去重，同一问题只出一次）</summary>
public sealed record LayerRebalanceResult(LayerRebalanceAdvice? Advice, IReadOnlyList<string> Warnings);

/// <summary>
/// shk：【TCP车辆链路补齐方案 L6】层均衡的内存记忆（由执行器持有、策略读写；旧代码把防抖时间存 D 盘文件，这里改为内存，重启后重新计时）：
/// shk：【TCP车辆链路补齐方案 L6】FirstSeen = (层, 是否目标层) 连续满足条件的起始时刻；Warned = 已发过的告警键。
/// </summary>
public sealed class LayerRebalanceMemory
{
    internal readonly Dictionary<(int Layer, bool IsTarget), DateTime> FirstSeen = new();
    internal readonly HashSet<string> Warned = new(StringComparer.Ordinal);
}

public interface ILayerRebalancePolicy
{
    /// <summary>shk：【TCP车辆链路补齐方案 L6】changeInFlight = 已有层均衡作业在途（全局互斥：一次只换一台，在途时整轮跳过，不更新防抖记忆）</summary>
    LayerRebalanceResult Advise(StrategySnapshot snap, LayerRebalanceMemory memory, bool changeInFlight);
}

/// <summary>
/// shk：【TCP车辆链路补齐方案 L6】默认层均衡策略，口径照旧 AutoChangeLayerTaskCommandHandler：
/// shk：【TCP车辆链路补齐方案 L6】每层统计 任务数 / 总车数 / 空闲车 → 负载率 → 目标层（缺车）与源层（多车）→ 防抖 → 零车层优先 → 普通目标层按上限与需求取 1 台。
/// shk：【TCP车辆链路补齐方案 L6】与旧代码的差异：源层的"安全区"条件取不到（旧代码读 19001 号设备的实时信号，内核没有）而跳过；车辆互斥锁（T_FORCECHANGELAYER）不存在；
/// shk：【TCP车辆链路补齐方案 L6】终点不再写死 {层}-04-18，改为目标层的自由避让点中离提升机最近的空闲格。
/// </summary>
public sealed class DefaultLayerRebalancePolicy(StrategyConfig config, SiteMap map) : ILayerRebalancePolicy
{
    private const double VeryHighLoad = 1000;   // 无空闲车但有任务 = 极高负载（旧代码此处会算出 ∞ / NaN）

    public LayerRebalanceResult Advise(StrategySnapshot snap, LayerRebalanceMemory memory, bool changeInFlight)
    {
        var c = config.Layer;
        var warnings = new List<string>();
        void Warn(string key, string msg) { if (memory.Warned.Add(key)) warnings.Add(msg); }
        LayerRebalanceResult None() => new(null, warnings);

        if (!c.LayerRebalanceEnabled || changeInFlight) return None();
        // shk：【TCP车辆链路补齐方案 L6】换层电量 / 允许换层任务数没有缺省：取不到就不选车并告警（旧代码此处直接抛异常，等于整轮不换层）
        if (c.AllowChangeLayerSoc is not double minSoc || c.AllowChangeLayerTaskLimit is not int taskLimit)
        {
            Warn("params", "层均衡不选车：旧字典\"允许换层电量\" / \"允许换层\"没有有效值，请先配置");
            return None();
        }
        var layers = map.Layers is { Count: > 0 } ls ? ls.ToList() : new List<int> { map.Layer };
        layers.Sort();
        if (layers.Count < 2) return None();
        var reserved = c.EffectiveReservedLayers;

        // ---------- 每层统计 ----------
        // 任务数 = 起点在本层、还没取货的作业；入库数 = 终点在本层、未结束的作业（零车层判定用）
        var tasks = layers.ToDictionary(l => l, l => snap.Jobs.Count(j => j.Pickup.Layer == l
            && j.Status is JobStatus.New or JobStatus.Claimed or JobStatus.Queued or JobStatus.Dispatched));
        var inbound = layers.ToDictionary(l => l, l => snap.Jobs.Count(j => j.Dropoff.Layer == l
            && j.Status is JobStatus.New or JobStatus.Claimed or JobStatus.Queued or JobStatus.Dispatched or JobStatus.PickedUp));
        // 本层总车数：扣除离线 / 未登记 / 维护（人工接管）车；"正在换到本层的车"不单算——在途时整轮跳过，没有这种情形
        var total = layers.ToDictionary(l => l, l => snap.Vehicles.Count(v => v.Pose.Layer == l
            && v.State is not (VehicleState.Offline or VehicleState.Unregistered or VehicleState.Maintenance)));
        double? SocOf(StrategyVehicle v) => EnergyEstimator.Of(v, snap, config.Charging).SocPercent;
        // 空闲车：在线、自动、无故障、非充电、无作业 / 认领 / 路线（= 派车候选口径）、电量 > 允许换层电量
        bool IsFree(StrategyVehicle v) => DispatchEligibility.IsCandidate(v) && v.ActivePurpose != DispatchPurpose.Charging
            && SocOf(v) is double soc && soc > minSoc;
        // 本层任务数超过"允许换层"时，本层不算有空闲车（旧代码同口径）
        var idle = layers.ToDictionary(l => l, l => tasks[l] <= taskLimit
            ? snap.Vehicles.Where(v => v.Pose.Layer == l && IsFree(v)).ToList() : new List<StrategyVehicle>());
        // 负载率 = 任务数 / 空闲车数；无空闲车：有任务 → 极高负载，无任务 → 0
        var load = layers.ToDictionary(l => l, l => idle[l].Count == 0 ? (tasks[l] > 0 ? VeryHighLoad : 0.0) : (double)tasks[l] / idle[l].Count);

        // ---------- 目标层（缺车）/ 源层（多车）----------
        int Priority(int l) => tasks[l] >= c.PeakTaskLimit ? 3 : tasks[l] > c.CriticalTaskThreshold ? 2 : load[l] > c.HighLoadThreshold ? 1 : 0;
        var rawTargets = layers.Where(l => load[l] > c.HighLoadThreshold || tasks[l] > c.CriticalTaskThreshold)
            .OrderByDescending(l => Priority(l)).ThenByDescending(l => load[l]).ThenBy(l => l).ToList();
        var rawSources = layers.Where(l => !rawTargets.Contains(l) && tasks[l] <= taskLimit
                && (load[l] < c.LowLoadThreshold || idle[l].Count > c.MinIdleVehiclesOnTaskLayer)
                && (tasks[l] == 0 || idle[l].Count > c.MinIdleVehiclesOnTaskLayer)
                && (reserved.Contains(l) || idle[l].Count > c.SourceIdleVehicleThreshold))
            .OrderBy(l => load[l]).ThenByDescending(l => idle[l].Count).ThenBy(l => l).ToList();

        // ---------- 防抖：状态连续满 DebounceSeconds 才生效；中途不再满足就清掉重新计时 ----------
        var now = snap.NowUtc;
        var debounce = TimeSpan.FromSeconds(Math.Max(0, c.DebounceSeconds));
        List<int> Settled(List<int> current, bool isTarget)
        {
            foreach (var k in memory.FirstSeen.Keys.Where(key => key.IsTarget == isTarget && !current.Contains(key.Layer)).ToList()) memory.FirstSeen.Remove(k);
            foreach (var l in current) memory.FirstSeen.TryAdd((l, isTarget), now);
            return current.Where(l => now - memory.FirstSeen[(l, isTarget)] >= debounce).ToList();
        }
        var targets = Settled(rawTargets, true);
        var sources = Settled(rawSources, false);

        // ---------- 选车：在线、空闲、非充电、无故障、不载货、电量够、车型能到目标层；按电量降序、车号升序 ----------
        StrategyVehicle? Pick(IEnumerable<StrategyVehicle> pool, int toLayer) =>
            pool.Where(v => IsFree(v) && v.Context.Load == LoadState.Empty && (v.Capability.ReachableLayers is not { } rl || rl.Contains(toLayer)))
                .OrderByDescending(v => SocOf(v) ?? 0).ThenBy(v => v.RmsId).FirstOrDefault();
        IEnumerable<StrategyVehicle> OnLayer(int l) => snap.Vehicles.Where(v => v.Pose.Layer == l);

        // ---------- 目标层的停车格：选点规则见 LayerParking（人工按层移车共用）----------
        PoseGoal? ParkingGoal(int layer)
        {
            if (!LayerParking.Configured(c, layer))
            {
                Warn($"park:{layer}", $"第 {layer} 层没有可用的自由避让点（字典\"X层自由避让点\"没配或格码不在地图上），不向该层调车");
                return null;
            }
            return LayerParking.Pick(snap, map, c, layer);
        }

        // ---------- 候选（按优先序）：① 零车层优先 ② 普通目标层；每层只出 1 个候选，终点没有空停车格就换下一个 ----------
        IEnumerable<(StrategyVehicle V, int To, string Why)> Candidates()
        {
            foreach (var z in layers.Where(l => total[l] == 0 && inbound[l] > 0))
            {
                string head = $"零车层 {z}（有入库作业 {inbound[z]} 个）";
                if (sources.Count > 0)
                {
                    // 有合格源层：从源层调（非保留层总车数需 > 1 且 > MinIdle；保留层调出后至少留 ReservedLayerKeepVehicles 台，不抽空保留层；源层要有空闲车）
                    foreach (var src in sources)
                    {
                        if (reserved.Contains(src) ? total[src] <= c.ReservedLayerKeepVehicles : (total[src] <= 1 || total[src] <= c.MinIdleVehiclesOnTaskLayer)) continue;
                        if (idle[src].Count == 0) continue;
                        if (Pick(idle[src], z) is { } zv) { yield return (zv, z, $"{head}，从合格源层 {src} 调"); break; }
                    }
                }
                else
                {
                    // 没有合格源层：从其他层按负载率升序、总车数降序挑（非保留层总车数需 > 门槛且 > MinIdle；保留层调出后至少留 ReservedLayerKeepVehicles 台）
                    foreach (var src in layers.Where(l => l != z).OrderBy(l => load[l]).ThenByDescending(l => total[l]).ThenBy(l => l))
                    {
                        if (reserved.Contains(src) ? total[src] <= c.ReservedLayerKeepVehicles : (total[src] <= c.SourceIdleVehicleThreshold || total[src] <= c.MinIdleVehiclesOnTaskLayer)) continue;
                        if (Pick(OnLayer(src), z) is { } fv) { yield return (fv, z, $"{head}，无合格源层，从总车数多的层 {src} 调"); break; }
                    }
                }
            }
            foreach (var tgt in targets)
            {
                if (total[tgt] == 0) continue;   // 零车层只走上面的分支
                int cur = total[tgt];
                bool scarce = load[tgt] > c.HighLoadThreshold || tasks[tgt] >= c.PeakTaskLimit || tasks[tgt] > c.CriticalTaskThreshold;
                if (Math.Max((scarce ? c.MaxVehiclesPerLayer : c.MaxVehiclesPerLayerInScarce) - cur, 0) <= 0) continue;   // 目标层已达上限
                bool need;
                if (tasks[tgt] >= c.PeakTaskLimit && cur < c.MaxVehiclesPerLayer) need = true;
                else if (tasks[tgt] > c.CriticalTaskThreshold && cur < c.MaxVehiclesPerLayerInScarce) need = true;
                else need = cur < c.MaxVehiclesPerLayer && (int)Math.Ceiling(tasks[tgt] / c.HighLoadThreshold) - cur > cur;
                if (!need) continue;
                foreach (var src in sources)
                {
                    // 源层保留：保留层留 ReservedLayerKeepVehicles 台，有任务的层留 MinIdle 台，无任务的层不留
                    int keep = reserved.Contains(src) ? c.ReservedLayerKeepVehicles : (tasks[src] > 0 ? c.MinIdleVehiclesOnTaskLayer : 0);
                    if (total[src] - keep <= 0) continue;
                    if (Pick(OnLayer(src), tgt) is { } tv)
                    {
                        yield return (tv, tgt, $"目标层 {tgt} 缺车（任务 {tasks[tgt]}、空闲 {idle[tgt].Count}、负载 {load[tgt]:F1}、总车 {cur}），从源层 {src} 调");
                        break;
                    }
                }
            }
        }

        foreach (var cand in Candidates())
        {
            var goal = ParkingGoal(cand.To);
            if (goal is null) continue;
            // 已出建议：涉及的两层状态变了，防抖重新计时
            foreach (var l2 in new[] { cand.V.Pose.Layer, cand.To }) { memory.FirstSeen.Remove((l2, true)); memory.FirstSeen.Remove((l2, false)); }
            return new LayerRebalanceResult(new LayerRebalanceAdvice(cand.V.RmsId, cand.V.Pose.Layer, cand.To, goal, cand.Why), warnings);
        }
        return None();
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
