using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;

namespace Kean.Domain.Kernel.Strategies.Trial;

// 锁外只读试算服务。
//      内核 PathPlanner/PlanningView 是 internal 且引用活状态，不能搬到线程池。
//      本实现只读一份不可变 StrategySnapshot：他车有效计划投影（OccupancyWindow，来自 SiteSnapshot.Routes 的公开预约窗）+ 静止车/隔离格永久占用，
//      在此之上做时空 A*（移动/停靠两种到达、等待 1 拍），动作展开与耗时全部复用车型适配器 IVehicleAdapter。
//      无副作用：不消耗路线序号、不写预约、不改车辆状态；同快照同输入同输出。
//      与内核正式规划的差异：不做稀缺度等待加权（只求最短时长 TotalDuration），不做内核 SIPP 安全区间剪枝；
//      正式提交仍由内核以最新状态重新规划，试算路线不复用为提交路线。

/// <summary>动作能耗模型：E = P(MoveKind, Load) × 秒 / 3600（Wh）。</summary>
public static class EnergyModel
{
    public static double ActionWh(MoveKind? kind, LoadState load, double seconds, PowerTable p)
    {
        double w = kind switch
        {
            null or MoveKind.Wait => p.WaitW,
            MoveKind.MoveStraight => load == LoadState.Loaded ? p.MoveLoadedW : p.MoveEmptyW,
            MoveKind.Turn90 or MoveKind.Turn180 => p.TurnW,
            MoveKind.PickUp or MoveKind.DropOff => p.PickDropW,
            MoveKind.ChangeLayer => p.ChangeLayerW,
            _ => p.MoveLoadedW,   // 未知动作取保守上界
        };
        return w * seconds / 3600.0;
    }
}

/// <summary>
/// 静态路线查表（到桩能耗 / 充电选桩用）：只与地图、车型、起点位姿、载货高度有关，不含动态占用，一次会话一份、跨轮共用。
/// 每个起点位姿一次算出到本层全部格的最短拍数与能耗；跨层 = 起点 → 梯口 + 乘梯 + 目标层出口 → 目标。
/// 时长与 SnapshotTrialPlanner 的静态搜索一致（同一车型展开、同一拍数量化），只是去掉静态场景用不到的时间 / 等待状态。
/// </summary>
public sealed class StaticReachTable(SiteMap map, PowerTable power, bool allowChangeLayer)
{
    private const int MaxFields = 1024;   // 每张表约 50 KB；超出整体清空重建，防止长期运行内存无界增长
    private sealed record Field(int[] Ticks, double[] Wh);
    private readonly Dictionary<(string ModelId, Pose From, MotionContext Ctx), Field> _fields = new();
    private readonly object _lock = new();
    private readonly HashSet<int> _lifts = map.LiftCells();

    /// <summary>从 from 到 goal 的静态最短时长与能耗；不可达返回 Infeasible</summary>
    public TrialResult Query(IVehicleAdapter model, Pose from, PoseGoal goal, MotionContext ctx, int startTick, double tickMs)
    {
        lock (_lock)
        {
            var first = FieldOf(model, from, ctx, tickMs);
            if (from.Layer == goal.Layer)
            {
                var b = Best(first, goal);
                return Result(b.Ticks, b.Wh, new Pose(goal.Layer, goal.CellIdx, b.Axis), from, startTick);
            }
            int bestTicks = int.MaxValue;
            double bestWh = 0;
            var bestPose = from;
            if (allowChangeLayer)
            {
                var rideCtx = ctx with { Axis = from.Axis, FromStandstill = true };
                foreach (var f in map.Facilities ?? Array.Empty<FacilityResource>())
                {
                    if (f.Kind != ResourceKind.Lift || !f.Cells.Any(c => c.Layer == goal.Layer)) continue;
                    foreach (var c in f.Cells)
                    {
                        if (c.Layer != from.Layer) continue;
                        int s = map.GlobalOf(from.Layer, c.CellIdx);
                        var l1 = Best(first, new PoseGoal(from.Layer, s));
                        if (l1.Ticks == int.MaxValue) continue;
                        foreach (var opt in model.Expand(map, new Pose(from.Layer, s, from.Axis), rideCtx))
                        {
                            if (opt.Action.Kind != MoveKind.ChangeLayer || opt.Next.Layer != goal.Layer) continue;
                            int ride = SnapshotTrialPlanner.Quantize(model.GetDuration(opt.Action, rideCtx), tickMs);
                            var l2 = Best(FieldOf(model, new Pose(goal.Layer, opt.Next.CellIdx, l1.Axis), ctx, tickMs), goal);   // 换层不换轴
                            if (l2.Ticks == int.MaxValue || l1.Ticks + ride + l2.Ticks >= bestTicks) continue;
                            bestTicks = l1.Ticks + ride + l2.Ticks;
                            bestWh = l1.Wh + EnergyModel.ActionWh(MoveKind.ChangeLayer, ctx.Load, ride * tickMs / 1000.0, power) + l2.Wh;
                            bestPose = new Pose(goal.Layer, goal.CellIdx, l2.Axis);
                        }
                    }
                }
            }
            return Result(bestTicks, bestWh, bestPose, from, startTick);
        }
    }

