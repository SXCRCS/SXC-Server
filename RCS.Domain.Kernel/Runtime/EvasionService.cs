using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 避让（docs/避让综合设计.md）：能让到哪、谁让最划算、怎么让过去；什么时候让由堵车处理（JamResolver）定。
/// 选停点 RankSpots 是唯一的选点方法，空闲让位、驮货等待、满电离桩（派车层经 PickParking 调）和堵车让路共用；
/// 让路的车有要去的地方时记续程，让完再回原终点 RetryContinuations。只在循环线程上调用，不回调上层领域服务。
/// </summary>
internal sealed class EvasionService
{
    private readonly SiteMap _map;
    private readonly KernelConfig _cfg;
    private readonly IClock _clock;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ResourceCatalog _catalog;
    private readonly ResourceLedger _ledger;
    private readonly DistanceCache _dist;
    private readonly EvasionConfig _evasionCfg;
    private readonly IReadOnlySet<int> _keyCells;
    private readonly HashSet<int> _liftCells;
    private readonly SpotMap _spots;
    private readonly LiftZone _lifts;
    private readonly RoadSegments _segments;
    private readonly EvasionStats _stats;
    private readonly SiteTicks _ticks;
    private readonly KernelJournal _journal;
    private readonly GoodsState _goods;
    private readonly RequestTracker _requests;
    private readonly RouteDispatcher _dispatch;

    /// <summary>派车层报来的任务占用（只读输入，内核不反过来查派车层）</summary>
    public TrafficPlan Traffic { get; set; } = TrafficPlan.Empty;

    public EvasionService(RuntimeContext ctx, GoodsState goods, RequestTracker requests, RouteDispatcher dispatch)
    {
        _map = ctx.Map;
        _cfg = ctx.Cfg;
        _clock = ctx.Clock;
        _vehicles = ctx.Vehicles;
        _catalog = ctx.Catalog;
        _ledger = ctx.Ledger;
        _dist = ctx.Dist;
        _evasionCfg = ctx.EvasionCfg;
        _keyCells = ctx.KeyCells;
        _liftCells = ctx.Map.LiftCells();
        _spots = ctx.Spots;
        _lifts = ctx.Lifts;
        _segments = new RoadSegments(ctx.Map, _spots);
        _stats = new EvasionStats(_segments);
        _ticks = ctx.Ticks;
        _journal = ctx.Journal;
        _goods = goods;
        _requests = requests;
        _dispatch = dispatch;
    }

    // ==================== 选停点 ====================

    /// <summary>选点条件。Obstacles = 当障碍的格；Avoid = 另外不能停的格；ExcludeSoft = 不看这些车的预约（它们正等着本车让开）；GoalCell = 之后要去的终点；NearGoal = 驮着货等，停得离终点近；ShortStop = 顶死短停，允许停轨道；Gone = 当作已经开走的车（向外扩散试算用）；Relaxed = 别的办法都不行时的兜底：只避开 ExcludeSoft 那几台车的路，任务要用的通道、路口都可以临时停（层间线、禁停格、有别的车的通道照样不停）</summary>
    public sealed record SpotQuery(int? GoalCell = null, int? ConflictCell = null, IReadOnlySet<int>? Obstacles = null, IReadOnlySet<int>? Avoid = null,
        IReadOnlySet<int>? ExcludeSoft = null, bool ShortStop = false, IReadOnlySet<int>? Gone = null, bool NearGoal = false, bool Relaxed = false);

    public sealed record Spot(int CellIdx, Route Route, PlanBasis Basis, SpotCost Cost);

    /// <summary>本次选点的场上情况：Occupied = 别的车占着的格；NoStop = 不能停的格（别的车要走的、所在的通道，任务要用的）；剩余路线用来算重叠</summary>
    private sealed record Field(Pose Start, HashSet<int> Occupied, HashSet<int> NoStop, HashSet<int> OtherCells, HashSet<(int From, int To)> OtherMoves, List<int> OtherAt);

    /// <summary>
    /// 给这台车选停点，按代价从小到大返回算得出路线的候选（一个都没有返回空）。used = 不再选的点。
    /// 先找别的货位；一个都去不了，才把预留货位算进来（用户 2026-12-22 定）。临时短停只剩轨道可停时，也让预留货位一起比
    /// </summary>
    public List<Spot> RankSpots(VehicleRuntime v, SpotQuery q, Func<int, bool>? used = null)
    {
        var f = FieldOf(v, q);
        var spots = Rank(v, q, f, c => used?.Invoke(c) != true && !Traffic.Reserved.Contains(c));
        return Traffic.Reserved.Count == 0 || spots.Count > 0 && _map.Cells[spots[0].CellIdx].Type == CellType.Cell ? spots : Rank(v, q, f, c => used?.Invoke(c) != true);
    }

