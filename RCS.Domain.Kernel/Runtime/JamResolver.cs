using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 堵车处理的唯一入口（docs/审查/堵车不靠时间判断-方案.md）：有车刚停下来等、以及每秒兜底各调一次 ResolveAsync。
/// 只看状态，不数秒：挡路的车在走、取放货、乘梯、等提升机 → 正常等，多久都不动；故障、停着没事、互相等着 → 当场处理。
/// 办法从轻到重一次试完：换路 → 让开 → 叫别的车让 → 放宽停车限制；都不行就报给派车层（TakeJams），由它放回一单。
/// 不会来回折腾：同一个场面（这几台车的位置、目标、载货）下执行过的办法不重复；有车离终点更近了就从头来。
/// 进了层间线、轿厢的车不动它（LiftZone）：不换路、不让，任务也不放回，只叫外面的车让。
/// 只在循环线程上调用。
/// </summary>
internal sealed class JamResolver(RuntimeContext ctx, GoodsState goods, PermitService permits, RequestTracker requests, RouteDispatcher dispatch, EvasionService evasion)
{
    // 执行过的办法：让到哪一格记格号，其余记下面几个负数
    private const int Detour = -1, Resequence = -2, Swap = -3;

    private sealed record Jam(JamReport Report, int Scene, IReadOnlyList<VehicleRuntime> Cars);

    /// <summary>一组堵着的车试过什么。Progress = 各车离终点最近到过多近；Hopeless = 都不行时场上的样子，没变就不用再算；Report = 那时报给派车层的</summary>
    private sealed class Attempts(string progress)
    {
        public readonly string Progress = progress;
        public readonly HashSet<(int Scene, int RmsId, int Act)> Done = new();
        public int? Hopeless;
        public Jam? Report;
        public bool Told;
    }

    private readonly SiteMap _map = ctx.Map;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly ReservationTable _table = ctx.Table;
    private readonly ResourceCatalog _catalog = ctx.Catalog;
    private readonly ResourceLedger _ledger = ctx.Ledger;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly StoreQueue _saves = ctx.Saves;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly GoodsState _goods = goods;
    private readonly PermitService _permits = permits;
    private readonly RequestTracker _requests = requests;
    private readonly RouteDispatcher _dispatch = dispatch;
    private readonly EvasionService _evasion = evasion;
    private readonly LiftZone _lifts = ctx.Lifts;

    private readonly Dictionary<string, Attempts> _attempts = new(StringComparer.Ordinal);   // 哪几台车 → 试过什么
    private readonly List<Jam> _reports = new();   // 等派车层来取
    private readonly HashSet<int> _known = new();   // 已经看到停下来等的车
    private readonly Dictionary<int, List<int>> _queuedOn = new();   // 没有路线、在排队的车 → 上次看的时候在等谁

    /// <summary>停在路上等的车各在等谁（界面和派车层看）；没有路线、在排队的 Step = -1，等的是自己 = 没有车挡着，就是没有路</summary>
    public IReadOnlyList<WaitEdgeView> Edges => _vehicles.Values.Where(Waits).SelectMany(v => v.IsHalted
        ? v.HoldBlocker!.Blockers.Select(b => new WaitEdgeView(v.RmsId, b, v.HoldBlocker.Step, v.HoldBlocker.Reason))
        : _queuedOn.GetValueOrDefault(v.RmsId, []).Select(b => new WaitEdgeView(v.RmsId, b, -1, WaitReason.Occupied))).ToList();

    public void Clear() { _attempts.Clear(); _reports.Clear(); _known.Clear(); _queuedOn.Clear(); }

