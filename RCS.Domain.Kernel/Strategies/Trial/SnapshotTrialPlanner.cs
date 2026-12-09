// shk：迁自 kernel-demo Scheduling.Strategies/Trial/SnapshotTrialPlanner.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Trial，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Trial;

// yzc: 策略规格 §2 / §3.3 / §3.4 / D2 / D7 —— 锁外只读试算服务。
//      内核 PathPlanner/PlanningView 是 internal 且引用活状态，不能搬到线程池（规格 D7）。
//      本实现只读一份不可变 StrategySnapshot：他车有效计划投影（OccupancyWindow，来自 SiteSnapshot.Routes 的公开预约窗）+ 静止车/隔离格永久占用，
//      在此之上做时空 A*（移动/停靠两种到达、等待 1 拍），动作展开与耗时全部复用车型适配器 IVehicleAdapter。
//      无副作用：不消耗路线序号、不写预约、不改车辆状态；同快照同输入同输出（ST-2/ST-5）。
//      与内核正式规划的差异（demo 声明）：不做稀缺度等待加权（只求最短时长 TotalDuration），不做内核 SIPP 安全区间剪枝；
//      正式提交仍由内核以最新状态重新规划（规格边界 1："试算路线不复用为提交路线"）。

/// <summary>yzc: 动作能耗模型：E = P(MoveKind, Load) × 秒 / 3600（Wh，§4.3）。</summary>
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
            _ => p.MoveLoadedW,   // yzc: 未知动作取保守上界
        };
        return w * seconds / 3600.0;
    }
}

public sealed class SnapshotTrialPlanner : ITrialPlanner
{
    private readonly SiteMap _map;
    private readonly IReadOnlyDictionary<string, IVehicleAdapter> _models;
    private readonly StrategySnapshot _snap;
    private readonly PowerTable _power;
    private readonly Dictionary<int, StrategyVehicle> _vehicles;
    // yzc: (层,格) → 他车占用窗；格键带层号，不同层同号格互不干扰（§5.2 要求 2）
    private readonly Dictionary<long, List<OccupancyWindow>> _windows = new();
    private readonly HashSet<long> _blocked = new();
    // yzc: 静态跳数缓存（反向 BFS，按目标格），线程安全：只读快照 + 锁保护的缓存
    private readonly Dictionary<long, int[]> _hops = new();
    private readonly object _hopLock = new();
    private const int Unreachable = int.MaxValue / 4;

    public SnapshotTrialPlanner(SiteMap map, IReadOnlyDictionary<string, IVehicleAdapter> models, StrategySnapshot snap, PowerTable? power = null)
    {
        if (map.BuildId != snap.BuildId)
            throw new ArgumentException($"yzc: 试算地图 BuildId={map.BuildId} 与快照 BuildId={snap.BuildId} 不一致，同一轮混用即整轮作废（§2）");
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
        }
        foreach (var c in snap.BlockedCells) _blocked.Add(Key(map.Layer, c));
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
        Search(Model(modelId), -1, from, _snap.NowTick, goal, ctx with { TimingMultiplier = multiplier }, null, limit.MaxNodes, false);