    /// <summary>
    /// 先按 步数 + 停放 + 回程 粗算排序，再一批一批精算路线，一批里有能去的就停
    /// </summary>
    private List<Spot> Rank(VehicleRuntime v, SpotQuery q, Field f, Func<int, bool> allowed)
    {
        var blocked = v.Load == LoadState.Loaded ? f.Occupied.Union(_goods.Loaded()).ToHashSet() : f.Occupied;
        double perCell = CellSeconds(v);
        int[]? toGoal = q.GoalCell is int g && _map.LayerOf(g) == f.Start.Layer ? _dist.Get(_map, _map.Layer, v.Model, g) : null;
        bool reachable = toGoal is not null && toGoal[f.Start.CellIdx] < DistanceCache.Unreachable;
        // 去程、回程的代价。平时：去程 + 回程比现在多走的；驮着货等：绕路 + 停点到终点（等的时候顺路往前开，能放了马上就到）
        (double Travel, double Return) Way(int c, double travel) => !reachable || toGoal![c] >= DistanceCache.Unreachable ? (travel, 0)
            : q.NearGoal ? (Math.Max(0, travel + (toGoal[c] - toGoal[f.Start.CellIdx]) * perCell), toGoal[c] * perCell)
            : (travel, Math.Max(0, toGoal[c] - toGoal[f.Start.CellIdx]) * perCell);
        SpotCost Cost(int c, double travel, double overlap) => Way(c, travel) is var w ? new SpotCost(w.Travel, w.Return, overlap, StopSeconds(c, f)) : null!;
        var ranked = v.Model.GenerateEvasionCandidates(_map, new EvasionRequest(f.Start, v.Load, v.Height, blocked))
            .Where(c => allowed(c.CellIdx) && StopReject(v, c.CellIdx, q, f) is null)
            .Select(c => (c.CellIdx, Rough: Cost(c.CellIdx, c.Hops * perCell, 0)))
            .OrderBy(x => x.Rough.Total).ThenBy(x => x.CellIdx).Take(_evasionCfg.MaxPlans).ToList();
        PlanBasis? shared = null;
        foreach (var batch in ranked.Chunk(Math.Max(1, _evasionCfg.PlanBatch)))
        {
            var found = new List<Spot>();
            foreach (var (cell, _) in batch)
            {
                // 载货车按“终点就是这个停点”算禁穿，才进得去里面有货的通道的空格；空车不受货影响，共用一份依据
                var basis = v.Load == LoadState.Loaded ? _dispatch.MakePlanBasis(v, q.Obstacles, q.ExcludeSoft, cell, q.Gone) : shared ??= _dispatch.MakePlanBasis(v, q.Obstacles, q.ExcludeSoft, gone: q.Gone);
                var r = _dispatch.PlanRoute(v, basis, cell, $"EV-V{v.RmsId}");
                if (!r.Success || FinalStopReject(v, r, q, f) is not null) continue;
                found.Add(new Spot(cell, r, basis, Cost(cell, r.TotalDuration, SpotCost.OverlapOf(r, _evasionCfg, f.OtherCells, f.OtherMoves))));
            }
            if (found.Count > 0) return found.OrderBy(x => x.Cost.Total).ThenBy(x => x.CellIdx).ToList();
        }
        return [];
    }

    internal static double CellSeconds(VehicleRuntime v) =>
        v.Model.GetDuration(new MoveAction(MoveKind.MoveStraight), new MotionContext(TravelAxis.Main, v.Height, v.Load, false, v.TimingMultiplier)).TotalSeconds;

    /// <summary>停放代价：轨道、两头通的通道、待派任务的通道、周围的车</summary>
    private double StopSeconds(int cell, Field f)
    {
        var (c, x) = (_evasionCfg, _map.Cells[cell]);
        return (Traffic.Reserved.Contains(cell) ? 0 : x.Type == CellType.Road ? c.TrackSeconds : _spots.IsThroughLane(cell) ? c.ThroughLaneSeconds : 0)
            + (Traffic.Pending.Contains(cell) ? c.PendingLaneSeconds : 0)
            + f.OtherAt.Count(o => Math.Abs(_map.Cells[o].X - x.X) + Math.Abs(_map.Cells[o].Y - x.Y) <= 2) * c.NeighborSeconds;
    }