    private static TrialResult Result(int ticks, double wh, Pose end, Pose from, int startTick) => ticks == int.MaxValue
        ? new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "静态不可达")
        : new TrialResult(TrialStatus.Ok, ticks, startTick + ticks, end, wh, 0);

    private int Id(int cell, TravelAxis axis, bool stopped) => map.LocalOf(cell) * 4 + (axis == TravelAxis.Main ? 0 : 2) + (stopped ? 1 : 0);

    private (int Ticks, double Wh, TravelAxis Axis) Best(Field f, PoseGoal goal)
    {
        (int Ticks, double Wh, TravelAxis Axis) best = (int.MaxValue, 0, TravelAxis.Main);
        foreach (var axis in new[] { TravelAxis.Main, TravelAxis.Cross })
        {
            int i = Id(goal.CellIdx, axis, true);
            if (f.Ticks[i] < best.Ticks && goal.Accepts(new Pose(goal.Layer, goal.CellIdx, axis))) best = (f.Ticks[i], f.Wh[i], axis);
        }
        return best;
    }

    private Field FieldOf(IVehicleAdapter model, Pose from, MotionContext baseCtx, double tickMs)
    {
        baseCtx = baseCtx with { Axis = from.Axis, FromStandstill = true };
        var key = (model.ModelId, from, baseCtx);
        if (_fields.TryGetValue(key, out var hit)) return hit;

        int n = map.LayerSize * 4;
        var ticks = new int[n];
        Array.Fill(ticks, int.MaxValue);
        var wh = new double[n];
        var done = new bool[n];
        var open = new PriorityQueue<(int Cell, TravelAxis Axis, bool Stopped), (int, int)>();
        int seq = 0;
        ticks[Id(from.CellIdx, from.Axis, true)] = 0;
        open.Enqueue((from.CellIdx, from.Axis, true), (0, seq++));
        while (open.TryDequeue(out var cur, out _))
        {
            int i = Id(cur.Cell, cur.Axis, cur.Stopped);
            if (done[i]) continue;
            done[i] = true;
            if (cur.Cell != from.CellIdx && _lifts.Contains(cur.Cell)) continue;   // 提升机格只能乘梯，不能穿过去
            var pose = new Pose(from.Layer, cur.Cell, cur.Axis);
            var ctx = baseCtx with { Axis = cur.Axis, FromStandstill = cur.Stopped };
            foreach (var opt in model.Expand(map, pose, ctx))
            {
                if (opt.Action.Kind == MoveKind.ChangeLayer || opt.Next.Layer != from.Layer) continue;
                foreach (bool stop in new[] { true, false })
                {
                    var action = opt.Action with { StopAtEnd = stop };
                    int dur = SnapshotTrialPlanner.Quantize(model.GetDuration(action, ctx), tickMs);
                    int j = Id(opt.Next.CellIdx, opt.Next.Axis, stop);
                    if (ticks[i] + dur >= ticks[j]) continue;
                    ticks[j] = ticks[i] + dur;
                    wh[j] = wh[i] + EnergyModel.ActionWh(action.Kind, baseCtx.Load, dur * tickMs / 1000.0, power);
                    open.Enqueue((opt.Next.CellIdx, opt.Next.Axis, stop), (ticks[j], seq++));
                }
            }
        }
        if (_fields.Count >= MaxFields) _fields.Clear();
        return _fields[key] = new Field(ticks, wh);
    }
}

public sealed class SnapshotTrialPlanner : ITrialPlanner
{
    private readonly StaticReachTable? _reach;   // 静态路线查表（执行器持有、跨轮共用）；未传入时静态估算仍走原搜索
    private readonly CancellationToken _stop;    // 停机时中断计算（每次估算 / 搜索开始前检查）
    private readonly SiteMap _map;
    private readonly IReadOnlyDictionary<string, IVehicleAdapter> _models;
    private readonly StrategySnapshot _snap;
    private readonly PowerTable _power;
    private readonly Dictionary<int, StrategyVehicle> _vehicles;
    // 换层开关（StrategyConfig.Layer.AllowChangeLayer）；构造时未传配置按 false
    private readonly bool _allowChangeLayer;
    private readonly HashSet<int> _lifts;
    // (层,格) → 他车占用窗；格键带层号，不同层同号格互不干扰（要求 2）
    private readonly Dictionary<long, List<OccupancyWindow>> _windows = new();
    private readonly HashSet<long> _blocked = new();
    private readonly List<OccupancyWindow> _forever = new();   // 没有结束时间的占用（停着的车、行驶车的终点）
    // 静态跳数缓存（反向 BFS，按目标格），线程安全：只读快照 + 锁保护的缓存
    private readonly Dictionary<long, int[]> _hops = new();
    private readonly object _hopLock = new();
    private const int Unreachable = int.MaxValue / 4;

