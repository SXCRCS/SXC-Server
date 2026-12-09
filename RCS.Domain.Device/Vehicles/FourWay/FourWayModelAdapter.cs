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
// shk：迁自 kernel-demo Scheduling.Adapters/FourWayModelAdapter.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Adapters，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Device.Vehicles.FourWay;


/// <summary>
/// yzc: 四向车车型适配器（方案 §5.1）：按车型注册、无状态，一个实例服务同型号所有车。
/// yzc: 同轴 = MoveStraight，换轴 = Turn90；耗时（含起步加速 / 停车减速）只在 GetDuration 里计算。
/// </summary>
public sealed class FourWayModelAdapter : IVehicleAdapter {
    /// <summary>yzc: demo 默认车型编号。</summary>
    public const string DefaultModelId = "SXC-4W-DEMO";

    // yzc: 单格直行耗时（秒）、转向 90 度耗时（秒）、起步加速额外耗时、停车减速额外耗时
    // yzc: 载货补全：基础耗时按 (动作, 轴, 载货) 分档（方案 §4.2 Durations：Main_Empty / Main_Loaded / Cross_Empty / Cross_Loaded），
    // yzc: 索引 [轴, 载货]；转向按 [载货]（转向耗时主要是顶升 / 换向机构，与轴无关）
    private readonly double[,] _straightSec = new double[2, 2];
    private readonly double[] _turn90Sec = new double[2];
    private readonly double _accelExtraSec;
    private readonly double _decelExtraSec;

    /// <summary>
    /// yzc: 构造车型适配器；各耗时参数单位为秒，reportPeriodMs 只写入能力位。
    /// yzc: moveStraightSec / turn90Sec 是空车主轨的基础档；其余分档不填时沿用它（不填 = 不分档，与原行为一致）。
    /// </summary>
    public FourWayModelAdapter(string modelId = DefaultModelId, double moveStraightSec = 1.0, double turn90Sec = 2.0,
                               double accelExtraSec = 1.0, double decelExtraSec = 1.0, int reportPeriodMs = 1000,
                               double? moveStraightLoadedSec = null,      // yzc: Main_Loaded
                               double? crossStraightSec = null,           // yzc: Cross_Empty（不填 = 同 Main_Empty）
                               double? crossStraightLoadedSec = null,     // yzc: Cross_Loaded（不填 = Cross_Empty × Main_Loaded / Main_Empty）
                               double? turn90LoadedSec = null) {          // yzc: 载货转向（不填 = 同空车转向）
        ModelId = modelId;
        // yzc: 参数校验：动作耗时必须为正（0 / 负值会让仿真动作瞬间完成，而规划器夹到 1 拍，两边对不上）；加减速附加可为 0
        static void Positive(double? x, string name) { if (x is double d && !(d > 0)) throw new ArgumentOutOfRangeException(name, d, "动作耗时必须大于 0"); }
        Positive(moveStraightSec, nameof(moveStraightSec)); Positive(turn90Sec, nameof(turn90Sec));
        Positive(moveStraightLoadedSec, nameof(moveStraightLoadedSec)); Positive(crossStraightSec, nameof(crossStraightSec));
        Positive(crossStraightLoadedSec, nameof(crossStraightLoadedSec)); Positive(turn90LoadedSec, nameof(turn90LoadedSec));
        if (accelExtraSec < 0) throw new ArgumentOutOfRangeException(nameof(accelExtraSec), accelExtraSec, "加速附加耗时不能为负");
        if (decelExtraSec < 0) throw new ArgumentOutOfRangeException(nameof(decelExtraSec), decelExtraSec, "减速附加耗时不能为负");
        double mainLoaded = moveStraightLoadedSec ?? moveStraightSec;
        double crossEmpty = crossStraightSec ?? moveStraightSec;
        _straightSec[(int)TravelAxis.Main, (int)LoadState.Empty] = moveStraightSec;
        _straightSec[(int)TravelAxis.Main, (int)LoadState.Loaded] = mainLoaded;
        _straightSec[(int)TravelAxis.Cross, (int)LoadState.Empty] = crossEmpty;
        // yzc: Cross_Loaded 不填时按主轨的载货 / 空车比例放大子轨空车耗时；原来直接取 Main_Loaded，
        // yzc: 只配了 crossStraightSec（子轨比主轨慢）时会出现载货子轨反而比空车子轨快
        _straightSec[(int)TravelAxis.Cross, (int)LoadState.Loaded] = crossStraightLoadedSec ?? crossEmpty * mainLoaded / moveStraightSec;
        _turn90Sec[(int)LoadState.Empty] = turn90Sec;
        _turn90Sec[(int)LoadState.Loaded] = turn90LoadedSec ?? turn90Sec;
        _accelExtraSec = accelExtraSec;
        _decelExtraSec = decelExtraSec;
        // yzc: 位置上报：只在到达格时上报，不带运动状态，序号单调（方案 §5.3）
        PositionReporting = new PositionReportingCapability(PositionReportingKind.CellArrivalOnly, reportPeriodMs,
                                                            ReportsMovingState: false, HasMonotonicSequence: true);
    }