    private Field FieldOf(VehicleRuntime v, SpotQuery q)
    {
        var start = v.Route is { } own ? own.Poses[v.GrantedStep] : v.LastConfirmed;
        var occupied = new HashSet<int>(_liftCells);   // 不许躲进提升机格：轿厢不一定在这一层
        occupied.UnionWith(_ledger.QuarantinedCells());
        if (q.Obstacles is not null) occupied.UnionWith(q.Obstacles);
        var cells = new HashSet<int>();
        var moves = new HashSet<(int, int)>();
        var at = new List<int>();
        foreach (var u in _vehicles.Values.Where(u => u != v && q.Gone?.Contains(u.RmsId) != true && (u.LastConfirmed.Layer == start.Layer || u.Route is not null || RequestTracker.WaitingGoal(u) is not null)))
        {
            occupied.UnionWith(u.OccupiedCells());
            cells.UnionWith(!q.Relaxed || q.ExcludeSoft?.Contains(u.RmsId) == true ? RemainingCells(u) : u.OccupiedCells());
            if (u.LastConfirmed.Layer == start.Layer) at.Add(u.LastConfirmed.CellIdx);
            if (u.Route is { } r && !u.IsFrozen)
                for (int s = Math.Max(1, u.ConfirmedStep + 1); s <= r.LastStep; s++) moves.Add((r.Poses[s - 1].CellIdx, r.Poses[s].CellIdx));
        }
        var noStop = q.Relaxed ? new HashSet<int>() : new HashSet<int>(Traffic.Active);
        if (q.Avoid is not null) noStop.UnionWith(q.Avoid);
        // 通道一次只进一台车：别的车在里面、或还要经过，整条都不能停
        foreach (int c in cells) if (_catalog.Lanes.TryGet(c, out var lane, out _)) noStop.UnionWith(lane.Cells); else noStop.Add(c);
        return new Field(start, occupied, noStop, cells, moves, at);
    }

    /// <summary>这一格不能停的原因，null = 能停。空车停货位（有货没货都行），载货车停空货位（有货的格它开不进去）；轨道只在顶死时短停，路口、层间线一律不停</summary>
    private string? StopReject(VehicleRuntime v, int cell, SpotQuery q, Field f)
    {
        var m = _map.Cells[cell];
        if (cell == f.Start.CellIdx || cell == q.ConflictCell || cell == q.GoalCell) return "是起点 / 冲突格 / 原终点";
        bool typeOk = m.Type == CellType.Cell || m.Type == CellType.Road && q.ShortStop && (q.Relaxed || !_spots.IsJunction(cell)) && !_spots.IsLiftLine(cell);
        if (!typeOk && !(Traffic.Reserved.Contains(cell) && m.Type is not (CellType.Wall or CellType.Charger))) return $"类型 {m.Type} 不能停，或是路口 / 层间线";
        if (v.Load == LoadState.Loaded ? m.LoadedNoEntry || _goods.GetCell(cell) : m.EmptyNoEntry) return "本车不能进";
        return ParkedReject(v, cell, f);
    }

    /// <summary>停稳后占着的格要满足的条件</summary>
    private string? ParkedReject(VehicleRuntime v, int cell, Field f) =>
        _map.Cells[cell].NoStop || v.Load == LoadState.Loaded && _map.Cells[cell].LoadedNoStop ? "是禁停格"
        : _keyCells.Contains(cell) ? "是关键格"
        : f.Occupied.Contains(cell) ? "被别的车占用 / 隔离"
        : f.NoStop.Contains(cell) ? "别的车要走，或任务要用" : null;

    /// <summary>最终停靠检查：路线末步那一格能不能停。只看脚下一格——停稳报完成后车尾就清掉了（RouteLifecycle.FinishRouteAsync），停在通道口、紧挨轨道的一格深预留点都不挡轨道。返回拒绝原因，null = 通过</summary>
    private string? FinalStopReject(VehicleRuntime v, Route r, SpotQuery q, Field f)
    {
        if (r.Poses.Count < 2) return "路线没有换格";
        int stop = r.Poses[r.LastStep].CellIdx;
        return StopReject(v, stop, q, f) is string bad ? $"停点 Cell{stop} {bad}" : null;
    }

    /// <summary>停着没有目标的车 u 是不是被 v 堵在里面：现在哪儿也去不了，v 让开就能走</summary>
    public bool ShutInBy(VehicleRuntime u, VehicleRuntime v)
    {
        if (u.IsFrozen || u.Route is not null || RequestTracker.WaitingGoal(u) is not null || Traffic.Pinned?.Contains(u.RmsId) == true) return false;
        var q = new SpotQuery(Avoid: _catalog.Lanes.TryGet(u.LastConfirmed.CellIdx, out var lane, out _) ? lane.Cells.ToHashSet() : null);
        return RankSpots(u, q).Count == 0 && RankSpots(u, q with { Gone = new HashSet<int> { v.RmsId } }).Count > 0;
    }