    /// <summary>
    /// 停下来等的车：停在放行末端拿不到下一步；没有路线、在排队 / 让完等着回去；断线回来、剩下的路在排队重算。
    /// 等站台的不算：站台好了自己会走，不换路、不放回。写库没写成、下发没结论的也不算：这时不重新判放行，记着的挡路车可能早就走了，不能去叫它让；和别的车占了同一格、停住的一样
    /// </summary>
    private bool Waits(VehicleRuntime v) => v.IsHalted && !v.WaitsPort && v.Freeze is null && v.Overlap is null || Queued(v) || Resuming(v);
    /// <summary>断线回来：预约没了，放行的已经走完，剩下的路在排队重算</summary>
    private bool Resuming(VehicleRuntime v) => v.State == VehicleState.Working && v.Route is { } r && !_table.HasRoute(r.RouteId) && v.Pending is not null
        && !v.HasUnwalkedGrant && !v.HasUnwalkedResidual && !v.PlanningInFlight && !v.CancelRequested && RouteDispatcher.CommitBlockedReason(v) is null && !RequestTracker.IsManualRequired(v);
    private static bool Queued(VehicleRuntime v) => v.State == VehicleState.Idle && v.Route is null && v.Residual is null && !v.PlanningInFlight
        && RequestTracker.WaitingGoal(v) is not null && RouteDispatcher.CommitBlockedReason(v) is null && !RequestTracker.IsManualRequired(v);

    /// <summary>停着没事：没有路线、没有要去的地方，也不在取放货（取放货停下来等人处理的也算）</summary>
    private bool Parked(VehicleRuntime v) => v.State == VehicleState.Idle && v.Route is null && v.Residual is null && !v.PlanningInFlight
        && RequestTracker.WaitingGoal(v) is null && (!_evasion.Busy(v) || _evasion.Traffic.Pinned?.Contains(v.RmsId) == true);

    /// <summary>自己不会走开的车：故障、离线、有路不走、重启后等空闲、待人工、到了终点一直不报完成、停着没事、停在口外等站台、和别的车占了同一格</summary>
    private bool Dead(VehicleRuntime v) => v.WaitsPort || v.IsFrozen || v.IsStalled || v.AwaitsIdle || v.Overlap is not null || RequestTracker.IsManualRequired(v)
        || v.Route is { } r && v.FinishEvidenceRouteId == r.RouteId || Parked(v);

    /// <summary>有没有车刚停下来等（上次看过以后）</summary>
    public bool AnyNewlyWaiting()
    {
        bool fresh = false;
        foreach (var v in _vehicles.Values)
            if (Waits(v)) fresh |= _known.Add(v.RmsId); else _known.Remove(v.RmsId);
        return fresh;
    }

    public async Task ResolveAsync()
    {
        _reports.RemoveAll(r => !r.Report.Swap);   // 还堵着的，下面会再报
        if (_state.RunState != SiteRunState.Running) return;
        AnyNewlyWaiting();
        if (_known.Count == 0) return;
        var nodes = Graph();
        var jam = WaitGraph.Analyze(nodes.Values.ToList());
        var rings = jam.Cycles.Where(c => c.Count > 1).ToList();
        var acted = new HashSet<int>();   // 这一次已经有办法的车
        foreach (var ring in rings)
        {
            var cars = ring.Select(id => _vehicles[id]).ToList();
            if (cars.All(Waits) && await TryUnblockAsync(cars, []).ConfigureAwait(false)) acted.UnionWith(ring);
        }
        await ResequenceAsync().ConfigureAwait(false);
        // 没有连成圈，但等的车自己不会走开
        var ringed = rings.SelectMany(c => c).ToHashSet();
        foreach (var v in jam.Deadlocked.Where(id => !ringed.Contains(id)).Select(id => _vehicles[id]).Where(Waits).OrderBy(PermitService.KeyOf).ToList())
        {
            var blockers = nodes[v.RmsId].Blockers.Where(id => id != v.RmsId && jam.Deadlocked.Contains(id)).ToList();
            if (Waits(v) && !blockers.Any(acted.Contains) && await TryUnblockAsync([v], blockers.Select(id => _vehicles[id]).ToList()).ConfigureAwait(false)) acted.Add(v.RmsId);
        }
    }