    // yzc: ===== 能力位 =====
    public string ModelId { get; }
    public VehicleKind Kind => VehicleKind.FourWay;
    public RoutingMode Routing => RoutingMode.FollowsPrescribedRoute;
    // yzc: UpdateKUn 硬件硬约束：车一次只能接收一段任务，上一段完成才收下一段 → 不支持 SegmentQueue（不能预走下一段）。
    // yzc: 支持倒车，不支持急停（取消只能走完已许可段）。
    public DeviceCapabilities Devices { get; init; } = DeviceCapabilities.ReverseTravel;   // yzc: 【章节8.3-Shk-车辆状态机】E-10：可由宿主 / 验收覆盖（如声明 AsyncInvalidateAck）
    public PositionReportingCapability PositionReporting { get; init; }   // yzc: 【章节6.3-Shk-位置事件】可由宿主 / 验收覆盖（声明序号、设备时间、停稳即就位）
    public HeightProfile HeightProfile { get; } = new HeightProfile(HeightProfileMode.None);

    // yzc: 四个方向：Main 轴 x 变，Cross 轴 y 变
    private static readonly (int dx, int dy, TravelAxis axis)[] Directions = {
        (-1, 0, TravelAxis.Main), (1, 0, TravelAxis.Main),
        (0, -1, TravelAxis.Cross), (0, 1, TravelAxis.Cross),
    };

    /// <summary>yzc: 展开所有合法移动邻居（不含 Wait，Wait 由内核生成）；同轴直行，换轴转向。</summary>
    public IEnumerable<MoveOption> Expand(SiteMap map, Pose pose, MotionContext ctx) {
        // shk：多层：按全局格号求本层坐标，邻居只在同一层内找（层基址 + 本层格号）；单层图层基址为 0，与改造前一致【迁移方案§2.3.10】
        int local = map.LocalOf(pose.CellIdx), layerBase = pose.CellIdx - local;
        int x = local % map.Width;
        int y = local / map.Width;
        var src = map.Cells[pose.CellIdx];

        foreach (var (dx, dy, newAxis) in Directions) {
            int nx = x + dx, ny = y + dy;
            // yzc: 修正旧版只判下界的隐患：同时检查右 / 下边界，避免行尾换行串格
            if (nx < 0 || ny < 0 || nx >= map.Width || ny >= map.Height) continue;
            int nextIdx = layerBase + ny * map.Width + nx;
            var dst = map.Cells[nextIdx];
            if (!IsMoveAllowed(src, dst, newAxis, ctx.Load)) continue;   // yzc: 载货补全：按本车载货判通行

            var kind = pose.Axis == newAxis ? MoveKind.MoveStraight : MoveKind.Turn90;
            yield return new MoveOption(new Pose(pose.Layer, nextIdx, newAxis), new MoveAction(kind, pose.Axis, newAxis));
        }

        // shk：换层：车在提升机某层出入口格上时，可乘提升机到它在其它层的出入口格（ChangeLayer，原地换层不换轴）；
        // shk：耗时 = 固定 + 层差 × 每层秒数；提升机不能载载货车时（CarriesLoaded = false，用户确认），载货车不给换层动作【迁移方案§2.3.10】
        foreach (var (lift, cells) in LiftsAt(map, pose.CellIdx)) {
            if (ctx.Load == LoadState.Loaded && !lift.CarriesLoaded) continue;
            int fromLayer = map.LayerOf(pose.CellIdx);
            foreach (var to in cells) {
                int toLayer = map.LayerOf(to);
                if (toLayer == fromLayer || map.Cells[to].Type == CellType.Wall) continue;
                int span = Math.Abs(LayerIndex(map, toLayer) - LayerIndex(map, fromLayer));
                yield return new MoveOption(new Pose(toLayer, to, pose.Axis),
                    new MoveAction(MoveKind.ChangeLayer, pose.Axis, pose.Axis, FixedSec: lift.LiftFixedSec + span * lift.LiftSecPerLayer));
            }
        }
    }