    /// <summary>派车层给停着的车选一个久停的点（不停轨道，只有驮着货停在层间线或路口、又没有空货位去的例外）；选不出返回 null。clearWay = 都去不了时，当能让开的车都让开了再选一次，去的路由堵车处理叫它们让出来</summary>
    public int? PickParking(int rmsId, SpotQuery q, bool clearWay)
    {
        if (!_vehicles.TryGetValue(rmsId, out var v) || v.Route is not null || v.LastConfirmed is null) return null;
        var best = RankSpots(v, q).FirstOrDefault();
        // 层间线要留给提升机和站台对接，路口要留给别的车过：没有空货位去的载货车先停到旁边不是路口的轨道，之后有空货位再挪过去
        if (best is null && v.Load == LoadState.Loaded && (_spots.IsLiftLine(v.LastConfirmed.CellIdx) || _spots.IsJunction(v.LastConfirmed.CellIdx))) best = RankSpots(v, q with { ShortStop = true }).FirstOrDefault();
        if (best is null && clearWay && _vehicles.Values.Where(u => u != v && u.LastConfirmed.Layer == v.LastConfirmed.Layer && CanStepAside(u)).Select(u => u.RmsId).ToHashSet() is { Count: > 0 } gone)
            best = RankSpots(v, q with { Gone = gone }).FirstOrDefault();
        if (best is not null) EvasionLog(EvasionLogDetail.Summary, v, $"车{rmsId} 选停点 Cell{best.CellIdx}，代价 {best.Cost}");
        return best?.CellIdx;
    }

    // ==================== 堵车时让路 ====================

    /// <summary>这台车现在在做、或排着队的作业</summary>
    public static JobContext? JobOf(VehicleRuntime v) => v.ActiveJob ?? v.Pending?.Job ?? v.Continuation?.Job;

    /// <summary>退让结束后要去的终点；已经在临时退让中（续程未完成）就沿用最初的原终点，避免“退让的终点”被当成原终点</summary>
    internal static int GoalOf(VehicleRuntime v) =>
        v.Route is not { } r ? RequestTracker.WaitingGoal(v)!.Value : v.Continuation?.GoalCell ?? v.ReqProgress?.GoalCell ?? r.Poses[r.LastStep].CellIdx;

    private bool HasGoal(VehicleRuntime v) => v.Route is not null || RequestTracker.WaitingGoal(v) is not null;

    /// <summary>给 group 里别的车让路时的选点条件：它们都停着在等，占着的格当障碍，后面的预约不作数；有要去的地方的车只是短停，可以停轨道</summary>
    private SpotQuery YieldQuery(VehicleRuntime v, IReadOnlyList<VehicleRuntime> group, bool relaxed) =>
        new(HasGoal(v) ? GoalOf(v) : null, ConflictCellOf(v), HeldAgainst(v, group), ExcludeSoft: group.Where(u => u != v).Select(u => u.RmsId).ToHashSet(), ShortStop: relaxed || HasGoal(v), Relaxed: relaxed);

    /// <summary>一台车让到哪、它的退让负担</summary>
    public sealed record Step(VehicleRuntime V, Spot Spot, double Burden);

    /// <summary>v 自己能让到的点，负担小的在前；used = 这个场面下让过的点，不再选</summary>
    public List<Step> OwnSpots(VehicleRuntime v, IReadOnlyList<VehicleRuntime> group, Func<VehicleRuntime, int, bool> used) =>
        RankSpots(v, YieldQuery(v, group, false), c => used(v, c)).Select(s => new Step(v, s, BurdenOf(v, s))).ToList();

    /// <summary>others 都停着不动时挡住 self 的格：占着的、通道里前后相邻的保护格（两台车在通道里不能挨着）、归它们的整条通道（一次只进一台）；self 自己压着的不算</summary>
    public HashSet<int> HeldAgainst(VehicleRuntime self, IEnumerable<VehicleRuntime> others)
    {
        var cells = others.Where(u => u != self).SelectMany(u => u.OccupiedCells().SelectMany(c => _catalog.Lanes.GuardOf(c).Append(c))
            .Concat(_ledger.OwnedBy(u.RmsId).Where(l => l.Resource.Kind == ResourceKind.Lane).SelectMany(l => _catalog.CellsOf(l.Resource)))).ToHashSet();
        cells.ExceptWith(self.OccupiedCells());
        return cells;
    }

