using Kean.Domain.Kernel.Enums;

namespace Kean.Domain.Kernel.Strategies;

/// <summary>
/// 每层车数上限（Kernel:Layer:MaxVehicles）的唯一口径，派车、跨层充电、自动换层共用；人工换层不受限。
/// 一层的车数 = 现在停在 / 行驶在这一层的车 + 正在换层过来的车；要离开的车在真正离开前仍占名额。
/// 故障、离线、维护的车还占着这一层的格子，同样计入。已经超过上限的层只是不再进车，不赶车。
/// </summary>
public sealed class LayerCapacity
{
    private readonly IReadOnlyDictionary<int, int>? _caps;
    private readonly Dictionary<int, HashSet<int>> _on = new();

    public LayerCapacity(StrategySnapshot snap, LayerConfig config)
    {
        _caps = config.MaxVehicles;
        foreach (var v in snap.Vehicles.Where(v => v.State != VehicleState.Unregistered))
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

    private void Add(int layer, int rmsId)
    {
        if (!_on.TryGetValue(layer, out var s)) _on[layer] = s = new HashSet<int>();
        s.Add(rmsId);
    }
}