    public JobTrialResult PlanJob(JobTrialRequest r, SearchLimit limit)
    {
        var v = _vehicles[r.RmsId];
        var model = Model(v.ModelId);
        double mult = v.TimingMultiplier;
        // yzc: 倍率只应用一次：适配器 GetDuration 已乘 ctx.TimingMultiplier（IVehicleAdapter.cs:157），这里不再乘
        var before = r.BeforePickup with { TimingMultiplier = mult };
        var after = r.AfterPickup with { TimingMultiplier = mult };
        var afterDrop = r.AfterDropoff with { TimingMultiplier = mult };
        int tpick = ServiceTicks(model, MoveKind.PickUp, before, LoadState.Empty, LoadState.Loaded);
        int tdrop = ServiceTicks(model, MoveKind.DropOff, after, LoadState.Loaded, LoadState.Empty);

        // yzc: 段1：终点"虚拟永久窗"在私有草稿里改为"取货停留 Tpick 后离开"，不改全场预约（§3.3 T2 口径）
        var s1 = Search(model, r.RmsId, r.From, r.StartTick, r.Pickup, before, tpick, limit.MaxNodes, true);
        if (s1.Status != TrialStatus.Ok)
            return new JobTrialResult(s1.Status, 0, tpick, 0, tdrop, 0, r.From, 0, s1.NodesUsed, "段1:" + s1.Reason);

        // yzc: 段2：起点 = 段1 终点位姿；起点拍 = 段1 到达拍 + Tpick；使用取货后的 Height/Load；合计节点不额外获得隐藏预算
        int start2 = s1.ArrivalTick + tpick;
        var s2 = Search(model, r.RmsId, s1.EndPose, start2, r.Dropoff, after with { Axis = s1.EndPose.Axis, FromStandstill = true },
            null, Math.Max(0, limit.MaxNodes - s1.NodesUsed), true);
        int nodes = s1.NodesUsed + s2.NodesUsed;
        if (s2.Status != TrialStatus.Ok)
            return new JobTrialResult(s2.Status, s1.DurationTicks, tpick, 0, tdrop, 0, s1.EndPose, 0, nodes, "段2:" + s2.Reason);

        // yzc: 卸货停留之后车留在终点：段2 的终点永久窗已在 Search(dwell=null) 中校验
        double sec(int ticks) => ticks * _snap.TickMs / 1000.0;
        double e = s1.EnergyWh + s2.EnergyWh
                   + EnergyModel.ActionWh(MoveKind.PickUp, LoadState.Empty, sec(tpick), _power)
                   + EnergyModel.ActionWh(MoveKind.DropOff, LoadState.Loaded, sec(tdrop), _power);
        _ = afterDrop;   // yzc: 卸货后上下文用于后续到桩能耗估算（由策略按 EndPose 另行试算），此处不参与整单时长
        int completion = s2.ArrivalTick + tdrop;
        return new JobTrialResult(TrialStatus.Ok, s1.DurationTicks, tpick, s2.DurationTicks, tdrop, completion, s2.EndPose, e, nodes);
    }

    public long? LowerBoundTicks(int rmsId, Pose from, PoseGoal goal, LoadState load)
    {
        var v = _vehicles[rmsId];
        var model = Model(v.ModelId);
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
        int h2 = Hops(r.Dropoff.Layer, r.Dropoff.CellIdx)[r.Pickup.CellIdx];
        if (h2 >= Unreachable) return null;
        var before = r.BeforePickup with { TimingMultiplier = v.TimingMultiplier };
        var after = r.AfterPickup with { TimingMultiplier = v.TimingMultiplier };
        return checked(a.Value + ServiceTicks(model, MoveKind.PickUp, before, LoadState.Empty, LoadState.Loaded)
                       + (long)h2 * MinCellTicks(model, v.TimingMultiplier, after.Height, LoadState.Loaded)
                       + ServiceTicks(model, MoveKind.DropOff, after, LoadState.Loaded, LoadState.Empty));
    }

    #endregion

    /// <summary>yzc: 取/放货停留拍数：适配器 GetDuration(PickUp/DropOff, ctx)（已含倍率），量化到拍。</summary>
    public int ServiceTicks(IVehicleAdapter model, MoveKind kind, MotionContext ctx, LoadState fromLoad, LoadState toLoad) =>
        Quantize(model.GetDuration(new MoveAction(kind, FromLoad: fromLoad, ToLoad: toLoad), ctx with { FromStandstill = true }), _snap.TickMs);

    private IVehicleAdapter Model(string modelId) =>
        _models.TryGetValue(modelId, out var m) ? m : throw new ArgumentException($"yzc: 未知车型 {modelId}");

    // yzc: 单格最小量化耗时（两轴滚动直行取最小），作为启发/下界；量化单调，故为真下界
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