    /// <summary>退让负担（秒，设计第 4 节）：几台车互相堵着时，负担最小的退</summary>
    private double BurdenOf(VehicleRuntime v, Spot best)
    {
        if (JobOf(v) is not { } job) return best.Cost.Total;   // 没有任务的空闲车
        var c = _evasionCfg;
        bool loaded = v.Load == LoadState.Loaded;
        double waited = Math.Max(0, (_clock.UtcNow - job.Key.OrderTimeUtc).TotalMinutes), left = _requests.StaticDistance(v, v.LastConfirmed.CellIdx, GoalOf(v)) * CellSeconds(v);
        int recent = v.EvadedAtTicks.Count(t => (_ticks.Now - t) * (long)_map.TickMs <= 600_000);
        double burden = (loaded ? c.LoadedFactor : 1) * best.Cost.Total + (loaded ? c.LoadedSeconds : 0)
            + Math.Clamp(job.Key.Priority, 0, 3) * c.PrioritySeconds + Math.Min(waited * c.WaitSecondsPerMinute, c.WaitMaxSeconds)
            + c.NearGoalSeconds * Math.Max(0, 1 - left / c.NearGoalWithinSeconds) + recent * c.RecentEvadeSeconds;
        EvasionLog(EvasionLogDetail.Summary, v, $"车{v.RmsId}（{(loaded ? "载货" : "空车")}）退让负担 {burden:F0} 秒：停点 Cell{best.CellIdx} 代价 {best.Cost.Total:F0}，优先级 {job.Key.Priority}，已等 {waited:F0} 分，离终点 {left:F0} 秒，近 10 分钟退过 {recent} 次");
        return burden;
    }

    /// <summary>
    /// 让到选好的点。有要去的地方的车记续程，让完接着去原终点；没有任务的空闲车走到就算完。路线按现在的场上情况重算（选点时可能假设外面的车已走开）。
    /// 返回路线有没有提交；下发结果未知按已提交处理
    /// </summary>
    public async Task<bool> GoAsync(Step step, IReadOnlyList<VehicleRuntime> group, string why, bool relaxed = false)
    {
        var (v, spot, _) = step;
        var q = YieldQuery(v, group, relaxed);
        MoveResult res;
        if (!HasGoal(v))
        {
            if (await _requests.NewRequestIdAsync(v).ConfigureAwait(false) is not string rid) return false;
            // 驮着货等终点的车也会被叫来让路：照样按载货走，指令记在它那一单名下，之后核对“车停在上一条指令的终点”才对得上
            var held = Traffic.Holding?.GetValueOrDefault(v.RmsId);
            var job = new JobContext(held?.JobId, new OrderKey(-1, _clock.UtcNow, v.RmsId), RequestId: rid, ClaimVersion: held?.ClaimVersion, Loaded: v.Load == LoadState.Loaded);
            res = await _dispatch.PlanAndDispatchAsync(v, spot.CellIdx, job, false, q.Obstacles, isReplan: false, q.ExcludeSoft, new CommitIntent(RoutePurpose.BusinessMove, null, null, "让路")).ConfigureAwait(false);
        }
        else
        {
            if (JobOf(v) is not { } job || await _dispatch.NewRouteIdAsync(v).ConfigureAwait(false) is not string routeId) return false;
            var basis = _dispatch.MakePlanBasis(v, q.Obstacles, q.ExcludeSoft, spot.CellIdx);
            var route = _dispatch.PlanRoute(v, basis, spot.CellIdx, routeId);
            if (!route.Success) return false;
            var cont = v.Continuation ?? new ContinuationRecord(GoalOf(v), job, routeId);
            // 没有路线的车：排队请求转成续程；最终停靠按提交时的场上情况再查一次
            var intent = new CommitIntent(RoutePurpose.TemporaryEvasion, cont, v.Route is null ? null : v.Pending, "临时退让", FinalStop: rt => FinalStopReject(v, rt, q, FieldOf(v, q)));
            int at = ConflictCellOf(v) ?? v.LastConfirmed.CellIdx;
            res = await _dispatch.CommitAndDispatchAsync(v, route with { Job = job }, basis, intent).ConfigureAwait(false);
            if (res.Accepted)
            {
                v.EvadedAtTicks.RemoveAll(t => (_ticks.Now - t) * (long)_map.TickMs > 600_000);
                v.EvadedAtTicks.Add(_ticks.Now);
                _stats.Evaded(v, at, _map.Cells[spot.CellIdx].Type == CellType.Road || spot.Cost.Travel > _evasionCfg.ReserveNearSeconds, _ticks.Now);
            }
        }
        EvasionLog(res.Accepted ? EvasionLogDetail.Summary : EvasionLogDetail.Full, v, $"车{v.RmsId} {why}：让到 Cell{spot.CellIdx}，代价 {spot.Cost}：{res.Message}");
        return res.Accepted;
    }

    // ==================== 叫别的车让（设计第 5 节）====================

