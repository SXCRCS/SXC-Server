using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Strategies.Rules;

namespace Kean.Domain.Kernel.Strategies;

/// <summary>
/// 每层车数上限（Kernel:Layer:MaxVehicles）的唯一口径，派车、跨层充电、自动换层共用；人工换层不受限。
/// 一层的车数 = 现在停在 / 行驶在这一层的车 + 正在换层过来的车；要离开的车在真正离开前仍占名额。
/// 堵着的、故障的、断线的车同样计入，只有禁用（维护）的不算（用户 2026-12-25 定）：断线的车还停在那一层，连回来就能干活；真要长期停着的，禁用它才让出名额。已经超过上限的层只是不再进车，不赶车。
/// </summary>
public sealed class LayerCapacity
{
    private readonly IReadOnlyDictionary<int, int>? _caps;
    private readonly Dictionary<int, HashSet<int>> _on = new();

    public LayerCapacity(StrategySnapshot snap, LayerConfig config)
    {
        _caps = config.MaxVehicles;
        foreach (var v in snap.Vehicles.Where(v => v.State is not (VehicleState.Unregistered or VehicleState.Maintenance)))
        {
            Add(v.Pose.Layer, v.RmsId);
            foreach (int layer in v.HeadingLayers ?? Array.Empty<int>()) Add(layer, v.RmsId);
        }
    }

    /// <summary>该层现有车数（含正在过来的）</summary>
    public int Count(int layer) => _on.TryGetValue(layer, out var s) ? s.Count : 0;

    /// <summary>该层还能进几台；没有单独设上限的层不限</summary>
    public int Room(int layer) => _caps is not null && _caps.TryGetValue(layer, out int cap) ? Math.Max(0, cap - Count(layer)) : int.MaxValue;

    /// <summary>该车去这些层时，第一个已满的层；本来就算在该层里的车不用再占名额。都能进返回 null</summary>
    public int? FullLayer(int rmsId, params int[] layers)
    {
        foreach (int layer in layers)
            if (Room(layer) == 0 && !(_on.TryGetValue(layer, out var s) && s.Contains(rmsId))) return layer;
        return null;
    }

    /// <summary>登记该车要去这些层（同一轮里后面的车按登记后的数算）</summary>
    public void Enter(int rmsId, params int[] layers) { foreach (int layer in layers) Add(layer, rmsId); }

    public string Text(int layer) => $"第 {layer} 层已有 {Count(layer)} 台车（含正在过来的），达到上限 {_caps?.GetValueOrDefault(layer)}";

    /// <summary>每层没做完的单数：没取货的算起点那一层，取了货的算终点那一层；priority = 只数优先级不低于它的。派车、自动调车共用</summary>
    public static Dictionary<int, int> Orders(StrategySnapshot snap, int priority = int.MinValue) => snap.Jobs
        .Where(j => j.Priority >= priority && j.Status is JobStatus.New or JobStatus.Claimed or JobStatus.Queued or JobStatus.Dispatched or JobStatus.PickedUp)
        .GroupBy(j => j.Segment == 2 || j.Status == JobStatus.PickedUp ? j.Dropoff.Layer : j.Pickup.Layer).ToDictionary(g => g.Key, g => g.Count());

    private void Add(int layer, int rmsId)
    {
        if (!_on.TryGetValue(layer, out var s)) _on[layer] = s = new HashSet<int>();
        s.Add(rmsId);
    }
}

/// <summary>
/// 换层算账，派车和自动调车共用（用户 2026-12-24 定）：换一次层按少做 2 张单算（实测不到 1 张，按 1 张算会匀得太勤）。单数不变时，匀完反过来两条不会同时成立，车不会来回跑。
/// 也管计时：缺车连续满 DebounceSeconds 秒（防抖）、有单没车连续满 NoCarWaitSeconds 秒，中途不是了就重新计。只在内存，重启重新计
/// </summary>
public sealed class LayerShortage
{
    private readonly Dictionary<int, DateTime> _short = new(), _noCar = new();   // 层 → 从何时起缺车 / 有单没车

    /// <summary>缺车：来一台以后，算上换层这 2 张，每台车还能少摊 1 张，即 单/车 −（单+2）/（车+1）≥ 1；没车的层有单就算</summary>
    public static bool Short(int orders, int cars) => orders > 0 && orders >= cars * (cars + 3);

    /// <summary>让得起：走一台以后，剩下每台车摊的单，比要车的层来了这台以后还少（那边少算 1 张，差不多忙就不让）；只剩 1 台车的层，没单才让</summary>
    public static bool Gives(int orders, int cars, int toOrders, int toCars) =>
        cars <= 1 ? orders == 0 : orders * (toCars + 1) <= (toOrders - 1) * (cars - 1);

    /// <summary>在快照上标出哪些层缺车满了防抖时间、哪些层没车等得太久</summary>
    public StrategySnapshot Mark(StrategySnapshot snap, StrategyConfig cfg)
    {
        var cars = DispatchEligibility.Able(snap, cfg.Charging).ToLookup(DispatchEligibility.FinalLayer);
        var orders = LayerCapacity.Orders(snap);
        return snap with
        {
            ShortLayers = Lasting(_short, orders.Keys.Where(l => Short(orders[l], cars[l].Count())).ToHashSet(), cfg.Layer.DebounceSeconds),
            NoCarLayers = Lasting(_noCar, orders.Keys.Where(l => !cars[l].Any()).ToHashSet(), cfg.Layer.NoCarWaitSeconds),
        };

        IReadOnlySet<int> Lasting(Dictionary<int, DateTime> since, HashSet<int> now, int seconds)
        {
            foreach (int l in since.Keys.Where(l => !now.Contains(l)).ToList()) since.Remove(l);
            foreach (int l in now) since.TryAdd(l, snap.NowUtc);
            return since.Where(x => (snap.NowUtc - x.Value).TotalSeconds >= seconds).Select(x => x.Key).ToHashSet();
        }
    }
}