    // yzc: 反向 BFS 跳数（排除墙格）。四向网格无向，跳数作为格距下界；有向/加权/跨层图需改反向 Dijkstra（§3.3 粗筛）
    private int[] Hops(int layer, int goalCell)
    {
        var k = Key(layer, goalCell);
        lock (_hopLock)
        {
            if (_hops.TryGetValue(k, out var cached)) return cached;
        }
        var dist = new int[_map.Cells.Count];
        Array.Fill(dist, Unreachable);
        var q = new Queue<int>();
        dist[goalCell] = 0;
        q.Enqueue(goalCell);
        while (q.Count > 0)
        {
            int c = q.Dequeue();
            int x = c % _map.Width, y = c / _map.Width;
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= _map.Width || ny >= _map.Height) continue;
                int n = ny * _map.Width + nx;
                if (_map.Cells[n].Type == CellType.Wall || dist[n] != Unreachable) continue;
                dist[n] = dist[c] + 1;
                q.Enqueue(n);
            }
        }
        lock (_hopLock) { _hops[k] = dist; }
        return dist;
    }

    // yzc: [a,b) 内该格是否不与他车投影冲突；冲突时给出最晚的阻塞结束拍（Forever=永久）
    private bool IsFree(int selfRms, int layer, int cell, int a, int b, bool useProjection, out int blockedUntil)
    {
        blockedUntil = a;
        if (!useProjection) return true;
        var k = Key(layer, cell);
        if (_blocked.Contains(k)) { blockedUntil = Tick.Forever; return false; }
        bool free = true;
        if (_windows.TryGetValue(k, out var list))
        {
            foreach (var w in list)
            {
                if (w.RmsId == selfRms) continue;   // yzc: 每辆候选车用自己的视图试算（否则起点被自身占用挡住，§3.4 硬约束）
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
        public MoveKind? Kind;     // yzc: 进入本节点的动作（null=起点）
        public int ActionTicks;
    }

    /// <summary>
    /// yzc: 时空 A*：代价 = 到达拍（最短时长），启发 = 跳数 × 单格最小拍（可采纳）。
    ///      dwell=null：终点须从到达起永久空闲（最终停靠）；dwell=n：终点只需空闲 n 拍（取货停留后离开）。
    ///      节点超限 → Unknown；超出时域/终点被永久占用/静态不可达 → Infeasible（分开记原因）。
    /// </summary>
    private TrialResult Search(IVehicleAdapter model, int selfRms, Pose from, int startTick, PoseGoal goal, MotionContext baseCtx,
        int? dwell, int maxNodes, bool useProjection)
    {
        if (goal.Layer != from.Layer)
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "跨层未实现（AllowChangeLayer=false，§5）");
        var hops = Hops(goal.Layer, goal.CellIdx);
        if (hops[from.CellIdx] >= Unreachable)
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "拓扑不可达");
        // yzc: 最终停靠的终点存在他车永久窗（静止他车/他车路线终点/隔离）→ [到达,∞) 必然重叠，确定不可行，不做无效搜索
        //      取货停留（dwell 有值）时，永久窗已开始则同样不可行
        if (useProjection && FirstForeverStart(selfRms, goal.Layer, goal.CellIdx) is int fs && (dwell is null || fs <= startTick))
            return new TrialResult(TrialStatus.Infeasible, 0, startTick, from, 0, 0, "终点被永久占用");

        int minCell = MinCellTicks(model, baseCtx.TimingMultiplier, baseCtx.Height, baseCtx.Load);
        int horizon = (int)Math.Min((long)Tick.Forever - 2, (long)startTick + _snap.PlanHorizonTicks);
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
            if (!closed.Add((cur.Cell, cur.Axis, cur.Stopped, cur.T))) continue;
            var pose = new Pose(from.Layer, cur.Cell, cur.Axis);
            if (cur.Stopped && goal.Accepts(pose))
            {
                int end = dwell is int d ? Tick.AddSaturating(cur.T, d) : Tick.Forever;
                if (IsFree(selfRms, from.Layer, cur.Cell, cur.T, end, useProjection, out _))
                    return Finish(nodes, idx, startTick, pose, baseCtx.Load, expanded);
            }
            if (++expanded > maxNodes)
                return new TrialResult(TrialStatus.Unknown, 0, startTick, from, 0, expanded - 1, "搜索节点预算截断");
            if (cur.T >= horizon) { horizonHit = true; continue; }

            // yzc: 等待 1 拍（只能在停稳状态下等待），占用当前格
            if (cur.Stopped && IsFree(selfRms, from.Layer, cur.Cell, cur.T, cur.T + 1, useProjection, out _))
                Push(new Node { Cell = cur.Cell, Axis = cur.Axis, Stopped = true, T = cur.T + 1, Parent = idx, Kind = MoveKind.Wait, ActionTicks = 1 });

            var ctx = baseCtx with { Axis = cur.Axis, FromStandstill = cur.Stopped };
            foreach (var opt in model.Expand(_map, pose, ctx))
            {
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
            horizonHit ? "时域内无无冲突路线（暂被占）" : "无路线");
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