    /// <summary>处理一组，出错只跳过这一组，下一拍再试</summary>
    private async Task<bool> TryUnblockAsync(IReadOnlyList<VehicleRuntime> group, IReadOnlyList<VehicleRuntime> blockers)
    {
        bool acted = false;
        await _guard.RunAsync("处理堵车", group[0].RmsId, async () => acted = await UnblockAsync(group, blockers).ConfigureAwait(false)).ConfigureAwait(false);
        return acted;
    }

    /// <summary>谁在等谁。自己不会走开的车、以及没有车挡却过不去的车（格被封、算不出路），记成等自己</summary>
    private Dictionary<int, WaitNode> Graph()
    {
        var nodes = new Dictionary<int, WaitNode>();
        _queuedOn.Clear();
        foreach (var v in _vehicles.Values.Where(Waits))
        {
            if (!v.IsHalted) { nodes[v.RmsId] = new(v.RmsId, _queuedOn[v.RmsId] = OnPath(v)); continue; }
            var hold = v.HoldBlocker!;
            // 停着的车还占着提升机：换层没收尾，正常等
            var ids = hold.Blockers.Where(id => _vehicles.TryGetValue(id, out var u) && !(hold.Reason == WaitReason.ResourceBusy && Parked(u))).ToList();
            nodes[v.RmsId] = new(v.RmsId, hold.Blockers.Count == 0 ? [v.RmsId] : ids);
        }
        foreach (int id in nodes.Values.SelectMany(n => n.Blockers).Where(id => !nodes.ContainsKey(id) && Dead(_vehicles[id])).ToHashSet()) nodes[id] = new(id, [id]);
        return nodes;
    }

    /// <summary>
    /// 排队的车要走的路被谁占着：停着的位置、归它的通道和提升机，或已经排给它、还没走的路；路上没有车的，看谁正要到它脚下这一格来。
    /// 都没有，按现在的场上又刚算过、没有路：等的是自己。停着的车还占着提升机（换层没收尾）的正常等，返回空
    /// </summary>
    private List<int> OnPath(VehicleRuntime v)
    {
        var path = _evasion.RemainingCells(v);
        path.ExceptWith(v.OccupiedCells());
        var lifts = path.SelectMany(_catalog.FacilitiesAt).Select(f => f.Resource).Where(r => r.Kind == ResourceKind.Lift).ToHashSet();
        var riders = _vehicles.Values.Where(u => u != v && lifts.Any(l => _ledger.Holds(u.RmsId, l))).ToList();
        var by = _vehicles.Values.Where(u => u != v && (path.Overlaps(_evasion.HeldAgainst(v, [u])) || u.Route is not null && path.Overlaps(_evasion.RemainingCells(u)) || riders.Contains(u) && !Parked(u))).Select(u => u.RmsId).ToList();
        if (by.Count == 0) by = _vehicles.Values.Where(u => u != v && u.Route is not null && _evasion.RemainingCells(u).Contains(v.LastConfirmed.CellIdx)).Select(u => u.RmsId).ToList();
        return by.Count == 0 && riders.Count == 0 && v.NoWayVersion == _state.ChangeVersion ? [v.RmsId] : by;
    }

