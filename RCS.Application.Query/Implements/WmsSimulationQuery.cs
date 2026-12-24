#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Domain.Kernel.Simulation;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

public sealed class WmsSimulationQuery(
    IWmsSimulationSnapshot kernelSnapshot,
    IRouteCorridorQuery corridors,
    IDefaultDb database,
    IWmsDb wms) : IWmsSimulationQuery
{
    public async Task<WmsSimulationLayerView?> GetLayerAsync(int layer, CancellationToken stop)
    {
        if (await kernelSnapshot.ReadAsync(stop).ConfigureAwait(false) is not { } snap) return null;
        if (!snap.Layers.Contains(layer)) layer = snap.Layers[0];

        var (incoming, leaving) = await LoadPlannedAsync(snap).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();

        var busy = new HashSet<int>(incoming);
        busy.UnionWith(leaving);

        var slots = snap.Lanes
            .Where(l => l.Layer == layer)
            .SelectMany(l => l.Cells)
            .Distinct()
            .Select(id => snap.Cells.TryGetValue(id, out var cell) ? cell : null)
            .Where(c => c is { IsSlot: true, Blocked: false })
            .OrderBy(c => c!.Code, StringComparer.Ordinal)
            .Select(c => new WmsSlotView(c!.Code, c.Bay, snap.Goods.Contains(c.Id), busy.Contains(c.Id)))
            .ToList();

        var (inbound, outbound) = await GetStationsAsync(layer, stop).ConfigureAwait(false);
        return new(layer, snap.Layers, inbound, outbound, slots);
    }

    public async Task<WmsPlanView?> PlanAsync(WmsPlanRequest request, CancellationToken stop)
    {
        if (await kernelSnapshot.ReadAsync(stop).ConfigureAwait(false) is not { } snap) return null;
        var (incoming, leaving) = await LoadPlannedAsync(snap).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();

        var picker = new WmsSlotPicker(snap, request.Layer, incoming, leaving);
        string[] stations = request.Stations ?? [];
        var starts = new List<WmsSimulationCell>();
        var ends = new List<WmsSimulationCell>();

        if (request.Type != WmsOrderType.Inbound)
            Pick(starts, false, request.Starts, cell => request.Manual || request.Bay is not int bay || cell.Bay == bay);
        if (request.Type != WmsOrderType.Outbound)
            Pick(ends, true, request.Ends, cell => request.Type == WmsOrderType.Inbound
                ? request.Manual || request.Bay is not int bay || cell.Bay == bay
                : ends.Count >= starts.Count || !IsCrossZoneMove(starts[ends.Count].Row, cell.Row));

        IEnumerable<WmsPlanTask> planned = request.Type switch
        {
            WmsOrderType.Move => starts.Zip(ends, (start, end) => new WmsPlanTask(start.Code, end.Code)),
            _ when stations.Length == 0 => [],
            WmsOrderType.Inbound => ends.Select((end, i) => new WmsPlanTask(stations[i % stations.Length], end.Code)),
            _ => starts.Select((start, i) => new WmsPlanTask(start.Code, stations[i % stations.Length]))
        };

        var taken = starts.Concat(ends).Select(c => c.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] skipped = request.Manual
            ? [.. (request.Starts ?? []).Concat(request.Ends ?? []).Where(c => !taken.Contains(c))]
            : [];
        return new([.. planned], [.. starts.Select(c => c.Code)], [.. ends.Select(c => c.Code)], skipped);

        void Pick(List<WmsSimulationCell> picked, bool isIncoming, string[]? chosen, Func<WmsSimulationCell, bool> allowed)
        {
            var codes = request.Manual ? (chosen ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            int count = codes?.Count ?? (request.Type == WmsOrderType.Move && isIncoming ? starts.Count : request.Count);
            var strategy = request.Manual ? WmsPickStrategy.Lane : request.Strategy;
            while (picked.Count < count && picker.Take(isIncoming, strategy,
                c => snap.Cells.TryGetValue(c, out var cell)
                    && (codes == null || codes.Contains(cell.Code))
                    && allowed(cell)) is int cellId)
            {
                picked.Add(snap.Cells[cellId]);
            }
        }
    }

    // 与 CreateTaskController.CreateTask 中移库跨区校验保持一致（禁止跨第 19 排）
    private static bool IsCrossZoneMove(int startRow, int endRow) =>
        (startRow > 19 && endRow < 19) || (startRow < 19 && endRow > 19);

    // 与 BusinessBridge.UpdatePlannedAsync 保持同一口径：IO_CONTROL 未完成单 ∪ rms_tasks 未结束行
    private async Task<(HashSet<int> Incoming, HashSet<int> Leaving)> LoadPlannedAsync(WmsSimulationKernelSnapshot snap)
    {
        var controlsTask = wms.From<IO_CONTROL>()
            .Lock(Infrastructure.Database.Lock.NoLock)
            .Where(c => c.CONTROL_STATUS < 12)
            .Select();
        var tasksTask = database.From<rms_tasks>()
            .Lock(Infrastructure.Database.Lock.NoLock)
            .Select();
        await Task.WhenAll(controlsTask, tasksTask).ConfigureAwait(false);

        var controls = await controlsTask.ConfigureAwait(false);
        var active = (await tasksTask.ConfigureAwait(false))
            .Where(r => r.status is not (900 or 901))
            .ToList();
        var picked = active.Where(r => r.status is 3 or 4).Select(r => r.Relative_task_no).ToHashSet();

        var incoming = new HashSet<int>();
        var leaving = new HashSet<int>();

        void Add(HashSet<int> set, string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            if (snap.CodeToCell.TryGetValue(code.Trim(), out int id) && snap.Cells[id].IsStorage)
                set.Add(id);
        }

        foreach (var c in controls)
        {
            Add(incoming, c.END_DEVICE_CODE);
            if (!picked.Contains(c.CONTROL_ID)) Add(leaving, c.START_DEVICE_CODE);
        }
        foreach (var r in active)
        {
            Add(incoming, r.End_Cell);
            if (r.status is not (3 or 4)) Add(leaving, r.Start_cell);
        }
        return (incoming, leaving);
    }

    /// <summary>直接连着这一层的口，加上有路能到这一层的输送线出入口</summary>
    private async Task<(List<WmsStationView> Inbound, List<WmsStationView> Outbound)> GetStationsAsync(int layer, CancellationToken stop)
    {
        var ports = (await corridors.GetAsync("", stop).ConfigureAwait(false)).Ports;
        var laneway = ports.SelectMany(p => p.Layers).FirstOrDefault(l => l.Layer == layer)?.LanewayId;
        List<T_DEVICE_ROUTE> routes = string.IsNullOrEmpty(laneway)
            ? []
            : [.. await database.From<T_DEVICE_ROUTE>()
                .Lock(Infrastructure.Database.Lock.NoLock)
                .Where(r => (r.ROUTE_START == laneway || r.ROUTE_END == laneway) && r.ROUTE_FLAG == true)
                .Select()
                .ConfigureAwait(false)];

        return (
            Merge(routes.Where(r => r.ROUTE_END == laneway).Select(r => r.ROUTE_START), "inbound"),
            Merge(routes.Where(r => r.ROUTE_START == laneway).Select(r => r.ROUTE_END), "outbound"));

        List<WmsStationView> Merge(IEnumerable<string> direct, string direction) =>
        [
            .. direct.Order(StringComparer.Ordinal).Select(code => new WmsStationView(code, true))
                .Concat(ports.Where(p => p.Direction == direction && p.Layers.Any(l => l.Layer == layer && l.Status != "blocked"))
                    .Select(p => new WmsStationView(p.PortId, false)))
                .DistinctBy(s => s.Code)
        ];
    }
}