    public SnapshotTrialPlanner(SiteMap map, IReadOnlyDictionary<string, IVehicleAdapter> models, StrategySnapshot snap, PowerTable? power = null,
        StrategyConfig? cfg = null, StaticReachTable? reach = null, CancellationToken stop = default)
    {
        _reach = reach;
        _stop = stop;
        // 新增可选参数 cfg：仅用来读换层开关；调用方（DispatchCoordinator.PlannerFor）需传入 _cfg 才会启用跨层试算，不传即 false
        _allowChangeLayer = cfg?.Layer.AllowChangeLayer ?? false;
        _lifts = map.LiftCells();
        if (map.BuildId != snap.BuildId)
            throw new ArgumentException($"试算地图 BuildId={map.BuildId} 与快照 BuildId={snap.BuildId} 不一致，同一轮混用即整轮作废");
        _map = map;
        _models = models;
        _snap = snap;
        _power = power ?? new PowerTable();
        _vehicles = snap.Vehicles.ToDictionary(v => v.RmsId);
        foreach (var w in snap.Occupancy)
        {
            var k = Key(w.Layer, w.CellIdx);
            if (!_windows.TryGetValue(k, out var l)) _windows[k] = l = new List<OccupancyWindow>();
            l.Add(w);
            if (w.To == Tick.Forever) _forever.Add(w);
        }
        foreach (var c in snap.BlockedCells) _blocked.Add(Key(map.LayerOf(c), c));   // 隔离格是全局格号，按它所在层登记
    }

    private static long Key(int layer, int cell) => ((long)layer << 32) | (uint)cell;

    public static int Quantize(TimeSpan ts, double tickMs) => Math.Max(1, (int)Math.Ceiling(ts.TotalMilliseconds / tickMs - 1e-9));

    #region ITrialPlanner

    public TrialResult Plan(int rmsId, Pose from, PoseGoal goal, MotionContext ctx, int startTick, SearchLimit limit)
    {
        var v = _vehicles[rmsId];
        return Search(Model(v.ModelId), rmsId, from, startTick, goal, ctx with { TimingMultiplier = v.TimingMultiplier }, null, limit.MaxNodes, true);
    }

    public TrialResult StaticDuration(string modelId, double multiplier, Pose from, PoseGoal goal, MotionContext ctx, SearchLimit limit) =>
        _reach?.Query(Model(modelId), from, goal, ctx with { TimingMultiplier = multiplier }, _snap.NowTick, _snap.TickMs)
        ?? Search(Model(modelId), -1, from, _snap.NowTick, goal, ctx with { TimingMultiplier = multiplier }, null, limit.MaxNodes, false);

    public JobTrialResult PlanJob(JobTrialRequest r, SearchLimit limit)
    {
        var v = _vehicles[r.RmsId];
        var model = Model(v.ModelId);
        double mult = v.TimingMultiplier;
        // 倍率只应用一次：适配器 GetDuration 已乘 ctx.TimingMultiplier（IVehicleAdapter.cs:157），这里不再乘
        var before = r.BeforePickup with { TimingMultiplier = mult };
        var after = r.AfterPickup with { TimingMultiplier = mult };
        int tpick = ServiceTicks(model, MoveKind.PickUp, before, LoadState.Empty, LoadState.Loaded);
        int tdrop = ServiceTicks(model, MoveKind.DropOff, after, LoadState.Loaded, LoadState.Empty);

        // 段1：终点"虚拟永久窗"在私有草稿里改为"取货停留 Tpick 后离开"，不改全场预约
        var s1 = Search(model, r.RmsId, r.From, r.StartTick, r.Pickup, before, tpick, limit.MaxNodes, true);
        if (s1.Status != TrialStatus.Ok)
            return new JobTrialResult(s1.Status, 0, r.From, 0, s1.NodesUsed, "段1:" + s1.Reason, s1.InWay);

        // 段2：起点 = 段1 终点位姿；起点拍 = 段1 到达拍 + Tpick；使用取货后的 Height/Load；合计节点不额外获得隐藏预算
        int start2 = s1.ArrivalTick + tpick;
        var s2 = Search(model, r.RmsId, s1.EndPose, start2, r.Dropoff, after with { Axis = s1.EndPose.Axis, FromStandstill = true },
            null, Math.Max(0, limit.MaxNodes - s1.NodesUsed), true);
        int nodes = s1.NodesUsed + s2.NodesUsed;
        if (s2.Status != TrialStatus.Ok)
            return new JobTrialResult(s2.Status, 0, s1.EndPose, 0, nodes, "段2:" + s2.Reason, s2.InWay);

        // 卸货停留之后车留在终点：段2 的终点永久窗已在 Search(dwell=null) 中校验
        double sec(int ticks) => ticks * _snap.TickMs / 1000.0;
        double e = s1.EnergyWh + s2.EnergyWh
                   + EnergyModel.ActionWh(MoveKind.PickUp, LoadState.Empty, sec(tpick), _power)
                   + EnergyModel.ActionWh(MoveKind.DropOff, LoadState.Loaded, sec(tdrop), _power);
        int completion = s2.ArrivalTick + tdrop;
        return new JobTrialResult(TrialStatus.Ok, completion, s2.EndPose, e, nodes);
    }