    /// <summary>
    /// 处理一组堵着的车：互相等成圈的几台（blockers 为空），或一台被不会走开的车挡住的。返回这次有没有办法（执行了一个，或在等派车层回话）。
    /// 一次只执行一个：执行完车动起来，自然就不在这里了；还堵着就接着试下一个
    /// </summary>
    private async Task<bool> UnblockAsync(IReadOnlyList<VehicleRuntime> group, IReadOnlyList<VehicleRuntime> blockers)
    {
        int now = _ticks.Now;
        string key = string.Join("、", group.Select(v => "车" + v.RmsId)), why = blockers.Count > 0 ? "被挡住" : group.Count > 1 ? "互相堵路" : "没有路走";
        string progress = string.Join(",", group.Select(v => $"{RequestTracker.CurrentRequestId(v)}:{v.ReqProgress?.BestDistance}"));
        bool isNew = !_attempts.TryGetValue(key, out var a);
        if (isNew || a!.Progress != progress) _attempts[key] = a = new Attempts(progress);
        if (a.Hopeless == Site(group)) { if (a.Report is { } told) _reports.Add(told); return false; }
        if (isNew && group.Count > 1) Audit(LivenessEventKind.JamDetected, group, null, $"检测到等待环：{key}");
        foreach (var v in group.OrderBy(PermitService.KeyOf)) if (v.IsHalted && _permits.Reevaluate(v)) return true;

        // 堵着的车自己的办法：挡路的换了车、挪了地方，就可以再试；叫别的车让的不看它们在哪，不然它让来让去没有完
        int scene = Scene(group), around = Scene(group.Concat(blockers));
        int SceneOf(VehicleRuntime v) => group.Contains(v) ? around : scene;
        bool NoIds() => _saves.OutOfIds;   // 有办法、只是路线号还没取到：不算没办法，也不接着试别的，下一拍再来
        bool Used(VehicleRuntime v, int act) => a.Done.Contains((SceneOf(v), v.RmsId, act));
        bool Did(VehicleRuntime v, int act, string what) { a.Done.Add((SceneOf(v), v.RmsId, act)); Audit(LivenessEventKind.JamResolved, group, v.RmsId, $"{key} {why}：车{v.RmsId} {what}"); return true; }
        bool ring = group.Count > 1, noWay = !ring && blockers.Count == 0;
        // 被挡的一台只有里面的车要靠它让开才出得来时才让；互相堵着的按退让负担从小到大：空车先让，载货后让
        var own = group.Where(CanMove).Select(v => (V: v, Spots: ring || blockers.Any(u => _evasion.ShutInBy(u, v)) ? _evasion.OwnSpots(v, group, Used) : []))
            .OrderBy(x => x.Spots.Count > 0 ? x.Spots[0].Burden : double.PositiveInfinity).ThenByDescending(x => EvasionService.JobOf(x.V)?.Key ?? PermitService.KeyOf(x.V)).ToList();

        // 两台都是去取货的：各自掉头做对方的单更快，就请派车层重新配车
        if (_reports.Any(r => r.Report.Swap && r.Cars.SequenceEqual(group))) return true;
        if (group.Count == 2 && !Used(group[0], Swap) && SwapIsFaster(group[0], group[1], own.Where(x => x.Spots.Count > 0).Select(x => x.Spots[0].Spot.Cost.Total).DefaultIfEmpty(double.PositiveInfinity).Min()))
        {
            Report(group, group, swap: true);
            return Did(group[0], Swap, $"和车{group[1].RmsId} 都还没取货，请派车层重新配车");
        }

        // 先把每台车的换路都试完，再试让开：能换路就谁都不用停下来让
        foreach (var (v, _) in own)
        {
            var others = group.Concat(blockers).Where(u => u != v).ToList();
            // 只有隔离格挡着时没有别的车，把那一格当障碍；一格都没有，就照原来的终点和用途重算
            var closed = others.Count > 0 ? _evasion.HeldAgainst(v, others) : EvasionService.ConflictCellOf(v) is int c ? [c] : [];
            // 排队的车：挡它的都没有路线，重试排队时已经绕着它们算过；有路线的停着不走，它们的计划不作数，再算一次
            if ((v.Route is not null || others.Any(u => u.Route is not null)) && !Used(v, Detour)
                && await _dispatch.ReplanAsync(v, closed.Count > 0 ? closed : null, why, others.Select(u => u.RmsId).ToHashSet()).ConfigureAwait(false)) return Did(v, Detour, "换路");
            if (NoIds()) return false;
        }
        foreach (var (v, spots) in own)
        {
            foreach (var step in spots)
            {
                if (await _evasion.GoAsync(step, group, why).ConfigureAwait(false)) { if (ring) _evasion.HeadOn(v); return Did(v, step.Spot.CellIdx, $"让到 Cell{step.Spot.CellIdx}"); }
                if (NoIds()) return false;
            }
        }
        // 没有车挡着、就是没有路：谁让都没用，车也不用挪，直接报给派车层
        string stuck = "路上没有车挡着，是路不通（格被隔离、有货挡着，或提升机、充电位停用）";
        foreach (bool relaxed in noWay ? [] : new[] { false, true })
        {
            var (steps, reason) = _evasion.AskOthers(group, blockers, Used, relaxed);
            stuck = reason;
            bool moved = false;
            foreach (var s in steps)
            {
                if (!await _evasion.GoAsync(s, group, why, relaxed).ConfigureAwait(false)) break;
                moved = Did(s.V, s.Spot.CellIdx, $"让路到 Cell{s.Spot.CellIdx}{(relaxed ? "（放宽停车限制）" : "")}");
            }
            if (moved) return true;
            if (NoIds()) return false;
        }
        if (_ticks.Now != now) return false;   // 算的时候跨了拍，算出来的路提交不了：不算没办法，下一拍再来
        a.Hopeless = Site(group);
        a.Report = group.Where(v => !_lifts.Inside(v)).ToList() is { Count: > 0 } cars ? Report(cars, ring ? group : blockers, swap: false) : null;
        if (a.Told) return false;
        a.Told = true;
        if (!noWay) _evasion.NoSpot(group);
        _journal.Raise(AlarmLevel.Info, AlarmKind.EvasionFailed, group[0].RmsId, $"{key} {why}：{(noWay ? "" : "都退不了，放宽停车限制也让不开，")}场上有变化再试：{stuck}");
        Audit(LivenessEventKind.JamUnsolved, group, null, $"{key} {why}：{stuck}");
        return false;
    }

