using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Snapshot;

namespace Kean.Domain.Kernel;

public sealed record KernelFloorRouteStep(int Step, int Layer, int CellIdx, string? CellCode);

public sealed record KernelFloorRoute(
    int RmsId, string RouteId, int ConfirmedStep, int GrantedStep, int LastStep,
    IReadOnlyList<KernelFloorRouteStep> Steps);

public sealed record KernelFloorBlock(
    int RmsId, IReadOnlyList<int> BlockerIds, string Kind, string Reason, string? CellCode);

/// <summary>当前楼层的路线与阻挡视图。</summary>
public sealed record KernelFloorTraffic(
    int Layer, IReadOnlyList<KernelFloorRoute> Routes, IReadOnlyList<KernelFloorBlock> Blocks)
{
    /// <summary>本层已停用的充电位（格码）</summary>
    public IReadOnlyList<string> DisabledChargers { get; init; } = [];

    public static async Task<KernelFloorTraffic?> OfAsync(KernelHost host, int layer)
    {
        var session = host.Session;
        if (session is null) return null;

        var snapshot = await session.Runtime.QueryAsync().ConfigureAwait(false);
        if (!ReferenceEquals(host.Session, session)) return null;
        return FromSnapshot(snapshot, session.Publication.Codes, layer) with
        {
            DisabledChargers = session.Chargers.Where(c => c.Layer == layer && snapshot.IsChargerDisabled(c.CellIdx)).Select(c => c.Code).ToList(),
        };
    }

    public static KernelFloorTraffic FromSnapshot(SiteSnapshot snapshot, CellCodeIndex codes, int layer)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(layer);

        var vehiclesById = snapshot.Vehicles.ToDictionary(v => v.RmsId);
        var activeRoutes = snapshot.Routes.Where(r => RouteStateRules.IsActive(r.Status))
            .ToDictionary(r => (r.RmsId, r.Route.RouteId));
        var waitEdges = snapshot.WaitEdges.Select(e => (e.FromRmsId, e.ToRmsId, e.Step, e.Reason)).ToHashSet();
        var routes = new List<KernelFloorRoute>();
        var blocks = new List<KernelFloorBlock>();

        foreach (var vehicle in snapshot.Vehicles.Where(v => v.LastConfirmed.Layer == layer).OrderBy(v => v.RmsId))
        {
            if (vehicle.RouteId is { } routeId && activeRoutes.TryGetValue((vehicle.RmsId, routeId), out var routeView))
            {
                var route = routeView.Route;
                var steps = FloorSteps(route, vehicle.ConfirmedStep, codes, layer);
                if (steps.Count > 0)
                    routes.Add(new KernelFloorRoute(vehicle.RmsId, routeId, vehicle.ConfirmedStep,
                        vehicle.GrantedStep, route.LastStep, steps));

                if (vehicle.Closing || vehicle.CancelPending || routeView.CancelPending || vehicle.State != VehicleState.Working ||
                    vehicle.HoldBlocker is not { } hold || hold.Step < 0 || hold.Step > route.LastStep ||
                    hold.Step <= Math.Max(vehicle.ConfirmedStep, vehicle.GrantedStep) ||
                    hold.Reason is WaitReason.Positional or WaitReason.NotReady or WaitReason.RouteExpired or WaitReason.PortClosed)
                    continue;

                var conflict = route.Poses[hold.Step];
                var moving = HasGrantedMovement(vehicle, route);
                // 还在走的要核对它现在压着那一格；停下来等的下面用等待图核对，挡它的车可能隔一格，或在层间线的别的格
                var blockerIds = hold.Blockers.Where(id => id != vehicle.RmsId && vehiclesById.TryGetValue(id, out var blocker) &&
                    (!moving || hold.Reason != WaitReason.Occupied || blocker.OccupiedCells.Contains(conflict.CellIdx)))
                    .Distinct().Order().ToArray();
                // 等待图来自最近一次活性扫描，只接受仍与当前挂起一致的边。
                var waiting = !moving && (hold.Reason == WaitReason.Quarantined ||
                    blockerIds.Any(id => waitEdges.Contains((vehicle.RmsId, id, hold.Step, hold.Reason))));

                if ((waiting || moving) && (blockerIds.Length > 0 || hold.Reason == WaitReason.Quarantined))
                    blocks.Add(new KernelFloorBlock(vehicle.RmsId, blockerIds, waiting ? "Waiting" : "Ahead",
                        hold.Reason.ToString(), conflict.Layer == layer ? codes.CodeOf(conflict.CellIdx) : null));
            }
            else if (vehicle.RouteId is null && !vehicle.Closing && !vehicle.CancelPending && vehicle.PendingGoal is int goal)
            {
                // 策略口径包含行驶中的路线终点，再核对车辆此刻是否确实占格。
                var blockerIds = StrategySnapshotBuilder.HoldersOf(snapshot, goal)
                    .Where(id => id != vehicle.RmsId && (vehiclesById[id].LastConfirmed.CellIdx == goal ||
                        vehiclesById[id].OccupiedCells.Contains(goal)))
                    .Distinct().ToArray();
                if (blockerIds.Length == 0) continue;

                var targetOnFloor = blockerIds.Any(id => vehiclesById[id].LastConfirmed is var pose &&
                    pose.CellIdx == goal && pose.Layer == layer) || snapshot.Routes.Any(r =>
                    r.Route.Poses.Any(p => p.CellIdx == goal && p.Layer == layer));
                blocks.Add(new KernelFloorBlock(vehicle.RmsId, blockerIds, "TargetOccupied",
                    WaitReason.Occupied.ToString(), targetOnFloor ? codes.CodeOf(goal) : null));
            }
        }

        return new KernelFloorTraffic(layer, routes, blocks);
    }

    private static List<KernelFloorRouteStep> FloorSteps(Route route, int confirmedStep, CellCodeIndex codes, int layer)
    {
        var steps = new List<KernelFloorRouteStep>();
        for (int i = Math.Max(0, confirmedStep); i <= route.LastStep; i++)
        {
            var pose = route.Poses[i];
            if (pose.Layer != layer || pose.CellIdx < 0) break;
            steps.Add(new KernelFloorRouteStep(i, pose.Layer, pose.CellIdx, codes.CodeOf(pose.CellIdx)));
        }
        return steps;
    }

    private static bool HasGrantedMovement(VehicleView vehicle, Route route)
    {
        for (int step = Math.Max(0, vehicle.ConfirmedStep + 1); step <= vehicle.GrantedStep && step <= route.LastStep; step++)
        {
            var pose = route.Poses[step];
            if (pose.Layer != vehicle.LastConfirmed.Layer || pose.CellIdx != vehicle.LastConfirmed.CellIdx) return true;
        }
        return false;
    }
}