    public long? LowerBoundTicks(int rmsId, Pose from, PoseGoal goal, LoadState load)
    {
        _stop.ThrowIfCancellationRequested();
        var v = _vehicles[rmsId];
        var model = Model(v.ModelId);
        // 有静态查表时用真实最短时长作下界（含到梯 / 出梯 / 转弯）：跨层车不再只算乘梯而排到同层近车前面
        if (_reach is not null)
        {
            var r = _reach.Query(model, from, goal, new MotionContext(from.Axis, v.Context.Height, load, true, v.TimingMultiplier), _snap.NowTick, _snap.TickMs);
            return r.Status == TrialStatus.Ok ? r.DurationTicks : null;
        }
        // 跨层：下界 = 最快一台提升机的乘梯拍数（两条腿的行驶下界取 0，仍是真下界）；不允许换层或无提升机 → 不可达
        if (goal.Layer != from.Layer)
            return CrossLayerLowerBound(model, v.TimingMultiplier, v.Context.Height, load, from.Layer, goal.Layer, from.Axis);
        int hops = Hops(goal.Layer, goal.CellIdx)[from.CellIdx];
        if (hops >= Unreachable) return null;
        return (long)hops * MinCellTicks(model, v.TimingMultiplier, v.Context.Height, load);
    }

    public long? JobLowerBoundTicks(JobTrialRequest r)
    {
        var v = _vehicles[r.RmsId];
        var model = Model(v.ModelId);
        var a = LowerBoundTicks(r.RmsId, r.From, r.Pickup, LoadState.Empty);
        if (a is null) return null;
        var before = r.BeforePickup with { TimingMultiplier = v.TimingMultiplier };
        var after = r.AfterPickup with { TimingMultiplier = v.TimingMultiplier };
        long mid;   // 载货段下界
        if (r.Dropoff.Layer != r.Pickup.Layer)
        {
            // 取货层 ≠ 卸货层：载货段下界 = 载货车可乘的最快提升机乘梯拍数；无则不可达
            var cross = CrossLayerLowerBound(model, v.TimingMultiplier, after.Height, LoadState.Loaded, r.Pickup.Layer, r.Dropoff.Layer, TravelAxis.Main);
            if (cross is null) return null;
            mid = cross.Value;
        }
        else
        {
            int h2 = Hops(r.Dropoff.Layer, r.Dropoff.CellIdx)[r.Pickup.CellIdx];
            if (h2 >= Unreachable) return null;
            mid = (long)h2 * MinCellTicks(model, v.TimingMultiplier, after.Height, LoadState.Loaded);
        }
        return checked(a.Value + ServiceTicks(model, MoveKind.PickUp, before, LoadState.Empty, LoadState.Loaded)
                       + mid
                       + ServiceTicks(model, MoveKind.DropOff, after, LoadState.Loaded, LoadState.Empty));
    }

    #endregion

    /// <summary>取/放货停留拍数：适配器 GetDuration(PickUp/DropOff, ctx)（已含倍率），量化到拍。</summary>
    public int ServiceTicks(IVehicleAdapter model, MoveKind kind, MotionContext ctx, LoadState fromLoad, LoadState toLoad) =>
        Quantize(model.GetDuration(new MoveAction(kind, FromLoad: fromLoad, ToLoad: toLoad), ctx with { FromStandstill = true }), _snap.TickMs);

    private IVehicleAdapter Model(string modelId) =>
        _models.TryGetValue(modelId, out var m) ? m : throw new ArgumentException($"未知车型 {modelId}");

    // 单格最小量化耗时（两轴滚动直行取最小），作为启发/下界；量化单调，故为真下界
    private int MinCellTicks(IVehicleAdapter model, double mult, HeightState height, LoadState load)
    {
        int best = int.MaxValue;
        foreach (var axis in Enum.GetValues<TravelAxis>())
        {
            var ctx = new MotionContext(axis, height, load, false, mult);
            best = Math.Min(best, Quantize(model.GetDuration(new MoveAction(MoveKind.MoveStraight, axis, axis), ctx), _snap.TickMs));
        }
        return Math.Max(1, best);
    }

    // 反向 BFS 跳数（排除墙格）。四向网格无向，跳数作为格距下界；有向/加权/跨层图需改反向 Dijkstra（粗筛）
    private int[] Hops(int layer, int goalCell)
    {
        var k = Key(layer, goalCell);
        lock (_hopLock)
        {
            if (_hops.TryGetValue(k, out var cached)) return cached;
        }
        var dist = Flood(goalCell, null);
        lock (_hopLock) { _hops[k] = dist; }
        return dist;
    }

    /// <summary>
    /// 避开本层停着不动的车（占用从 startTick 或更早开始、永久）和隔离格的跳数；本层没有这样的格返回 null，用静态跳数即可。
    /// 出发格和目标格不算墙：车就在出发格上；目标格能不能停由终点判断决定
    /// </summary>
    private int[]? Detour(int selfRms, int startTick, Pose from, PoseGoal goal)
    {
        HashSet<int>? parked = null;
        foreach (var w in _forever)
            if (w.RmsId != selfRms && w.Layer == goal.Layer && w.From <= startTick) (parked ??= new()).Add(w.CellIdx);
        foreach (int c in _snap.BlockedCells)
            if (_map.LayerOf(c) == goal.Layer) (parked ??= new()).Add(c);
        if (parked is null) return null;
        parked.Remove(from.CellIdx);
        parked.Remove(goal.CellIdx);
        return parked.Count == 0 ? null : Flood(goal.CellIdx, parked);
    }

