#nullable enable
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.Simulation;

/// <summary>模拟选位所需的单格只读信息</summary>
/// <param name="Bay">业务列号（从 1 起）</param>
/// <param name="Row">业务排号（从 1 起）</param>
/// <param name="IsStorage">是否是货位格（CellType.Cell）</param>
/// <param name="IsSlot">平时可放货的格（货位、非禁停、非载货禁入/禁停、非自由避让点）</param>
/// <param name="Blocked">已被人工隔离</param>
public sealed record WmsSimulationCell(
    int Id,
    string Code,
    int Layer,
    int Bay,
    int Row,
    bool IsStorage,
    bool IsSlot,
    bool Blocked,
    bool LoadedNoEntry);

/// <summary>
/// 模拟选位所需的巷道只读信息。
/// 已经过开口方向归一化：单端尽头巷道（Through == false）的 Cells[0] 永远是开口端（接横主轨一侧），Cells[^1] 永远是里侧死头。
/// </summary>
public sealed record WmsSimulationLane(int Layer, IReadOnlyList<int> Cells, bool Through);

/// <summary>模拟选位所需的内核只读快照（与 ManualFlowSnapshot 同构，隔离 KernelHost 与内核内部类型）</summary>
public sealed record WmsSimulationKernelSnapshot(
    IReadOnlyList<int> Layers,
    IReadOnlyDictionary<int, WmsSimulationCell> Cells,
    IReadOnlyDictionary<string, int> CodeToCell,
    IReadOnlyList<WmsSimulationLane> Lanes,
    IReadOnlySet<int> Goods);

public interface IWmsSimulationSnapshot
{
    /// <summary>读取当前内核只读快照；内核未启动或非 Active 模式时返回 null</summary>
    Task<WmsSimulationKernelSnapshot?> ReadAsync(CancellationToken stop);
}

public sealed class WmsSimulationSnapshot(KernelHost host) : IWmsSimulationSnapshot
{
    public async Task<WmsSimulationKernelSnapshot?> ReadAsync(CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var session = host.Session;
        // Shadow 模式不挂载 Strategy，拿不到 FreeParkingCells，统一要求 Active 才允许模拟选位
        if (session is null || session.Mode != KernelMode.Active) return null;

        var siteSnap = await session.Runtime.QueryAsync()
            .WaitAsync(TimeSpan.FromSeconds(3), stop)
            .ConfigureAwait(false);
        if (!ReferenceEquals(session, host.Session)) return null;

        var quarantined = siteSnap.Leases
            .Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell)
            .Select(l => l.Resource.CellIdx)
            .ToHashSet();
        var freeParking = session.Strategy?.Layer.FreeParkingCells?.Values
            .SelectMany(x => x)
            .ToHashSet() ?? new HashSet<int>();
        var goods = siteSnap.LoadedCells ?? (IReadOnlySet<int>)new HashSet<int>();

        return BuildFrom(session.Publication.Map, session.Publication.Codes, goods, quarantined, freeParking);
    }

    /// <summary>从地图、格码表、有货集、隔离集与自由避让点组装归一化快照（纯函数，供单测直接调用）</summary>
    public static WmsSimulationKernelSnapshot BuildFrom(
        SiteMap map,
        CellCodeIndex codes,
        IReadOnlySet<int> goods,
        IReadOnlySet<int> quarantined,
        IReadOnlySet<int> freeParking)
    {
        var layers = map.Layers is { Count: > 0 } ls ? ls : [map.Layer];
        var cells = new Dictionary<int, WmsSimulationCell>(map.Cells.Count);
        var codeToCell = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < map.Cells.Count; i++)
        {
            var m = map.Cells[i];
            var code = codes.CodeOf(i);
            bool hasCode = !string.IsNullOrEmpty(code);
            // 有格码的格或非墙格（如无格码的纵向子轨）均写入 Cells，避免巷道内子轨被误判为阻挡
            if (!hasCode && m.Type == CellType.Wall) continue;

            bool isStorage = m.Type == CellType.Cell;
            bool isSlot = isStorage && hasCode && !m.NoStop && !m.LoadedNoEntry && !m.LoadedNoStop && !freeParking.Contains(i);
            cells[i] = new WmsSimulationCell(
                Id: i,
                Code: code ?? "",
                Layer: map.LayerOf(i),
                Bay: m.X + 1,
                Row: m.Y + 1,
                IsStorage: isStorage,
                IsSlot: isSlot,
                Blocked: quarantined.Contains(i),
                LoadedNoEntry: m.LoadedNoEntry);
            if (hasCode) codeToCell[code!] = i;
        }

        var lanes = new List<WmsSimulationLane>();
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>())
        {
            if (lane.Cells.Count == 0) continue;
            bool openLow = OpenEnd(map, lane.Cells[0], -1);
            bool openHigh = OpenEnd(map, lane.Cells[^1], 1);
            if (!openLow && !openHigh) continue;

            // 单端尽头巷道且仅高端开口时翻转，保证 Cells[0] 永远在开口一侧
            IReadOnlyList<int> ordered = !openLow && openHigh
                ? lane.Cells.Reverse().ToArray()
                : lane.Cells;
            lanes.Add(new WmsSimulationLane(lane.Layer, ordered, openLow && openHigh));
        }

        return new WmsSimulationKernelSnapshot(layers, cells, codeToCell, lanes, goods);
    }

    // 与 SiteMapBuilder.BuildLanes / LaneOrder.OpenEnd 保持同一开口判定口径
    private static bool OpenEnd(SiteMap map, int cell, int dir)
    {
        var c = map.Cells[cell];
        int y = c.Y + dir;
        if (y < 0 || y >= map.Height) return false;
        var m = map.Cells[cell + dir * map.Width];
        return m.Type == CellType.Road && (m.AllowedOut & EdgeMask.Horizontal) != 0;
    }
}