    /// <summary>
    /// 这组车自己让不开时，叫别的车先走：blockers 非空 = 挡住去路的就是它们，叫它们让；空 = 组里的车都没处退，让挡住退路的车从最外面开始依次让开，组里的车再退。
    /// 整组都有落脚点才给步骤，先动的在前；没有办法时步骤为空，Reason 说明原因
    /// </summary>
    public (IReadOnlyList<Step> Steps, string Reason) AskOthers(IReadOnlyList<VehicleRuntime> stuck, IReadOnlyList<VehicleRuntime> blockers, Func<VehicleRuntime, int, bool> used, bool relaxed)
    {
        var group = stuck.Select(v => v.RmsId).ToHashSet();
        var blockedBy = stuck.ToDictionary(v => v.RmsId, _ => blockers.Select(u => u.RmsId).ToHashSet());
        int searches = 24;   // 一次最多选这么多次点，免得车多时算太久
        IEnumerable<List<Step>?> plans;
        if (_evasionCfg.OutwardLayers <= 0) plans = [];
        else if (blockers.Count > 0)
        {
            // 挡路的车让开整条去路；路上还有叫不动的车就不用折腾了
            var way = stuck.SelectMany(RemainingCells).SelectMany(c => _catalog.Lanes.GuardOf(c).Append(c)).ToHashSet();
            bool blocked = _vehicles.Values.Any(u => !group.Contains(u.RmsId) && u.IsFrozen && u.OccupiedCells().Overlaps(way));
            plans = blocked || !blockers.All(CanStepAside) ? [] : blockers.Select(u => Outward(u, way, group, new HashSet<int>(), _evasionCfg.OutwardLayers, helping: true));
        }
        else plans = stuck.Where(v => JobOf(v) is not null && HasGoal(v) && !_lifts.Inside(v)).Select(v => Outward(v, new HashSet<int>(), group, new HashSet<int>(), _evasionCfg.OutwardLayers, helping: relaxed));
        var best = plans.Where(p => p is not null).OrderBy(p => p!.Sum(x => x.Burden)).FirstOrDefault();
        if (best is not null) return (best, "");
        return ([], string.Join("；", stuck.Select(v => $"车{v.RmsId} 在 Cell{v.LastConfirmed.CellIdx}，" + (blockedBy[v.RmsId] is { Count: > 0 } by ? $"退路被车{string.Join("、", by.Order())} 挡住{(by.Any(id => _vehicles[id].IsFrozen) ? "（有故障 / 离线的车）" : "")}" : "没有能停的格"))));

        // v 让到哪、为它让路的车先让到哪（先动的在前）；taken = 前面的车要走、要停的格；fixedCars = 不能再叫它让的车；moved = 前面已经安排走开的车；helping = 是被叫来让路的，先看自己有没有地方去
        List<Step>? Outward(VehicleRuntime v, IReadOnlySet<int> taken, IReadOnlySet<int> fixedCars, IReadOnlySet<int> moved, int layers, bool helping)
        {
            if (searches-- <= 0) return null;
            List<Spot> Spots(IReadOnlySet<int> gone) => RankSpots(v, YieldQuery(v, stuck, relaxed) with { Avoid = taken, Gone = gone }, c => used(v, c));
            if (helping && Spots(moved).FirstOrDefault() is { } direct) return [new Step(v, direct, BurdenOf(v, direct))];
            if (layers <= 0) return null;
            var near = _vehicles.Values.Where(u => u != v && !fixedCars.Contains(u.RmsId) && !moved.Contains(u.RmsId) && u.LastConfirmed.Layer == v.LastConfirmed.Layer).ToList();
            var gone = near.Where(CanStepAside).Select(u => u.RmsId).ToHashSet();
            foreach (var spot in gone.Count == 0 ? [] : Spots(gone.Union(moved).ToHashSet()).Take(3))
            {
                var way = spot.Route.Poses.SelectMany(p => _catalog.Lanes.GuardOf(p.CellIdx).Append(p.CellIdx)).ToHashSet();
                var inWay = near.Where(u => gone.Contains(u.RmsId) && u.OccupiedCells().Overlaps(way)).OrderBy(u => u.RmsId).ToList();
                BlockedBy(v).UnionWith(inWay.Select(u => u.RmsId));
                var steps = new List<Step>();
                var used2 = new HashSet<int>(taken); used2.UnionWith(way);
                var held = new HashSet<int>(fixedCars) { v.RmsId };
                var left = new HashSet<int>(moved);
                foreach (var u in inWay)
                {
                    if (left.Contains(u.RmsId)) continue;   // 给前面的车让路时已经安排走了
                    if (Outward(u, used2, held, left, layers - 1, helping: true) is not { } sub) { steps = null; break; }
                    steps!.AddRange(sub);
                    left.UnionWith(sub.Select(s => s.V.RmsId));
                    used2.UnionWith(sub.SelectMany(s => s.Spot.Route.Poses.Select(p => p.CellIdx)));
                }
                if (steps is not null && inWay.Count > 0) { steps.Add(new Step(v, spot, BurdenOf(v, spot))); return steps; }
            }
            // 故障、离线的车不参与，只写进日志
            if (near.Any(u => u.IsFrozen) && searches-- > 0 && Spots(near.Select(u => u.RmsId).Union(moved).ToHashSet()).FirstOrDefault() is { } ideal)
            {
                var way = ideal.Route.Poses.Select(p => p.CellIdx).ToHashSet();
                BlockedBy(v).UnionWith(near.Where(u => u.OccupiedCells().Overlaps(way)).Select(u => u.RmsId));
            }
            return null;
        }
        HashSet<int> BlockedBy(VehicleRuntime v) => blockedBy.TryGetValue(v.RmsId, out var by) ? by : blockedBy[v.RmsId] = new();
    }

