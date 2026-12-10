using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 快照增量比对（纯函数）：与上次推送相比，哪些车的视图变了、场地级别（运行态 / 告警 / 租约 / 等待边 / 审计）有没有可见变化。
/// 2026-12-09 DDD 重构自 SiteRuntime.Loop.PublishSnapshotIfChanged 抽出，逻辑不变。
/// </summary>
internal static class SnapshotDiff
{
    /// <summary>返回是否有可见变化；changed = 视图有变化或被移除（重置）的车号（首次比对为全部车）</summary>
    public static bool HasChanges(SiteSnapshot? prev, SiteSnapshot snap, out List<int> changed)
    {
        changed = new List<int>();
        var before = prev?.Vehicles.ToDictionary(x => x.RmsId) ?? new Dictionary<int, VehicleView>();
        foreach (var v in snap.Vehicles)
            if (!before.TryGetValue(v.RmsId, out var o) || !SameView(o, v)) changed.Add(v.RmsId);
        foreach (var id in before.Keys) if (!snap.Vehicles.Any(x => x.RmsId == id)) changed.Add(id);   // yzc: 被移除的车（重置）也算变化
        bool other = prev == null || prev.RunState != snap.RunState || prev.Alarms.Count != snap.Alarms.Count
                     || !ReferenceEquals(prev.Alarms.LastOrDefault(), snap.Alarms.LastOrDefault())
                     || prev.Leases.Count != snap.Leases.Count || prev.WaitEdges.Count != snap.WaitEdges.Count
                     || (prev.Audit?.LastOrDefault()?.Seq ?? -1) != (snap.Audit?.LastOrDefault()?.Seq ?? -1);
        return changed.Count != 0 || other;
    }

    /// <summary>yzc: 车辆视图是否相同（占用格列表按内容比，其余字段按记录值比）</summary>
    public static bool SameView(VehicleView a, VehicleView b) =>
        a with { OccupiedCells = Array.Empty<int>() } == b with { OccupiedCells = Array.Empty<int>() } && a.OccupiedCells.SequenceEqual(b.OccupiedCells);
}