    // shk：每张地图的"格 → 跨层提升机"索引（只收成员格分布在 2 层及以上的提升机；同层多口提升机不产生换层动作）【迁移方案§2.3.10】
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SiteMap, Dictionary<int, List<(FacilityResource Lift, int[] Cells)>>> LiftIndex = new();

    private static IReadOnlyList<(FacilityResource Lift, int[] Cells)> LiftsAt(SiteMap map, int cell) {
        if (map.Facilities is not { Count: > 0 }) return Array.Empty<(FacilityResource, int[])>();
        var idx = LiftIndex.GetValue(map, m => {
            var d = new Dictionary<int, List<(FacilityResource, int[])>>();
            foreach (var f in m.Facilities!.Where(f => f.Kind == ResourceKind.Lift)) {
                var cells = f.Cells.Where(c => m.HasLayer(c.Layer)).Select(c => m.GlobalOf(c.Layer, c.CellIdx)).Distinct().ToArray();
                if (cells.Select(m.LayerOf).Distinct().Count() < 2) continue;
                foreach (var c in cells) {
                    if (!d.TryGetValue(c, out var list)) d[c] = list = new();
                    list.Add((f, cells));
                }
            }
            return d;
        });
        return idx.TryGetValue(cell, out var l) ? l : Array.Empty<(FacilityResource, int[])>();
    }

    private static int LayerIndex(SiteMap map, int layer) => map.Layers is { Count: > 0 } ls ? IndexOf(ls, layer) : 0;
    private static int IndexOf(IReadOnlyList<int> ls, int v) { for (int i = 0; i < ls.Count; i++) if (ls[i] == v) return i; return 0; }

    /// <summary>
    /// yzc: 通行规则：1) 源格是货位只能沿 Cross 轴出；2) Wall 禁止；3) Road 四向可进；
    /// yzc: 4) Lane 有默认轴则按轴进，无则四向；5) 货位只能沿 Cross 轴进；6) 出入口按四向处理；
    /// yzc: 7) 载货补全：载货车不得驶入场地配置的载货禁入格（CellMeta.LoadedNoEntry）。
    /// </summary>
    private static bool IsMoveAllowed(CellMeta src, CellMeta dst, TravelAxis moveAxis, LoadState load) {
        if (dst.Type == CellType.Wall) return false;
        // yzc: 货位 / 充电位内不能横向行驶，只能沿 Cross 轴进出
        if (src.Type is CellType.Cell or CellType.Charger && moveAxis != TravelAxis.Cross) return false;
        return CanEnterCell(dst, moveAxis, load);
    }