    /// <summary>能叫它让路：停着没事的车、排着队的车、停在许可末端等别人的车；在桩上、进了层间线或轿厢还有地方要去、正在取放货、收尾、故障离线的，派车层说不能动的都不行</summary>
    private bool CanStepAside(VehicleRuntime v) =>
        !v.IsFrozen && !v.CancelRequested && v.Residual is null && RouteDispatcher.CommitBlockedReason(v) is null && _dispatch.CanReplace(v) && !_lifts.Inside(v)
        && _map.Cells[v.LastConfirmed.CellIdx].Type != CellType.Charger && !_liftCells.Contains(v.LastConfirmed.CellIdx)
        && (v.Route is { } r ? v.IsHalted && v.GrantedStep < r.LastStep && v.ActiveJob is not null : v.State == VehicleState.Idle && !Busy(v) && Traffic.Pinned?.Contains(v.RmsId) != true);

    /// <summary>停着，但正在取放货。取完货在等终点的不算</summary>
    public bool Busy(VehicleRuntime v) => _requests.InService(v) && Traffic.Holding?.ContainsKey(v.RmsId) != true;

    // ==================== 避让统计、软单向（设计第 10 节）====================

    public void HeadOn(VehicleRuntime v) => _stats.HeadOn(ConflictCellOf(v) ?? v.LastConfirmed.CellIdx);
    public void NoSpot(IEnumerable<VehicleRuntime> stuck) { foreach (var v in stuck) _stats.NoSpot(v, ConflictCellOf(v) ?? v.LastConfirmed.CellIdx); }
    public void Track() => _stats.Track(_vehicles.Values, _ticks.Now, _map.TickMs / 1000.0, ConflictCellOf);
    public IReadOnlyList<SegmentStat> DrainStats() => _stats.Drain();

    /// <summary>启用这些单向路段（路段 → 是不是格号变大的方向），替换原来的</summary>
    public void SetOneWay(IReadOnlyDictionary<int, bool> segments)
    {
        var against = new Dictionary<(int, int), double>();
        foreach (var (segment, forward) in segments)
        {
            var c = _segments.CellsOf(segment);
            for (int i = 1; i < c.Count; i++) against[forward ? (c[i], c[i - 1]) : (c[i - 1], c[i])] = _evasionCfg.OneWaySeconds / (c.Count - 1);
        }
        _dispatch.Against = against.Count == 0 ? null : against;
    }

    /// <summary>
    /// yzc: 一台车还会经过的格：当前路线已确认步 ~ 终点 ∪ 残余段未走完部分 ∪ 执行期占用（避让候选不能停在这些格上）。
    /// 没有路线、但有排队 / 续程目标的车（路被挡住还没规划出来，如在层间线上取完货等着出来）按绕开货物、不看别的车的最短路算
    /// </summary>
    public HashSet<int> RemainingCells(VehicleRuntime u) {
        var set = u.OccupiedCells();
        if (u.Route is { } r)
            for (int s = Math.Max(0, u.ConfirmedStep); s <= r.LastStep; s++) set.Add(r.Poses[s].CellIdx);
        else if (RequestTracker.WaitingGoal(u) is int goal) {
            int start = u.LastConfirmed.CellIdx, goalLayer = _map.LayerOf(goal);
            var closed = _dispatch.MakePlanBasis(u, null, goalCell: goal).GoodsBlocked;   // 载货车穿不过有货的格
            var prev = new Dictionary<int, int> { [start] = start };
            var queue = new Queue<int>([start]);
            while (!prev.ContainsKey(goal) && queue.TryDequeue(out int cell))
                foreach (var axis in Enum.GetValues<TravelAxis>())
                    foreach (var o in u.Model.Expand(_map, new Pose(_map.LayerOf(cell), cell, axis), new MotionContext(axis, u.Height, u.Load, true, u.TimingMultiplier)))
                        if ((o.Next.Layer == _map.LayerOf(cell) || o.Next.Layer == goalLayer) && closed?.Contains(o.Next.CellIdx) != true && prev.TryAdd(o.Next.CellIdx, cell)) queue.Enqueue(o.Next.CellIdx);
            for (int c = goal; prev.TryGetValue(c, out int p) && c != start; c = p) set.Add(c);
        }
        if (u.Residual is { } res)
            for (int s = res.Confirmed; s <= res.Route.LastStep && s <= res.Granted; s++) set.Add(res.Route.Poses[s].CellIdx);
        return set;
    }

