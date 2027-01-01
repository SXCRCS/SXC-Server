using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>取了货但终点还不能放的车：先去别处等，能放了再送</summary>
public sealed partial class DispatchCoordinator
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _holding = new(StringComparer.Ordinal);  // 已取货、终点还不能放的作业 → 上次找小黑屋时本层的样子（LayerScene），没变不再找；0 = 还没找过
    private long _holdSeq;

    private string HoldRequestPrefix(JobRecord j) => $"{_siteId}:{j.JobId}:W";

    /// <summary>作业是不是驮着货在等终点能放</summary>
    public bool IsHolding(string jobId) => _holding.ContainsKey(jobId) && _store.Get(jobId) is { Status: JobStatus.PickedUp };

    /// <summary>驮着货等的车：能放了 → 提交送货；还不能放 → 停在货位、又不挡正在做的任务就原地等，否则请内核选一个空货位去等；都去不了就按别的车让开了选，交给内核排队，由堵车处理叫它们让（挡着但很快就能走的不撵，见 WorthLeavingAsync）。w = 还不能放的原因，null = 能放了。车没停稳、离线、报着故障或在手动、位置对不上时不动，好了接着等、接着送；人停用的、指令结果对不上的转人工</summary>
    private async Task DriveHoldingAsync(JobRecord j, VehicleView? v, TaskWait? w, SiteSnapshot ks, int now)
    {
        if (Busy(j.JobId)) return;   // 可能刚改了终点、还没写成，或在等着接着做：等有结果再走，别按旧终点送
        bool ready = w is null;
        if (v?.RouteId is not null) _holding[j.JobId] = 0;   // 走过一趟（可能半路断电、没走完）：停下来重新看一次，不等场上有变化
        if (v is { State: VehicleState.Fault } or { State: VehicleState.Maintenance, StateCause: VehicleStateCause.PositionInconsistent }) return;   // 走之前还要核对指令记录、位置、托板，见 ReadyToMoveLoadedAsync
        if (v is null || v.State == VehicleState.Maintenance)
        {
            await ToManualAsync(j, now, $"等待送货；车{j.ClaimedBy} 被停用，或查不到这台车").ConfigureAwait(false);
            return;
        }
        // 去小黑屋的请求还在排队，等别的车让
        if (v.RouteId is null && v.PendingGoal is int queued && v.RequestId is string rid && rid.StartsWith(HoldRequestPrefix(j), StringComparison.Ordinal))
        {
            if (!ready)
            {
                int look = LayerScene(ks, v.RmsId);
                if (look == _holding[j.JobId]) return;
                _holding[j.JobId] = look;
                // 场上变了：选好的那格还空着、又没有别的格马上能去，就接着等
                if (ks.LoadedCells?.Contains(queued) != true && (await ParkingGoalAsync(v.RmsId, j.Dropoff.CellIdx, HoldAvoid(j, v, w!)).ConfigureAwait(false) is not { } better || better.CellIdx == queued)) return;
                _holding[j.JobId] = 0;
            }
            await _gateway.CancelRequestAsync(rid).ConfigureAwait(false);   // 终点能放了就直接去送，不然下一拍重选
            return;
        }
        if (!v.IdleConfirmed || !DispatchEligibility.IsIdle(v, ks.RunState)) return;
        if (ready)
        {
            if (await ReadyToMoveLoadedAsync(j, v, now, "等待结束，准备送货").ConfigureAwait(false) != true) return;
            _holding.TryRemove(j.JobId, out _);
            AddAlarm($"[{now}] {j.JobId} 终点可以放货了，车{v.RmsId} 接着送");
            // 送货请求被拒过的，那个请求号已经作废，换新的再送
            if (_refused.ContainsKey(j.JobId)) await RestartSegmentAsync(j, now).ConfigureAwait(false);
            else await SubmitLoadedAsync(j, now).ConfigureAwait(false);
            return;
        }
        int at = v.LastConfirmed.CellIdx;
        bool parked = _map.Cells[at].Type == CellType.Cell || _traffic.Reserved.Contains(at);
        // 有任务要用它停的通道：已派车的，或者就因为它停在这里派不出去的
        var lane = LaneCells(at).Append(at).ToHashSet();
        var blocked = !parked ? [] : WaitingJobs().Where(x => x.Skip.Reason is SkipReason.Infeasible or SkipReason.EndpointOccupied && (lane.Contains(x.Job.Pickup.CellIdx) || lane.Contains(x.Job.Dropoff.CellIdx))).Select(x => x.Job.JobId).ToList();
        bool quiet = parked && !_traffic.Active.Contains(at) && blocked.Count == 0;
        if (quiet) _stayUntil.Remove(j.JobId);
        if (quiet && !w!.IsPort) return;
        int scene = LayerScene(ks, v.RmsId);
        if (scene == _holding[j.JobId] || parked && _stayUntil.TryGetValue(j.JobId, out int until) && now < until) return;
        await TasksAsync(j.JobId).ConfigureAwait(false);   // 下面走之前要核对指令记录：没读完的先不往下，读完再来
        _holding[j.JobId] = scene;
        if (await ParkingGoalAsync(v.RmsId, j.Dropoff.CellIdx, HoldAvoid(j, v, w!), clearWay: !quiet).ConfigureAwait(false) is not { } goal) return;   // 别的车都让开也没有能去的空货位：原地等，场上变了再找
        var snap = await BuildAsync().ConfigureAwait(false);
        var sv = snap.Vehicles.First(x => x.RmsId == v.RmsId);
        // 没挡着谁、只是在等出口：能近不少才挪过去等
        if (quiet && !(LoadedTrip(snap, sv, sv.Pose, j.Dropoff) - LoadedTrip(snap, sv, new Pose(goal.Layer, goal.CellIdx, TravelAxis.Cross), j.Dropoff) > _cfg.Dispatch.YieldGainSeconds)) return;
        if (!quiet && parked && !_stayUntil.ContainsKey(j.JobId) && StaySeconds(j, sv, w!, goal, snap, blocked) is double stay)
        {
            _stayUntil[j.JobId] = now + (int)Math.Ceiling(stay * 1000 / _map.TickMs);
            AddAlarm($"[{now}] {j.JobId} 车{v.RmsId} 停在别的任务要用的通道里，约 {stay:F0} 秒后就能送货，不让它来回跑");
            return;
        }
        if (await ReadyToMoveLoadedAsync(j, v, now, "准备去小黑屋等待").ConfigureAwait(false) != true) return;
        var req = new MoveRequest(_siteId, $"{HoldRequestPrefix(j)}{JobStamp}-{++_holdSeq}:C{j.ClaimVersion}", v.RmsId, j.JobId, 2, goal, j.Priority, j.OrderTimeUtc, DispatchPurpose.Relocation, false,
            j.ClaimVersion, snap.BuildId, snap.ConfigVersion, sv.Generation);
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        if (o.Saved is not { } saved) { Told(o); return; }
        await AfterAsync(j.JobId, "驮货等待", saved, async () =>
        {
            try { Told(await saved.ConfigureAwait(false)); }
            catch { _holding.TryUpdate(j.JobId, 0, _holding.GetValueOrDefault(j.JobId)); throw; }
        }).ConfigureAwait(false);

        void Told(SubmitOutcome o)
        {
            // 结果不明、临时被拒：当成没做完，下一拍再选、再提交，不等场上有变化
            if (o.Status == SubmitStatus.Unknown || o is { Status: SubmitStatus.Rejected, NoPath: false, BlockedBy: null }) throw new InvalidOperationException($"去 {CodeOf(goal.CellIdx)} 等待没有提交成：{o.Reason}");
            AddAlarm($"[{now}] {j.JobId} 终点还不能放货，车{v.RmsId} 去 {CodeOf(goal.CellIdx)} 等待：{o.Status}");
        }
    }

    /// <summary>驮着货去等的时候不能停的格：现在这条通道；等出口的，还有出口正对着的通道</summary>
    private IReadOnlySet<int> HoldAvoid(JobRecord j, VehicleView v, TaskWait w) =>
        LaneCells(v.LastConfirmed.CellIdx).Append(v.LastConfirmed.CellIdx).Concat(w.IsPort ? FacingLane(j.Dropoff.CellIdx) : []).ToHashSet();

    /// <summary>静态估算一段路要多少秒；算不出为 null</summary>
    private double? TripSeconds(StrategySnapshot snap, StrategyVehicle car, Pose from, PoseGoal to, LoadState load) =>
        PlannerFor(snap).StaticDuration(car.ModelId, car.TimingMultiplier, from, to, car.Context with { Load = load }, new SearchLimit(snap.Budget.SearchNodeLimit)) is { Status: TrialStatus.Ok } t ? t.DurationTicks * _map.TickMs / 1000.0 : null;
    private double? LoadedTrip(StrategySnapshot snap, StrategyVehicle car, Pose from, PoseGoal to) => TripSeconds(snap, car, from, to, LoadState.Loaded);

    private readonly Dictionary<string, int> _stayUntil = new(StringComparer.Ordinal);   // 挡着别的任务、但算下来不值得撵的驮货车 → 最多等到哪一拍，过了还没走就让开

    /// <summary>
    /// 驮着货等的车挡住了别的任务的通道，要不要撵：来车要多等的秒数 − 撵走再回来多花的秒数 &gt; YieldGainSeconds 才撵。
    /// blocked = 因为它停在这里派不出去的单，来车按马上能到算。返回 null = 撵；有值 = 不撵，它大约这么多秒后就能去送货。说不准要等多久、等的就是来车那一单的，都撵
    /// </summary>
    private double? StaySeconds(JobRecord j, StrategyVehicle v, TaskWait w, PoseGoal goal, StrategySnapshot snap, IReadOnlyList<string> blocked)
    {
        var lane = LaneCells(v.Pose.CellIdx).Append(v.Pose.CellIdx).ToHashSet();
        var jobs = _store.All().Where(x => x.JobId != j.JobId && x.Kind == IntentKind.Transport && x.ClaimedBy is int r && !_stuck.ContainsKey(r) && !_holding.ContainsKey(x.JobId) && JobRules.IsActive(x.Status)).ToList();
        var comers = jobs.Where(x => lane.Contains(x.Segment == 2 ? x.Dropoff.CellIdx : x.Pickup.CellIdx)).ToList();
        var awaited = w.Code == TaskWait.Outbound ? jobs.FirstOrDefault(x => x.Segment == 1 && x.Pickup.CellIdx == w.Cell)
            : w.Code is TaskWait.Inner or TaskWait.Inbound ? jobs.FirstOrDefault(x => x.Dropoff.CellIdx == w.Cell) : null;
        if (awaited is null || comers.Count + blocked.Count == 0 || comers.Contains(awaited)) return null;
        double? Trip(StrategyVehicle car, Pose from, PoseGoal to, LoadState load) => TripSeconds(snap, car, from, to, load);
        StrategyVehicle Car(JobRecord x) => snap.Vehicles.First(c => c.RmsId == x.ClaimedBy);
        double Service(MoveKind kind) => _models[v.ModelId].GetDuration(new MoveAction(kind), v.Context).TotalSeconds;
        Pose At(PoseGoal g) => new(g.Layer, g.CellIdx, TravelAxis.Cross);
        // 等的那一单还要多久：等出库 = 把货取走；等入库 = 送到放下
        double? toPick = awaited.Segment == 1 ? Trip(Car(awaited), Car(awaited).Pose, awaited.Pickup, LoadState.Empty) + Service(MoveKind.PickUp) : 0;
        double? left = w.Code == TaskWait.Outbound ? toPick
            : toPick + Trip(Car(awaited), awaited.Segment == 1 ? At(awaited.Pickup) : Car(awaited).Pose, awaited.Dropoff, LoadState.Loaded) + Service(MoveKind.DropOff);
        double? arrive = blocked.Count > 0 ? 0 : comers.Select(x => Trip(Car(x), Car(x).Pose, x.Segment == 2 ? x.Dropoff : x.Pickup, x.Segment == 2 ? LoadState.Loaded : LoadState.Empty)).Min();
        double? detour = Trip(v, v.Pose, goal, LoadState.Loaded) + Trip(v, At(goal), j.Dropoff, LoadState.Loaded) - Trip(v, v.Pose, j.Dropoff, LoadState.Loaded);
        if (left is not double stay || arrive is null || detour is null) return null;
        return stay - arrive - detour > _cfg.Dispatch.YieldGainSeconds ? null : stay;
    }
}
