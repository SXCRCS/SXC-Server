using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 避让（docs/避让综合设计.md）：选停点 RankSpots 是唯一的选点方法，空闲让位、驮货等待、满电离桩（派车层经 PickParking 调）和顶死退让（TryEvadeAsync）共用；
/// 顶死 / 挂起超时时提交临时退让路线并记续程，临时路线结束后续程回原终点 RetryContinuations。
/// 只在循环线程上调用；只依赖规划提交、请求记账、货位状态、资源账本 / 目录、内核日志 / 拍号，不回调上层领域服务（由活性模块调用）。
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
        _spots = new SpotMap(ctx.Map);
        _segments = new RoadSegments(ctx.Map, _spots);
        _stats = new EvasionStats(_segments);
        _ticks = ctx.Ticks;
        _journal = ctx.Journal;
        _goods = goods;
        _requests = requests;
        _dispatch = dispatch;
    }

    // ==================== 选停点 ====================

    /// <summary>选点条件。Obstacles = 当障碍的格；Avoid = 另外不能停的格；ExcludeSoft = 不看这些车的预约（它们正等着本车让开）；GoalCell = 之后要去的终点；NearGoal = 驮着货等，停得离终点近；ShortStop = 顶死短停，允许停轨道；Gone = 当作已经开走的车（向外扩散试算用）</summary>
    public sealed record SpotQuery(int? GoalCell = null, int? ConflictCell = null, IReadOnlySet<int>? Obstacles = null, IReadOnlySet<int>? Avoid = null,
        IReadOnlySet<int>? ExcludeSoft = null, bool ShortStop = false, IReadOnlySet<int>? Gone = null, bool NearGoal = false);

    public sealed record Spot(int CellIdx, Route Route, PlanBasis Basis, SpotCost Cost);

    /// <summary>本次选点的场上情况：Occupied = 别的车占着的格；NoStop = 不能停的格（别的车要走的、所在的通道，任务要用的）；剩余路线用来算重叠</summary>
    private sealed record Field(Pose Start, HashSet<int> Occupied, HashSet<int> NoStop, HashSet<int> OtherCells, HashSet<(int From, int To)> OtherMoves, List<int> OtherAt);

    /// <summary>
    /// 给这台车选停点，按代价从小到大返回算得出路线的候选（一个都没有返回空）。
    /// 先按 步数 + 停放 + 回程 粗算排序，再一批一批精算路线，一批里有能去的就停
    /// </summary>
    public List<Spot> RankSpots(VehicleRuntime v, SpotQuery q)
    {
        var f = FieldOf(v, q);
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
            .Where(c => StopReject(v, c.CellIdx, q, f) is null)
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

    private static double CellSeconds(VehicleRuntime v) =>
        v.Model.GetDuration(new MoveAction(MoveKind.MoveStraight), new MotionContext(TravelAxis.Main, v.Height, v.Load, false, v.TimingMultiplier)).TotalSeconds;

    /// <summary>停放代价：轨道、预留货位、两头通的通道、待派任务的通道、周围的车</summary>
    private double StopSeconds(int cell, Field f)
    {
        var (c, x) = (_evasionCfg, _map.Cells[cell]);
        return (Traffic.Reserved.Contains(cell) ? -c.ReservedBonusSeconds : x.Type == CellType.Road ? c.TrackSeconds : _spots.IsThroughLane(cell) ? c.ThroughLaneSeconds : 0)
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
            cells.UnionWith(RemainingCells(u));
            if (u.LastConfirmed.Layer == start.Layer) at.Add(u.LastConfirmed.CellIdx);
            if (u.Route is { } r && !u.IsFrozen)
                for (int s = Math.Max(1, u.ConfirmedStep + 1); s <= r.LastStep; s++) moves.Add((r.Poses[s - 1].CellIdx, r.Poses[s].CellIdx));
        }
        var noStop = new HashSet<int>(Traffic.Active);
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
        bool typeOk = m.Type == CellType.Cell || m.Type == CellType.Road && q.ShortStop && !_spots.IsJunction(cell) && !_spots.IsLiftLine(cell);
        if (!typeOk && !(Traffic.Reserved.Contains(cell) && m.Type is not (CellType.Wall or CellType.Charger))) return $"类型 {m.Type} 不能停，或是路口 / 层间线";
        if (v.Load == LoadState.Loaded ? m.LoadedNoEntry || _goods.GetCell(cell) : m.EmptyNoEntry) return "本车不能进";
        return ParkedReject(v, cell, f);
    }

    /// <summary>停稳后占着的每一格都要满足的条件（停点和车尾）</summary>
    private string? ParkedReject(VehicleRuntime v, int cell, Field f) =>
        _map.Cells[cell].NoStop || v.Load == LoadState.Loaded && _map.Cells[cell].LoadedNoStop ? "是禁停格"
        : _keyCells.Contains(cell) ? "是关键格"
        : f.Occupied.Contains(cell) ? "被别的车占用 / 隔离"
        : f.NoStop.Contains(cell) ? "别的车要走，或任务要用" : null;

    /// <summary>最终停靠检查：按路线实际末步姿态求停靠占格（车尾也算时含驶入占格）逐格判。返回拒绝原因，null = 通过</summary>
    private string? FinalStopReject(VehicleRuntime v, Route r, SpotQuery q, Field f)
    {
        if (r.Poses.Count < 2) return "路线没有换格";
        int stop = r.Poses[r.LastStep].CellIdx;
        if (StopReject(v, stop, q, f) is string bad) return $"停点 Cell{stop} {bad}";
        if (_cfg.TailCells != TailCellMode.AlwaysOn) return null;
        // 新路线第 0 步 = 旧路线已许可步，起点 Entry 取旧路线进入该步的占格（与合法停点表同一口径）
        var entry = v.Route != null && v.GrantedStep >= 0 ? PermitService.EntryCells(v, v.Route, v.GrantedStep).ToList() : null;
        foreach (int c in PermitService.EntryCells(v, r, r.LastStep, entry).Where(c => c != stop))
            if (ParkedReject(v, c, f) is string tail) return $"停靠占格 Cell{c} {tail}";
        return null;
    }

    /// <summary>停着没有目标的车 u 是不是被 v 堵在里面：现在哪儿也去不了，v 让开就能走</summary>
    public bool ShutInBy(VehicleRuntime u, VehicleRuntime v)
    {
        if (u.IsFrozen || u.Route is not null || RequestTracker.WaitingGoal(u) is not null) return false;
        var q = new SpotQuery(Avoid: _catalog.Lanes.TryGet(u.LastConfirmed.CellIdx, out var lane, out _) ? lane.Cells.ToHashSet() : null);
        return RankSpots(u, q).Count == 0 && RankSpots(u, q with { Gone = new HashSet<int> { v.RmsId } }).Count > 0;
    }

    /// <summary>派车层给停着的车选一个久停的点（不停轨道）；选不出返回 null</summary>
    public int? PickParking(int rmsId, SpotQuery q)
    {
        if (!_vehicles.TryGetValue(rmsId, out var v) || v.Route is not null || v.LastConfirmed is null) return null;
        var best = RankSpots(v, q).FirstOrDefault();
        if (best is not null) EvasionLog(EvasionLogDetail.Summary, v, $"车{rmsId} 选停点 Cell{best.CellIdx}，代价 {best.Cost}");
        return best?.CellIdx;
    }

    // ==================== 顶死 / 挂起超时：临时退让 ====================

    /// <summary>这台车现在在做、或排着队的作业</summary>
    public static JobContext? JobOf(VehicleRuntime v) => v.ActiveJob ?? v.Pending?.Job ?? v.Continuation?.Job;

    /// <summary>退让结束后要去的终点；已经在临时退让中（续程未完成）就沿用最初的原终点，避免“退让的终点”被当成原终点</summary>
    private static int GoalOf(VehicleRuntime v) =>
        v.Route is not { } r ? RequestTracker.WaitingGoal(v)!.Value : v.Continuation?.GoalCell ?? v.ReqProgress?.GoalCell ?? r.Poses[r.LastStep].CellIdx;

    private bool HasGoal(VehicleRuntime v) => v.Route is not null || RequestTracker.WaitingGoal(v) is not null;

    private static SpotQuery EvadeQuery(VehicleRuntime v, IEnumerable<int> obstacles, int? conflictCell, IReadOnlySet<int>? excludeSoft) =>
        new(GoalOf(v), conflictCell, obstacles.ToHashSet(), ExcludeSoft: excludeSoft, ShortStop: true);

    /// <summary>退让负担 R（秒，设计第 4 节）：几台车互相堵着时，R 最小的退；没有能退的点为无穷大</summary>
    public double BurdenOf(VehicleRuntime v, IEnumerable<int> obstacles, int? conflictCell, IReadOnlySet<int>? excludeSoft)
    {
        return JobOf(v) is not null && RankSpots(v, EvadeQuery(v, obstacles, conflictCell, excludeSoft)).FirstOrDefault() is { } best ? BurdenOf(v, best) : double.PositiveInfinity;
    }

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
    /// 临时退让：绕行已失败后调用；预算由调用方计过一次（“重规划含临时退让”，不重复计）。起点始终是本车第 已许可步 步。
    /// 只有“确定无副作用”的提交失败才换下一个候选；落库失败 / 结果不明停止本轮，下发结果未知按已提交处理。全程期限在接受时固定，写进续程记录。
    /// 成功返回 true（临时路线已提交）
    /// </summary>
    public async Task<bool> TryEvadeAsync(VehicleRuntime v, IEnumerable<int> obstacles, EvasionTrigger trig, string why, IReadOnlySet<int>? excludeSoft = null, Spot? only = null) {
        int origGoal = GoalOf(v);
        var q = EvadeQuery(v, obstacles, trig.ConflictCell, excludeSoft);
        string head = $"车{v.RmsId} {why}（阻塞方 {(trig.BlockerRmsId is int b ? "车" + b : "无")}，冲突格 {(trig.ConflictCell is int cc ? "Cell" + cc : "无")}，原终点 Cell{origGoal}）";
        var spots = only is null ? RankSpots(v, q) : [only];   // only = 向外扩散时已经选好的点：选的时候假设外面的车已走开，这里按现在的情况重算
        foreach (var spot in spots) {
            var (route, basis) = (spot.Route, spot.Basis);
            // 选点期间可能跨拍，提交要求规划依据与提交同拍：按新依据重算本候选
            if (only is not null || _ticks.Now != basis.BuiltAtTick) {
                basis = _dispatch.MakePlanBasis(v, q.Obstacles, excludeSoft, spot.CellIdx);
                route = _dispatch.PlanRoute(v, basis, spot.CellIdx, route.RouteId);
                if (!route.Success) { EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{spot.CellIdx} 跨拍重算后不可行，放弃"); continue; }
            }
            if (await _dispatch.NewRouteIdAsync(v).ConfigureAwait(false) is not string newId) return false;
            if (JobOf(v) is not { } job) return false;   // 缺作业键不提交
            double tripTicks = Math.Max(route.TotalDuration * 1000.0 / _map.TickMs * _cfg.EvasionTripFactor, _cfg.EvasionTripMinTicks);
            // 嵌套退让保留续程上已有的待人工标记（只有人工 ResumeRequest 才能清）
            var cont = (v.Continuation ?? new ContinuationRecord(origGoal, job, newId)) with { TripDeadlineUtc = _clock.UtcNow + _requests.TicksToSpan(tripTicks), ManualRequired = v.Continuation?.ManualRequired ?? false };
            // 没有路线的车：排队请求转成续程，退让结束后接着去原目标；最终停靠按提交时的场上情况再查一次
            var intent = new CommitIntent(RoutePurpose.TemporaryEvasion, cont, v.Route == null ? null : v.Pending, "临时退让", FinalStop: rt => FinalStopReject(v, rt, q, FieldOf(v, q)));
            var res = await _dispatch.CommitAndDispatchAsync(v, route with { RouteId = newId, Job = job }, basis, intent).ConfigureAwait(false);
            switch (res.Outcome) {
                case CommitOutcome.Committed:
                case CommitOutcome.DispatchUnknown:
                    v.EvadedAtTicks.RemoveAll(t => (_ticks.Now - t) * (long)_map.TickMs > 600_000);
                    v.EvadedAtTicks.Add(_ticks.Now);
                    _stats.Evaded(v, trig.ConflictCell ?? v.LastConfirmed.CellIdx, _map.Cells[spot.CellIdx].Type == CellType.Road || spot.Cost.Travel > _evasionCfg.ReserveNearSeconds, _ticks.Now);
                    EvasionLog(EvasionLogDetail.Summary, v, $"{head}：临时退让已接受，到 Cell{spot.CellIdx}，代价 {spot.Cost}（{spots.Count} 个可行候选）"
                        + $"{(res.Outcome == CommitOutcome.DispatchUnknown ? "；下发结果未知，按同一路线号重发对账" : "")}；退让完成后续程到 Cell{origGoal}");
                    return true;
                case CommitOutcome.PersistFailed:
                    _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, v.RmsId, $"{head}：候选 Cell{spot.CellIdx} 落库失败，停止本轮避让：{res.Message}");
                    return false;
                default:
                    EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{spot.CellIdx} 放弃——{res.Message}");
                    break;
            }
        }
        _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, v.RmsId, $"{head}：找不到能退让的点，继续等待");
        return false;
    }

    // ==================== 都退不了：向外一圈圈让（设计第 5 节）====================

    /// <summary>一台车让到哪、它的退让负担</summary>
    private sealed record Step(VehicleRuntime V, Spot Spot, double Burden);

    /// <summary>
    /// 这几台车都没处退：找出挡住退路的车，让它们先走开。整组都有落脚点才执行，从最外面的车开始动；里面的车接着走，走不了就等下一轮（那时外面的已经让开）。
    /// 返回有没有动起来；都不行就告警写明原因
    /// </summary>
    public async Task<bool> EvadeOutwardAsync(IReadOnlyList<VehicleRuntime> stuck, string why)
    {
        if (stuck.Count == 0) return false;
        var group = stuck.Select(v => v.RmsId).ToHashSet();
        // 组里别的车都停着在等：占着的格当障碍，它们后面的预约不作数
        HashSet<int> Cells(VehicleRuntime v) => stuck.Where(u => u != v).SelectMany(u => u.OccupiedCells()).ToHashSet();
        HashSet<int> Others(VehicleRuntime v) => group.Where(id => id != v.RmsId).ToHashSet();
        var blockedBy = new Dictionary<int, HashSet<int>>();
        int searches = 24;   // 一次最多选这么多次点，免得车多时算太久
        var best = _evasionCfg.OutwardLayers <= 0 ? null : stuck.Where(v => JobOf(v) is not null && HasGoal(v)).Select(v => Outward(v, new HashSet<int>(), group, new HashSet<int>(), _evasionCfg.OutwardLayers, helping: false))
            .Where(p => p is not null).OrderBy(p => p!.Sum(x => x.Burden)).FirstOrDefault();
        if (best is null)
        {
            foreach (var v in stuck) _stats.NoSpot(v, ConflictCellOf(v) ?? v.LastConfirmed.CellIdx);
            _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, stuck[0].RmsId, $"车{string.Join("、", group.Order())} {why}：都退不了，向外 {_evasionCfg.OutwardLayers} 层也让不开，请人工处理："
                + string.Join("；", stuck.Select(v => $"车{v.RmsId} 在 Cell{v.LastConfirmed.CellIdx}，" + (blockedBy.TryGetValue(v.RmsId, out var by) && by.Count > 0 ? $"退路被车{string.Join("、", by.Order())} 挡住{(by.Any(id => _vehicles[id].IsFrozen) ? "（有故障 / 离线的车）" : "")}" : "没有能停的格"))));
            return false;
        }
        EvasionLog(EvasionLogDetail.Summary, best[0].V, $"车{string.Join("、", group.Order())} {why}：都退不了，向外让：" + string.Join(" → ", best.Select(s => $"车{s.V.RmsId} 到 Cell{s.Spot.CellIdx}")));
        for (int i = 0; i < best.Count; i++)
        {
            var (v, spot, _) = best[i];
            if (!await _requests.RecoveryAllowedAsync(v, why).ConfigureAwait(false)) return i > 0;
            v.LastReplanTick = _ticks.Now;
            bool ok = HasGoal(v) ? await TryEvadeAsync(v, Cells(v), new EvasionTrigger(null, ConflictCellOf(v)), why, Others(v), spot).ConfigureAwait(false) : await StepAsideAsync(v, spot, Cells(v), Others(v), why).ConfigureAwait(false);
            if (!ok) return i > 0;
            if (HasGoal(v) && v.Continuation is not null) await _requests.CountRecoveryAsync(v).ConfigureAwait(false);
        }
        return true;

        // v 让到哪、为它让路的车先让到哪（先动的在前）；taken = 前面的车要走、要停的格；fixedCars = 不能再叫它让的车；moved = 前面已经安排走开的车；helping = 是被叫来让路的，先看自己有没有地方去
        List<Step>? Outward(VehicleRuntime v, IReadOnlySet<int> taken, IReadOnlySet<int> fixedCars, IReadOnlySet<int> moved, int layers, bool helping)
        {
            if (searches-- <= 0) return null;
            int layer = v.LastConfirmed.Layer;
            SpotQuery Query(IReadOnlySet<int>? gone) => HasGoal(v) ? EvadeQuery(v, Cells(v), ConflictCellOf(v), Others(v)) with { Avoid = taken, Gone = gone } : new SpotQuery(Obstacles: Cells(v), Avoid: taken, ExcludeSoft: Others(v), Gone: gone);
            if (helping && RankSpots(v, Query(moved)).FirstOrDefault() is { } direct) return [new Step(v, direct, BurdenOf(v, direct))];
            if (layers <= 0) return null;
            var near = _vehicles.Values.Where(u => u != v && !fixedCars.Contains(u.RmsId) && !moved.Contains(u.RmsId) && u.LastConfirmed?.Layer == layer).ToList();
            var gone = near.Where(CanStepAside).Select(u => u.RmsId).ToHashSet();
            foreach (var spot in gone.Count == 0 ? [] : RankSpots(v, Query(gone.Union(moved).ToHashSet())).Take(3))
            {
                var way = spot.Route.Poses.SelectMany(p => _catalog.Lanes.GuardOf(p.CellIdx).Append(p.CellIdx)).ToHashSet();
                var inWay = near.Where(u => gone.Contains(u.RmsId) && u.OccupiedCells().Overlaps(way)).OrderBy(u => u.RmsId).ToList();
                if (!blockedBy.TryGetValue(v.RmsId, out var by)) blockedBy[v.RmsId] = by = new();
                by.UnionWith(inWay.Select(u => u.RmsId));
                var steps = new List<Step>();
                var used = new HashSet<int>(taken); used.UnionWith(way);
                var held = new HashSet<int>(fixedCars) { v.RmsId };
                var left = new HashSet<int>(moved);
                foreach (var u in inWay)
                {
                    if (left.Contains(u.RmsId)) continue;   // 给前面的车让路时已经安排走了
                    if (Outward(u, used, held, left, layers - 1, helping: true) is not { } sub) { steps = null; break; }
                    steps!.AddRange(sub);
                    left.UnionWith(sub.Select(s => s.V.RmsId));
                    used.UnionWith(sub.SelectMany(s => s.Spot.Route.Poses.Select(p => p.CellIdx)));
                }
                if (steps is not null && inWay.Count > 0) { steps.Add(new Step(v, spot, BurdenOf(v, spot))); return steps; }
            }
            // 故障、离线的车不参与，只写进告警
            var frozen = near.Where(u => u.IsFrozen).Select(u => u.RmsId).ToHashSet();
            if (frozen.Count > 0 && searches-- > 0 && RankSpots(v, Query(near.Select(u => u.RmsId).Union(moved).ToHashSet())).FirstOrDefault() is { } ideal)
            {
                var way = ideal.Route.Poses.Select(p => p.CellIdx).ToHashSet();
                if (!blockedBy.TryGetValue(v.RmsId, out var by)) blockedBy[v.RmsId] = by = new();
                by.UnionWith(near.Where(u => u.OccupiedCells().Overlaps(way)).Select(u => u.RmsId));
            }
            return null;
        }
    }

    /// <summary>能叫它让路：停着没事的车、排着队的车、停在许可末端等别人的车；在桩上、正在取放货、收尾、故障离线的不行</summary>
    private bool CanStepAside(VehicleRuntime v) =>
        !v.IsFrozen && !v.CancelRequested && v.Residual is null && RouteDispatcher.CommitBlockedReason(v) is null && _map.Cells[v.LastConfirmed.CellIdx].Type != CellType.Charger
        && (v.Route is { } r ? LivenessMonitor.IsWaiting(v) && v.GrantedStep < r.LastStep && v.ActiveJob is not null
            : v.State == VehicleState.Idle && !(v.ServiceClaim is { } sc && !_requests.IsFenced(sc.JobId, sc.ClaimVersion)));

    /// <summary>没有任务的空闲车给别人让路：内核直接派它去停点，走到就算完，不用回来</summary>
    private async Task<bool> StepAsideAsync(VehicleRuntime v, Spot spot, IEnumerable<int> obstacles, IReadOnlySet<int> others, string why)
    {
        if (await _requests.NewRequestIdAsync(v).ConfigureAwait(false) is not string rid) return false;
        var job = new JobContext(null, new OrderKey(-1, _clock.UtcNow, v.RmsId), RequestId: rid);
        var res = await _dispatch.PlanAndDispatchAsync(v, spot.CellIdx, job, false, obstacles, isReplan: false, others, new CommitIntent(RoutePurpose.BusinessMove, null, null, "让路")).ConfigureAwait(false);
        EvasionLog(EvasionLogDetail.Summary, v, $"车{v.RmsId} {why}：给别的车让路，到 Cell{spot.CellIdx}：{res.Message}");
        return res.Accepted;
    }

    // ==================== 避让统计、软单向（设计第 10 节）====================

    public void HeadOn(VehicleRuntime v) => _stats.HeadOn(ConflictCellOf(v) ?? v.LastConfirmed.CellIdx);
    public void TrackStats() => _stats.Track(_vehicles.Values, _ticks.Now, _map.TickMs / 1000.0);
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
    /// yzc: · §16.2 续程成功提交计一次自动恢复（退一步→续回来→再退的循环会被预算截住）；
    /// yzc: · 已在原终点：空闲且无路线 / 残余（路线已凭停稳证据结束）= 业务段完成，清续程并记请求完成；
    /// yzc: · 车型静态图确认不可达（NoPath）才终止并记原因；其余失败保留，由期限扫描兜底
    /// </summary>
    public async Task RetryContinuationsAsync(int now, bool changed) {
        var list = _vehicles.Values.Where(v => v.Continuation != null)
            .OrderBy(v => v.Continuation!.Job.Key).ToList();   // yzc: 编排层 #12：按续程请求自带的完整定序键
        foreach (var v in list) {
            var c = v.Continuation!;
            if (c.ManualRequired || !RequestTracker.ContinuationEligible(v)) continue;
            if (v.LastConfirmed.CellIdx == c.GoalCell) {
                if (await _requests.ClearContinuationAsync(v, null).ConfigureAwait(false) && c.Job.RequestId is string rid) await _requests.FinishRequestAsync(v, rid).ConfigureAwait(false);
                continue;
            }
            // 原终点上还停着别的车就先不回去：它可能在等提升机，按它的计划提前开回去只会又把出口堵上，来回几次就把恢复次数用完
            if (_vehicles.Values.Any(u => u != v && u.OccupiedCells().Contains(c.GoalCell))) continue;
            if (!changed && now < v.NextRetryTick) continue;
            if (v.LastTrialTick == now) continue;
            if (v.ReqProgress is { Exhausted: true }) continue;   // yzc: §16.2：自动恢复已停止（预算 / 时限），续程也是自动恢复，等人工
            v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
            var res = await _dispatch.PlanAndDispatchAsync(v, c.GoalCell, c.Job, false, null, isReplan: false,
                                      intent: new CommitIntent(RoutePurpose.BusinessMove, null, v.Pending, "续程")).ConfigureAwait(false);
            if (res.Outcome is CommitOutcome.Committed or CommitOutcome.DispatchUnknown) {
                await _requests.CountRecoveryAsync(v).ConfigureAwait(false);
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

/// <summary>触发避让的上下文：谁挡住我、冲突格</summary>
internal sealed record EvasionTrigger(int? BlockerRmsId, int? ConflictCell);