    /// <summary>yzc: 挂起车被挡的那一格（等待图边上的步）；没有挂起或越界返回 null</summary>
    public static int? ConflictCellOf(VehicleRuntime v) =>
        v.HoldBlocker is { } b && v.Route is { } r && b.Step >= 0 && b.Step <= r.LastStep ? r.Poses[b.Step].CellIdx : null;

    /// <summary>
    /// yzc: 续程（§9.2、§13）：单独一槽、优先于普通排队请求，在 RetryPendingMoves 里先于排队请求执行。
    /// yzc: 临时路线结束（车回到空闲、无残余、无别的排队）后才续程；按原优先序 / 原提交时间规划到原终点。
    /// yzc: 避让规格批次 A：
    /// yzc: · §16.4 内核接受续程 = 原子写组提交新的业务移动路线并同时清除续程槽（转移，不再先提交后单独清）；
    /// yzc: · §16.3 触发 = 场地有变化，或到了定时重试拍（场地没变也重试）；同一请求同一拍最多试一次；待人工的不再自动试；
    /// yzc: · 已在原终点：空闲且无路线 / 残余（路线已凭停稳证据结束）= 业务段完成，清续程并记请求完成；
    /// yzc: · 车型静态图确认不可达（NoPath）才终止并记原因；其余失败保留，场上一变就重算
    /// </summary>
    public async Task RetryContinuationsAsync(int now, bool changed) {
        var list = _vehicles.Values.Where(v => v.Continuation != null)
            .OrderBy(v => v.Continuation!.Job.Key).ToList();   // yzc: 编排层 #12：按续程请求自带的完整定序键
        foreach (var v in list) {
            var c = v.Continuation!;
            if (c.ManualRequired || !RequestTracker.ContinuationEligible(v)) continue;
            if (v.LastConfirmed.CellIdx == c.GoalCell) {
                if (await _requests.ClearContinuationAsync(v, null).ConfigureAwait(false) && c.Job.RequestId is string rid) RequestTracker.FinishRequest(v, rid);
                continue;
            }
            // 原终点上还停着别的车就先不回去：它可能在等提升机，按它的计划提前开回去只会又把出口堵上
            if (_vehicles.Values.Any(u => u != v && u.OccupiedCells().Contains(c.GoalCell))) continue;
            if (!changed && now < v.NextRetryTick) continue;
            if (v.LastTrialTick == now) continue;
            v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
            var res = await _dispatch.PlanAndDispatchAsync(v, c.GoalCell, c.Job, false, null, isReplan: false,
                                      intent: new CommitIntent(RoutePurpose.BusinessMove, null, v.Pending, "续程")).ConfigureAwait(false);
            if (res.Outcome is CommitOutcome.Committed or CommitOutcome.DispatchUnknown) {
                _journal.Raise(AlarmLevel.Info, AlarmKind.EvasionContinuation, v.RmsId,
                      $"车{v.RmsId} 临时退让结束，续程到原终点 Cell{c.GoalCell}（请求 {c.Job.RequestId}）：{res.Message}");
            } else if (res.FailReason == RouteFailReason.NoPath) {
                RequestTracker.DeclareEnd(v, c.Job.RequestId, RequestOutcome.Unreachable, null, $"续程原终点 Cell{c.GoalCell} 在车型静态图上不可达");   // yzc: 【章节12-Shk-策略模块】E-13
                if (await _requests.ClearContinuationAsync(v, "原终点在车型静态动作图上不可达，终止续程").ConfigureAwait(false) && v.ReqProgress != null) await _requests.SetReqProgressAsync(v, null).ConfigureAwait(false);
            }
        }
    }

    /// <summary>yzc: 避让决策日志（§11.1）：按场地配置的等级过滤；摘要级 = Info，完整级 = Debug</summary>
    public void EvasionLog(EvasionLogDetail detail, VehicleRuntime v, string msg) {
        if (_evasionCfg.LogDetail < detail) return;
        _journal.Raise(detail == EvasionLogDetail.Full ? AlarmLevel.Debug : AlarmLevel.Info, AlarmKind.EvasionDecision, v.RmsId, msg);
    }
}