    /// <summary>从目标格反向铺开的跳数，walls = 另外不能走的格</summary>
    private int[] Flood(int goalCell, HashSet<int>? walls)
    {
        var dist = new int[_map.Cells.Count];
        Array.Fill(dist, Unreachable);
        var q = new Queue<int>();
        dist[goalCell] = 0;
        q.Enqueue(goalCell);
        // 图：格号是全局格号，按本层格号求坐标、邻居只在同层找（层基址 + 本层格号）；单层图层基址为 0
        int layerBase = goalCell - _map.LocalOf(goalCell);
        while (q.Count > 0)
        {
            int c = q.Dequeue();
            int local = _map.LocalOf(c);
            int x = local % _map.Width, y = local / _map.Width;
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= _map.Width || ny >= _map.Height) continue;
                int n = layerBase + ny * _map.Width + nx;
                if (_map.Cells[n].Type == CellType.Wall || dist[n] != Unreachable || walls?.Contains(n) == true) continue;
                dist[n] = dist[c] + 1;
                q.Enqueue(n);
            }
        }
        return dist;
    }

    /// <summary>别的车谁一直停在、或要一直停到这一格</summary>
    private IEnumerable<int> Parked(int selfRms, int layer, int cell) =>
        _windows.TryGetValue(Key(layer, cell), out var l) ? l.Where(w => w.RmsId != selfRms && w.To == Tick.Forever).Select(w => w.RmsId).Distinct() : [];

    // 一台车要去各处最少得穿过哪几台停着的车；同一台车只找一次，从同一片能随便走的地方出发的单都用它，不然坏车后面几百张单每张都找一遍
    private readonly List<(int Rms, LoadState Load, HeightState Height, Dictionary<Pose, List<int>> Cars)> _crossed = new();

    /// <summary>走不通时是哪几台车挡着。空 = 不是车挡的（隔离、没有这条路）；null = 不用穿过谁，只是时间上错不开，等等就好</summary>
    private IReadOnlyList<int>? InWay(IVehicleAdapter model, int selfRms, Pose from, PoseGoal goal, MotionContext ctx)
    {
        Dictionary<Pose, List<int>>? cars;
        lock (_crossed)
        {
            cars = _crossed.FirstOrDefault(x => (x.Rms, x.Load, x.Height) == (selfRms, ctx.Load, ctx.Height) && x.Cars.GetValueOrDefault(from) is { Count: 0 }).Cars;
            if (cars is null) _crossed.Add((selfRms, ctx.Load, ctx.Height, cars = Crossed(model, selfRms, from, ctx)));
        }
        var by = Enum.GetValues<TravelAxis>().Select(a => new Pose(goal.Layer, goal.CellIdx, a)).Where(goal.Accepts).Select(p => cars.GetValueOrDefault(p)).OfType<List<int>>().MinBy(x => x.Count);
        return by is null ? [] : by.Count > 0 ? by : null;
    }

    /// <summary>按车能走的动作从 from 走遍本层，可以穿过停着的车：到每个位置最少要穿过哪几台。隔离的格不能过，坏车脚下被隔离的算车挡的</summary>
    private Dictionary<Pose, List<int>> Crossed(IVehicleAdapter model, int selfRms, Pose from, MotionContext baseCtx)
    {
        var done = new Dictionary<Pose, List<int>>();
        var open = new PriorityQueue<(Pose At, List<int> Cars), (int, int)>();
        int seq = 0;
        open.Enqueue((from, []), (0, seq++));
        while (open.TryDequeue(out var cur, out _))
        {
            if (!done.TryAdd(cur.At, cur.Cars)) continue;
            if (cur.At.CellIdx != from.CellIdx && _lifts.Contains(cur.At.CellIdx)) continue;   // 提升机格只能乘梯，不能穿过去
            foreach (var opt in model.Expand(_map, cur.At, baseCtx with { Axis = cur.At.Axis, FromStandstill = true }))
            {
                if (opt.Action.Kind == MoveKind.ChangeLayer || opt.Next.Layer != from.Layer || done.ContainsKey(opt.Next)) continue;
                var cars = cur.Cars;
                bool closed = false;
                foreach (int c in model.Footprint(cur.At, opt.Next, opt.Action).Where(c => c != from.CellIdx))
                {
                    var by = Parked(selfRms, from.Layer, c).ToList();
                    if (by.Count > 0) cars = cars.Union(by).ToList();
                    else if (_blocked.Contains(Key(from.Layer, c))) closed = true;
                }
                if (!closed) open.Enqueue((opt.Next, cars), (cars.Count, seq++));
            }
        }
        return done;
    }

    // [a,b) 内该格是否不与他车投影冲突；冲突时给出最晚的阻塞结束拍（Forever=永久）
    private bool IsFree(int selfRms, int layer, int cell, int a, int b, bool useProjection, out int blockedUntil)
    {
        blockedUntil = a;
        if (!useProjection) return true;
        var k = Key(layer, cell);
        // 隔离、停用只禁止开进去：车已经停在里面的，试算它要能开出来（和内核一样）
        if (_blocked.Contains(k) && _vehicles[selfRms].Pose.CellIdx != cell) { blockedUntil = Tick.Forever; return false; }
        bool free = true;
        if (_windows.TryGetValue(k, out var list))
        {
            foreach (var w in list)
            {
                if (w.RmsId == selfRms) continue;   // 每辆候选车用自己的视图试算（否则起点被自身占用挡住，硬约束）
                int to = w.To == Tick.Forever ? Tick.Forever : Tick.AddSaturating(w.To, _snap.MinFollowGapTicks);
                if (Tick.Overlaps(a, b, w.From, to)) { free = false; blockedUntil = Math.Max(blockedUntil, to); }
            }
        }
        return free;
    }

    private sealed class Node
    {
        public int Cell;
        public TravelAxis Axis;
        public bool Stopped;
        public int T;
        public int Parent = -1;
        public MoveKind? Kind;     // 进入本节点的动作（null=起点）
        public int ActionTicks;
    }

    /// <summary>
    /// 时空 A*：代价 = 到达拍（最短时长），启发 = 跳数 × 单格最小拍（可采纳）。
    ///      dwell=null：终点须从到达起永久空闲（最终停靠）；dwell=n：终点只需空闲 n 拍（取货停留后离开）。
    ///      节点超限 → Unknown；超出时域/终点被永久占用/静态不可达 → Infeasible（分开记原因）。
    /// </summary>
    private TrialResult Search(IVehicleAdapter model, int selfRms, Pose from, int startTick, PoseGoal goal, MotionContext baseCtx,
        int? dwell, int maxNodes, bool useProjection)
    {
        _stop.ThrowIfCancellationRequested();
        // 跨层：换层开关为 false 时原样判不可行；为 true 时走 SearchCrossLayer（腿1 + 乘梯 + 腿2，每条腿仍是同层 Search）
        if (goal.Layer != from.Layer)
            return SearchCrossLayer(model, selfRms, from, startTick, goal, baseCtx, dwell, maxNodes, useProjection);
        var hops = Hops(goal.Layer, goal.CellIdx);
        if (hops[from.CellIdx] >= Unreachable)
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "拓扑不可达", []);
        // 最终停靠的终点存在他车永久窗（静止他车/他车路线终点/隔离）→ [到达,∞) 必然重叠，确定不可行，不做无效搜索
        //      取货停留（dwell 有值）时，永久窗已开始则同样不可行
        if (useProjection && FirstForeverStart(selfRms, goal.Layer, goal.CellIdx) is int fs && (dwell is null || fs <= startTick))
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "终点被永久占用", Parked(selfRms, goal.Layer, goal.CellIdx).ToList());

        // 别的车从现在起一直停着的格，这次搜索里永远进不去，当墙处理：通路被停车堵死时立刻判不可行，
        // 不用把整段时域搜完才放弃；没堵死时按绕行后的真实距离估算，也少走弯路
        if (useProjection && Detour(selfRms, startTick, from, goal) is { } detour)
        {
            hops = detour;
            if (hops[from.CellIdx] >= Unreachable)
                return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "通路被停着的车堵住", InWay(model, selfRms, from, goal, baseCtx));
        }

        int minCell = MinCellTicks(model, baseCtx.TimingMultiplier, baseCtx.Height, baseCtx.Load);
        int horizon = (int)Math.Min((long)Tick.Forever - 2, (long)startTick + _snap.PlanHorizonTicks);
        // 这一拍以后别的车都不再变化：再等也不会有新路，同一位姿只有最早到的那次有用，不必按时间一拍一拍推下去
        int steady = useProjection ? SteadyFrom(selfRms, from.Layer, startTick) : startTick;
        var nodes = new List<Node>();
        var open = new PriorityQueue<int, (long F, int T, int Cell, int Axis, int Stopped, int Seq)>();
        var closed = new HashSet<(int, TravelAxis, bool, int)>();
        int seq = 0;
        void Push(Node n)
        {
            nodes.Add(n);
            long h = (long)hops[n.Cell] * minCell;
            open.Enqueue(nodes.Count - 1, (n.T + h, n.T, n.Cell, (int)n.Axis, n.Stopped ? 0 : 1, seq++));
        }
        Push(new Node { Cell = from.CellIdx, Axis = from.Axis, Stopped = true, T = startTick });

        int expanded = 0;
        bool horizonHit = false;
        while (open.TryDequeue(out int idx, out _))
        {
            var cur = nodes[idx];
            if (!closed.Add((cur.Cell, cur.Axis, cur.Stopped, Math.Min(cur.T, steady)))) continue;
            var pose = new Pose(from.Layer, cur.Cell, cur.Axis);
            if (cur.Stopped && goal.Accepts(pose))
            {
                int end = dwell is int d ? Tick.AddSaturating(cur.T, d) : Tick.Forever;
                if (IsFree(selfRms, from.Layer, cur.Cell, cur.T, end, useProjection, out _))
                    return Finish(nodes, idx, startTick, pose, baseCtx.Load, expanded);
            }
            if (cur.Cell != from.CellIdx && _lifts.Contains(cur.Cell)) continue;   // 提升机格只能乘梯，不能穿过去
            if (++expanded > maxNodes)
                return new TrialResult(TrialStatus.Unknown, 0, startTick, from, 0, expanded - 1, "搜索节点预算截断");
            if (cur.T >= horizon) { horizonHit = true; continue; }

            // 等待 1 拍（只能在停稳状态下等待），占用当前格
            if (cur.Stopped && cur.T < steady && IsFree(selfRms, from.Layer, cur.Cell, cur.T, cur.T + 1, useProjection, out _))
                Push(new Node { Cell = cur.Cell, Axis = cur.Axis, Stopped = true, T = cur.T + 1, Parent = idx, Kind = MoveKind.Wait, ActionTicks = 1 });

            var ctx = baseCtx with { Axis = cur.Axis, FromStandstill = cur.Stopped };
            foreach (var opt in model.Expand(_map, pose, ctx))
            {
                // 同层搜索不乘梯：车在提升机口时模型会给出 ChangeLayer 邻居（别层格），这里跳过，换层只由 SearchCrossLayer 显式组合；无提升机的地图不会走到这行
                if (opt.Action.Kind == MoveKind.ChangeLayer || opt.Next.Layer != from.Layer) continue;
                foreach (bool stop in new[] { true, false })
                {
                    var action = opt.Action with { StopAtEnd = stop };
                    int dur = Quantize(model.GetDuration(action, ctx), _snap.TickMs);
                    int arrive = Tick.AddSaturating(cur.T, dur);
                    bool ok = true;
                    foreach (var c in model.Footprint(pose, opt.Next, action))
                        if (!IsFree(selfRms, from.Layer, c, cur.T, arrive, useProjection, out _)) { ok = false; break; }
                    if (!ok) continue;
                    Push(new Node { Cell = opt.Next.CellIdx, Axis = opt.Next.Axis, Stopped = stop, T = arrive, Parent = idx, Kind = action.Kind, ActionTicks = dur });
                }
            }
        }
        return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, expanded,
            horizonHit ? "时域内无无冲突路线（暂被占）" : "无路线", InWay(model, selfRms, from, goal, baseCtx));
    }

    // 起点层 → 目标层的"乘梯选项"（起点层提升机成员格、目标层出口位姿、乘梯拍数）。
    //      只考虑成员格同时覆盖起点层与目标层的提升机（SiteMap.Facilities 里 Kind == Lift）；乘梯动作一律让车型 Expand 在成员格上展开，
    //      只取 ChangeLayer 且落在目标层的邻居：载货车遇到"不能载载货车"的提升机（CarriesLoaded=false）时模型不产生该邻居，自然被排除，这里不另判。
    //      乘梯拍数 = Quantize(GetDuration(ChangeLayer))：动作的 FixedSec = FixedSec + 层差 × SecPerLayer 已由模型按提升机参数算好（不乘单车倍率），
    //      与运行时规划同一来源、同一口径，这里不硬编码任何数字。
    private List<(int StartCell, Pose Exit, int RideTicks)> LiftRides(IVehicleAdapter model, MotionContext baseCtx, int fromLayer, int toLayer, TravelAxis axis)
    {
        var rides = new List<(int StartCell, Pose Exit, int RideTicks)>();
        if (_map.Facilities is not { Count: > 0 } || !_map.HasLayer(fromLayer) || !_map.HasLayer(toLayer)) return rides;
        var seen = new HashSet<int>();
        var ctx = baseCtx with { Axis = axis, FromStandstill = true };
        foreach (var f in _map.Facilities)
        {
            if (f.Kind != ResourceKind.Lift) continue;
            if (!f.Cells.Any(c => c.Layer == fromLayer) || !f.Cells.Any(c => c.Layer == toLayer)) continue;
            foreach (var c in f.Cells)
            {
                if (c.Layer != fromLayer) continue;
                int s = _map.GlobalOf(fromLayer, c.CellIdx);
                if (!seen.Add(s)) continue;   // 同一成员格只展开一次（多台提升机共用同一格时 Expand 会一并给出各自的选项）
                foreach (var opt in model.Expand(_map, new Pose(fromLayer, s, axis), ctx))
                {
                    if (opt.Action.Kind != MoveKind.ChangeLayer || opt.Next.Layer != toLayer) continue;
                    rides.Add((s, opt.Next, Quantize(model.GetDuration(opt.Action, ctx), _snap.TickMs)));
                }
            }
        }
        return rides;
    }

    // 跨层时间下界：最快一次乘梯拍数（两条腿的行驶下界取 0，仍是真下界）；不允许换层或没有可乘提升机 → null（不可达）
    private long? CrossLayerLowerBound(IVehicleAdapter model, double mult, HeightState height, LoadState load, int fromLayer, int toLayer, TravelAxis axis)
    {
        if (!_allowChangeLayer) return null;
        var rides = LiftRides(model, new MotionContext(axis, height, load, true, mult), fromLayer, toLayer, axis);
        return rides.Count == 0 ? null : rides.Min(r => (long)r.RideTicks);
    }

    /// <summary>
    /// 跨层试算：对每台同时服务起点层与目标层的提升机（每个起点层成员格 × 模型给出的出口），
    ///      总时长 = 腿1（起点 → 起点层成员格，按途经停留：成员格只需空闲乘梯那么多拍）+ 乘梯拍数 + 腿2（目标层出口格 → 目标，起始拍 = 腿1 到达拍 + 乘梯拍数，终点语义沿用 dwell）；
    ///      取到达拍最小的方案，并列取先枚举到的（确定性）。每条腿都是同层 Search，节点预算合计共用（不额外获得隐藏预算）。
    ///      任一腿不可行则该方案不可行；全部不可行 → Infeasible；有腿被节点预算截断且没有可行方案 → Unknown（不当作不可行）。
    ///      不改同层搜索；不占用提升机资源窗（快照里没有提升机预约，乘梯期间的提升机独占由内核正式规划时申请）。
    /// </summary>
    private TrialResult SearchCrossLayer(IVehicleAdapter model, int selfRms, Pose from, int startTick, PoseGoal goal, MotionContext baseCtx,
        int? dwell, int maxNodes, bool useProjection)
    {
        if (!_allowChangeLayer)
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "跨层未实现（AllowChangeLayer=false）");
        var rides = LiftRides(model, baseCtx, from.Layer, goal.Layer, from.Axis);
        if (rides.Count == 0)
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "跨层：无可用提升机", []);

        int used = 0;
        bool unknown = false;
        string lastReason = "跨层：某腿不可达";
        IReadOnlyList<int>? inWay = null;
        TrialResult? best = null;
        var leg1Cache = new Dictionary<(int Cell, int Ride), TrialResult>();   // 同一成员格 + 同一乘梯拍数的腿1结果相同，只搜一次
        foreach (var (startCell, exit, rideTicks) in rides)
        {
            if (maxNodes - used <= 0) { unknown = true; break; }
            if (!leg1Cache.TryGetValue((startCell, rideTicks), out var l1))
            {
                l1 = Search(model, selfRms, from, startTick, new PoseGoal(from.Layer, startCell), baseCtx, rideTicks, maxNodes - used, useProjection);
                leg1Cache[(startCell, rideTicks)] = l1;
                used += l1.NodesUsed;
            }
            if (l1.Status == TrialStatus.Unknown) { unknown = true; continue; }
            if (l1.Status != TrialStatus.Ok) { (lastReason, inWay) = ("跨层：腿1不可达（" + l1.Reason + "）", l1.InWay); continue; }

            int start2 = Tick.AddSaturating(l1.ArrivalTick, rideTicks);
            if (best is not null && start2 >= best.ArrivalTick) continue;   // 腿2 至少 0 拍，已不可能更快
            var pose2 = new Pose(goal.Layer, exit.CellIdx, l1.EndPose.Axis);   // 换层不换轴
            var l2 = Search(model, selfRms, pose2, start2, goal, baseCtx with { Axis = pose2.Axis, FromStandstill = true }, dwell,
                Math.Max(0, maxNodes - used), useProjection);
            used += l2.NodesUsed;
            if (l2.Status == TrialStatus.Unknown) { unknown = true; continue; }
            if (l2.Status != TrialStatus.Ok) { (lastReason, inWay) = ("跨层：腿2不可达（" + l2.Reason + "）", l2.InWay); continue; }

            if (best is null || l2.ArrivalTick < best.ArrivalTick)
            {
                double ride = EnergyModel.ActionWh(MoveKind.ChangeLayer, baseCtx.Load, rideTicks * _snap.TickMs / 1000.0, _power);
                best = new TrialResult(TrialStatus.Ok, l2.ArrivalTick - startTick, l2.ArrivalTick, l2.EndPose, l1.EnergyWh + ride + l2.EnergyWh, 0);
            }
        }
        if (best is not null)
            return best with { NodesUsed = used };
        if (unknown)
            return new TrialResult(TrialStatus.Unknown, 0, startTick, from, 0, used, "搜索节点预算截断（跨层）");
        return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, used, lastReason, inWay);
    }

    /// <summary>从哪一拍起，本层别的车的占用不再变化（有结束时间的都已结束，永久的都已开始）</summary>
    private int SteadyFrom(int selfRms, int layer, int startTick)
    {
        int t = startTick;
        foreach (var w in _snap.Occupancy)
            if (w.RmsId != selfRms && w.Layer == layer)
                t = Math.Max(t, w.To == Tick.Forever ? w.From : Tick.AddSaturating(w.To, _snap.MinFollowGapTicks));
        return t;
    }

    private int? FirstForeverStart(int selfRms, int layer, int cell)
    {
        var k = Key(layer, cell);
        if (_blocked.Contains(k)) return int.MinValue;
        if (!_windows.TryGetValue(k, out var list)) return null;
        int? best = null;
        foreach (var w in list)
            if (w.RmsId != selfRms && w.To == Tick.Forever) best = best is null ? w.From : Math.Min(best.Value, w.From);
        return best;
    }

    private TrialResult Finish(List<Node> nodes, int idx, int startTick, Pose end, LoadState load, int expanded)
    {
        double wh = 0;
        for (int i = idx; nodes[i].Parent >= 0; i = nodes[i].Parent)
            wh += EnergyModel.ActionWh(nodes[i].Kind, load, nodes[i].ActionTicks * _snap.TickMs / 1000.0, _power);
        int arrival = nodes[idx].T;
        return new TrialResult(TrialStatus.Ok, arrival - startTick, arrival, end, wh, expanded);
    }
}
