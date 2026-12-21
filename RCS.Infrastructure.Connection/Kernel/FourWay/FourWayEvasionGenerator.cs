#nullable enable
using System.Collections.Generic;
using System.Linq;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Models;

namespace Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>四向车避让候选：从车所在位姿起按车型合法动作搜索本层，返回开得到的全部格和步数。不看时间窗，也不管能不能停（由内核判）</summary>
public static class FourWayEvasionGenerator {

    public static IReadOnlyList<EvasionCandidate> Generate(IVehicleAdapter model, SiteMap map, EvasionRequest req) {
        var start = req.SelfPose;
        var ctx = new MotionContext(start.Axis, req.Height, req.Load, FromStandstill: true);
        var seen = new HashSet<Pose> { start };
        var hopsOf = new Dictionary<int, int>();
        var queue = new Queue<(Pose Pose, int Hops)>([(start, 0)]);
        while (queue.TryDequeue(out var x)) {
            hopsOf.TryAdd(x.Pose.CellIdx, x.Hops);
            foreach (var opt in model.Expand(map, x.Pose, ctx with { Axis = x.Pose.Axis }))
                if (opt.Next.Layer == start.Layer && !req.Blocked.Contains(opt.Next.CellIdx) && seen.Add(opt.Next)) queue.Enqueue((opt.Next, x.Hops + 1));
        }
        return hopsOf.Select(x => new EvasionCandidate(x.Key, x.Value)).ToList();
    }
}