    // yzc: 目标格静态可入规则（Expand 与 CanEnterPose 共用，保证一致）
    private static bool CanEnterCell(CellMeta dst, TravelAxis axis, LoadState load) => (load != LoadState.Loaded || !dst.LoadedNoEntry) && dst.Type switch {
        CellType.Road => true,
        CellType.Lane => dst.DefaultAxis is null || dst.DefaultAxis.Value == axis,
        CellType.Cell => axis == TravelAxis.Cross,
        CellType.Charger => axis == TravelAxis.Cross,   // yzc: 充电位按货位规则：只能沿 Cross 轴进
        CellType.Inbound => true,
        CellType.Outbound => true,
        _ => false,
    };

    /// <summary>
    /// yzc: 唯一耗时来源（方案 §5.1）：直行 = 基础 + 起步加速 + 停车减速；
    /// yzc: 转向前必须停车、转完重新起步，所以 Turn90 总含一次加速，非静止起步则补一次减速；最后乘单车倍率。
    /// yzc: 载货补全：基础耗时按 (动作, 轴, 载货) 取档——直行用动作的目标轴（无则当前轴）与载货；转向用载货。
    /// </summary>
    public TimeSpan GetDuration(MoveAction action, MotionContext ctx) {
        // yzc: Wait 返回 0，由内核按 1 拍处理
        if (action.Kind == MoveKind.Wait) return TimeSpan.Zero;
        // shk：换层等带固定耗时的动作：按提升机参数算好的秒数，不乘单车倍率、不计加减速【迁移方案§2.3.10】
        if (action.FixedSec is double fixedSec) return TimeSpan.FromSeconds(fixedSec);

        int load = (int)(action.FromLoad ?? ctx.Load);
        double sec;
        if (action.Kind == MoveKind.Turn90)
        {
            sec = _turn90Sec[load] + _accelExtraSec
                  + (ctx.FromStandstill ? 0 : _decelExtraSec)
                  + (action.StopAtEnd ? _decelExtraSec : 0);
        }
        else
        {
            sec = _straightSec[(int)(action.ToAxis ?? ctx.Axis), load]
                  + (ctx.FromStandstill ? _accelExtraSec : 0)
                  + (action.StopAtEnd ? _decelExtraSec : 0);
        }
        return TimeSpan.FromSeconds(sec * ctx.TimingMultiplier);
    }

    /// <summary>yzc: 静态可入性（不看他车）：与 Expand 的目标格规则一致；载货补全：载货车不得进入载货禁入格。</summary>
    public bool CanEnterPose(SiteMap map, Pose pose, TravelAxis enterAxis, LoadState load) {
        if (pose.CellIdx < 0 || pose.CellIdx >= map.Cells.Count) return false;
        var dst = map.Cells[pose.CellIdx];
        return dst.Type != CellType.Wall && CanEnterCell(dst, enterAxis, load);
    }

    /// <summary>yzc: 运动占格：直行 / 转向占 {起点, 终点}，其他动作只占起点格（方案 §5.4）。</summary>
    // shk：换层（ChangeLayer）占 {起点层出入口, 终点层出入口} 两格（两层都算占用，宁可多占）；起终点同格时只占一格（与改造前同）【迁移方案§2.3.10】
    public IReadOnlyList<int> Footprint(Pose from, Pose to, MoveAction action) =>
        action.Kind is MoveKind.MoveStraight or MoveKind.Turn90 || action.Kind == MoveKind.ChangeLayer && from.CellIdx != to.CellIdx
            ? new[] { from.CellIdx, to.CellIdx }
            : new[] { from.CellIdx };

    /// <summary>yzc: 避让候选（方案 §11.1）：四向车实现见 FourWayEvasionGenerator（母轨半径 → 跳轨点 → 换层口）。</summary>
    public IReadOnlyList<EvasionCandidate> GenerateEvasionCandidates(SiteMap map, EvasionRequest request) =>
        FourWayEvasionGenerator.Generate(this, map, request);
}