    /// <summary>能换路、能让的车：路线还可以替换，后面还有没放行的步</summary>
    private bool CanMove(VehicleRuntime v) => _dispatch.CanReroute(v) && !_lifts.Inside(v) && EvasionService.JobOf(v) is not null;

    /// <summary>两台都空着去取货：换过来各走各的，比一台让开再回来省时间</summary>
    private bool SwapIsFaster(VehicleRuntime a, VehicleRuntime b, double yieldSeconds)
    {
        bool Picking(VehicleRuntime v) => v.Load == LoadState.Empty && CanMove(v) && EvasionService.JobOf(v) is { JobId: not null, RequestId: string id, Loaded: false } && _requests.LedgerOf(id)?.Admission is { Service: true, Segment: 1 };
        if (!Picking(a) || !Picking(b)) return false;
        int ga = EvasionService.GoalOf(a)!.Value, gb = EvasionService.GoalOf(b)!.Value;
        double Go(VehicleRuntime v, int goal) => _requests.StaticDistance(v, v.LastConfirmed.CellIdx, goal) is var d && d < DistanceCache.Unreachable ? d * EvasionService.CellSeconds(v) : double.PositiveInfinity;
        return Go(a, gb) + Go(b, ga) < Go(a, ga) + Go(b, gb) + yieldSeconds;
    }

    /// <summary>后车已经停在这一格前面、排在它前面的车过了点还没到：让晚点的车重新排时间，后车先走</summary>
    private async Task ResequenceAsync()
    {
        foreach (var v in _vehicles.Values.Where(v => v.IsHalted).OrderBy(PermitService.KeyOf).ToList())
        {
            if (!v.IsHalted || v.HoldBlocker is not { Reason: WaitReason.YieldOrder, BlockedByRmsId: int id } hold || !_vehicles.TryGetValue(id, out var late) || late.Route is not { } r) continue;
            int cell = v.Route!.Poses[hold.Step].CellIdx;
            if (!_table.At(cell).Any(x => x.RouteId == r.RouteId && x.Step > late.ConfirmedStep && x.ToTick <= _ticks.Now)) continue;
            string key = $"{v.RmsId}<{id}", at = $"{v.Route.RouteId}:{hold.Step}";
            if (_attempts.TryGetValue(key, out var a) && a.Progress == at) continue;   // 同一次等待只重排一次
            if (!_dispatch.CanReroute(late)) continue;   // 正在写库、冻结：还没算过，下一拍再试
            await _guard.RunAsync("晚点重排", id, async () =>
            {
                int now = _ticks.Now;
                bool done = await _dispatch.ReplanAsync(late, null, $"晚点，车{v.RmsId} 已到前面等它，重新排时间").ConfigureAwait(false);
                if (!done && (_saves.OutOfIds || _ticks.Now != now)) return;   // 路线号没取到、算的时候跨了拍：同样不算试过
                _attempts[key] = new Attempts(at);
                if (done) Audit(LivenessEventKind.JamResolved, [v], id, $"车{id} 晚点重排");
            }).ConfigureAwait(false);
        }
    }

