#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
// shk：迁自 kernel-demo Scheduling.Adapters/FourWayEvasionGenerator.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Adapters，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Infrastructure.Connection.Kernel.FourWay;


/// <summary>
/// yzc: 四向车避让候选生成器（方案 v0.7E §11.1）：契约在内核（IEvasionCandidateGenerator），实现在适配层。
/// yzc: 按降级链的一级出候选：
/// yzc:   母轨（MotherRail）—— 从车所在位姿起按车型合法动作做 BFS，SearchRadius 步内能停的通道格（半径来自场地配置，不写死）；
/// yzc:   跳轨（JumpRail）  —— 场地配置的跳轨点中可达且能停的（不受半径限制）；
/// yzc:   换层（ChangeLayer）—— 换层口在别的层，demo 单层规划器不跨层：配置了换层口也只返回本层可达的口外停点，没配则为空。
/// yzc: 只做静态判断（车型能否走到、格能不能停、是否被他车占着 / 在回避集合里），不看时间窗——那是内核规划器的事。
/// yzc: 结果按 BFS 步数升序，截断到 MaxCandidatesPerStage，同步数按格号排序，保证同输入同输出（可回放）。
/// </summary>
public static class FourWayEvasionGenerator {

    public static IReadOnlyList<EvasionCandidate> Generate(IVehicleAdapter model, SiteMap map, EvasionRequest req) {
        var cfg = req.Config;
        // yzc: 每一级的"哪些格算候选"与"搜多远"
        HashSet<int>? only;      // yzc: 只接受这些格（跳轨点 / 换层口）；null = 任意通道格
        int radius;
        switch (req.Stage) {
            case EvasionStage.MotherRail:
                only = null; radius = Math.Max(0, cfg.SearchRadius); break;
            case EvasionStage.JumpRail:
                only = new HashSet<int>(cfg.JumpRailCells ?? Array.Empty<int>()); radius = int.MaxValue; break;
            case EvasionStage.ChangeLayer:
                only = new HashSet<int>(cfg.LayerChangeCells ?? Array.Empty<int>()); radius = int.MaxValue; break;
            default:
                return Array.Empty<EvasionCandidate>();   // yzc: 请求作业重排 / 告警两级没有候选，由内核执行
        }
        if (only is { Count: 0 }) return Array.Empty<EvasionCandidate>();

        var preferred = new HashSet<int>(cfg.PreferredCells ?? Array.Empty<int>());
        // yzc: 避让规格 §1.1 批次 A：按请求里的真实顶升高度与载货展开动作（与内核规划同一组固定输入），不再写死 Low
        var ctx = new MotionContext(req.SelfPose.Axis, req.Height, req.Load, FromStandstill: true);
        var start = req.SelfPose;
        var seen = new HashSet<(int Cell, TravelAxis Axis)> { (start.CellIdx, start.Axis) };
        var bestByCell = new Dictionary<int, EvasionCandidate>();
        var q = new Queue<(Pose Pose, int Hops)>();
        q.Enqueue((start, 0));
        while (q.Count > 0) {
            var (pose, hops) = q.Dequeue();
            if (hops > 0 && IsStoppable(map, req, preferred, pose.CellIdx) && (only == null || only.Contains(pose.CellIdx))
                && !bestByCell.ContainsKey(pose.CellIdx))
                bestByCell[pose.CellIdx] = new EvasionCandidate(pose, req.Stage, hops);
            if (hops >= radius) continue;
            foreach (var opt in model.Expand(map, pose, ctx with { Axis = pose.Axis })) {
                if (opt.Next.Layer != start.Layer) continue;                           // yzc: demo 规划器单层
                if (req.OccupiedByOthers.Contains(opt.Next.CellIdx)) continue;         // yzc: 他车占着的格既不能停也走不过去
                if (!seen.Add((opt.Next.CellIdx, opt.Next.Axis))) continue;
                q.Enqueue((opt.Next, hops + 1));
            }
        }
        return bestByCell.Values
            .OrderBy(c => c.Hops).ThenBy(c => c.Pose.CellIdx)
            .Take(Math.Max(0, cfg.MaxCandidatesPerStage))
            .ToList();
    }

    /// <summary>
    /// yzc: 能否当退让停点：不是本车所在格 / 冲突格 / 原终点；不是禁停格（§8.9）、不是关键格（§11.5，空闲车不该长期停）；
    /// yzc: 不在他车占用与回避集合里；格类型是通道（Road / Lane），专用避让区一律可以，货位只在 AllowStorageCells 时可以；
    /// yzc: 出入口、充电位是业务位置，不当退让点。载货车另不停载货禁停格（CellMeta.LoadedNoStop）；载货禁入格由 Expand 挡在搜索外。
    /// </summary>
    private static bool IsStoppable(SiteMap map, EvasionRequest req, HashSet<int> preferred, int cell) {
        if (cell == req.SelfPose.CellIdx || cell == req.ConflictCell || cell == req.GoalCell) return false;
        var meta = map.Cells[cell];
        if (meta.NoStop || req.KeyCells.Contains(cell)) return false;
        if (req.Load == LoadState.Loaded && (meta.LoadedNoEntry || meta.LoadedNoStop)) return false;   // yzc: 载货补全：载货车不停载货禁入/禁停格
        if (req.Load == LoadState.Empty && meta.EmptyNoEntry) return false;
        if (req.OccupiedByOthers.Contains(cell) || req.AvoidCells.Contains(cell)) return false;
        // yzc: 【章节12-Shk-策略模块】策略规格 C5 / ST-19：充电位只允许 Charging 末步，专用避让区配置里即便误含充电位也不当退让停点
        if (preferred.Contains(cell)) return meta.Type is not (CellType.Wall or CellType.Charger);
        return meta.Type switch {
            CellType.Road => true,
            CellType.Cell => req.Config.AllowStorageCells,
            _ => false,
        };
    }
}