    // ---------- 交给派车层 ----------

    private Jam Report(IReadOnlyList<VehicleRuntime> cars, IReadOnlyList<VehicleRuntime> blockers, bool swap)
    {
        _reports.RemoveAll(r => r.Cars.SequenceEqual(cars));
        var jam = new Jam(new JamReport(cars.Select(v => v.RmsId).ToList(), blockers.Select(v => v.RmsId).ToList(), swap,
            cars.ToDictionary(v => v.RmsId, v => (IReadOnlySet<int>)_evasion.RemainingCells(v))), Scene(cars), cars);
        _reports.Add(jam);
        return jam;
    }

    /// <summary>
    /// 派车层取内核让不开的堵车（场面已经变了的不给）。还堵着的每次都给：上次派车层没办成（库出错），这次接着办。
    /// 换过来做的只给一次，取走就算回了话：车还堵着，内核接着试别的办法
    /// </summary>
    public IReadOnlyList<JamReport> Take()
    {
        var list = _reports.Where(r => r.Cars.All(Waits) && Scene(r.Cars) == r.Scene).Select(r => r.Report).ToList();
        _reports.RemoveAll(r => r.Report.Swap);
        return list;
    }

    // ---------- 场面 ----------

    /// <summary>这几台车各自在哪、去哪、载没载货</summary>
    private static int Scene(IEnumerable<VehicleRuntime> group)
    {
        var h = new HashCode();
        foreach (var v in group) h.Add((v.RmsId, v.LastConfirmed.CellIdx, EvasionService.GoalOf(v) ?? -1, v.Load));
        return h.ToHashCode();
    }

    /// <summary>这几台车所在层、要去的层场上的样子：每台车（写库没写成的、和别的车占了同一格的叫不动）、货、任务占用、提升机归谁、哪些格隔离和哪些设施停用。没变就不用再算一遍</summary>
    private int Site(IReadOnlyList<VehicleRuntime> group)
    {
        // 要去别的层的，那一层的车动了也算
        var layers = group.SelectMany(v => new[] { v.LastConfirmed.CellIdx, EvasionService.GoalOf(v) ?? v.LastConfirmed.CellIdx }).Select(_map.LayerOf).ToHashSet();
        var h = new HashCode();
        foreach (var u in _vehicles.Values.Where(u => layers.Contains(u.LastConfirmed.Layer))) h.Add((u.RmsId, u.LastConfirmed.CellIdx, EvasionService.GoalOf(u) ?? -1, u.State, u.Load, u.Freeze, u.Overlap, _evasion.Busy(u)));
        foreach (var u in _vehicles.Values) foreach (var l in _ledger.OwnedBy(u.RmsId)) if (l.Resource.Kind == ResourceKind.Lift) h.Add((u.RmsId, l.Resource.Id));
        foreach (var r in _ledger.All.Where(l => l.Status == LeaseStatus.Quarantined).Select(l => l.Resource).OrderBy(r => (r.Kind, r.Id, r.CellIdx))) h.Add(r);   // 解除隔离、恢复设施后要重新找办法
        h.Add((_goods.Version, _evasion.Traffic));
        return h.ToHashCode();
    }

    private void Audit(LivenessEventKind kind, IReadOnlyList<VehicleRuntime> cars, int? who, string detail)
    {
        if (kind != LivenessEventKind.JamUnsolved) _journal.Raise(AlarmLevel.Info, AlarmKind.DeadlockDetected, who, detail);
        _journal.Audit((seq, tick, utc) => new LivenessEvent(seq, tick, utc, kind, cars.Select(v => v.RmsId).ToList(), who, detail));
    }
}
