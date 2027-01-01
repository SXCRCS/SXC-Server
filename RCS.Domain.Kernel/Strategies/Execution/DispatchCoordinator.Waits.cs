using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>任务在等什么：出入库先后、站台口、挡路的车；路被堵死时放回待派</summary>
public sealed partial class DispatchCoordinator
{
    private readonly PutBackGuard _putBack = new();   // 被堵死放回的单：哪些车先不派、要不要停派

    private const int HintTicks = 3;   // 车被挡住停了这么多拍，任务上提示
    private readonly Dictionary<int, (int Cell, int Since)> _halted = new();   // 被挡住停下的车 → 停在哪、从哪一拍起
    private readonly Dictionary<int, TaskWait> _carHalts = new();              // 被挡住停下、任务上又没写的车（去充电、让位、人工移车）→ 在等哪台车；报的位置对不上的车 → 报的是哪一格
    private readonly LaneOrder _laneOrder;
    private sealed record Planned(IReadOnlyDictionary<int, PlannedCargo> In, IReadOnlyDictionary<int, PlannedCargo> Out);
    private Planned? _planned;                                                        // 还没做完的出入库单（含 WMS 已下发、还在输送线上的）；桥接第一次扫描前为空，先不派新单（没接桥接的测试除外）
    private readonly Dictionary<string, TaskWait> _waits = new(StringComparer.Ordinal);

    /// <summary>桥接每次扫描后更新还没做完的出入库单：格号 → 货（入库按终点，出库按起点）</summary>
    public void SetPlanned(IReadOnlyDictionary<int, PlannedCargo> incoming, IReadOnlyDictionary<int, PlannedCargo> outgoing) => Volatile.Write(ref _planned, new Planned(incoming, outgoing));

    /// <summary>各作业现在不能执行的原因（写进 rms_tasks.remark 给界面看）</summary>
    public IReadOnlyDictionary<string, TaskWait> WaitsSnapshot() { lock (_diagLock) return new Dictionary<string, TaskWait>(_waits, StringComparer.Ordinal); }

    private IReadOnlyDictionary<int, TaskWait> _carWaits = new Dictionary<int, TaskWait>();
    /// <summary>车号 → 这台车想做又做不了什么、为什么（没有能去的充电位、停在桩上没充电、没有任务号可写的路上被挡住），写在车上给界面看</summary>
    public IReadOnlyDictionary<int, TaskWait> CarWaitsSnapshot() => Volatile.Read(ref _carWaits);

    private TaskWait? DropoffWait(JobRecord j, IReadOnlySet<int> goods) => Volatile.Read(ref _planned) is not { } p ? null
        : _laneOrder.Dropoff(j.Dropoff.CellIdx, goods, p.In, p.Out);

    private TaskWait? PickupWait(JobRecord j, IReadOnlySet<int> goods) => Volatile.Read(ref _planned) is not { } p ? null
        : _laneOrder.Pickup(j.Pickup.CellIdx, goods, p.In, p.Out);

    // ---------- 站台口：检测结果由桥接现读后报来，放行规则见 PortGate；谁在口里、谁在排队都按作业状态和车位置现算，不另外记 ----------
    private IReadOnlyDictionary<(string JobId, bool Drop), StationState> _stations = new Dictionary<(string, bool), StationState>();
    private readonly Dictionary<int, long> _portUsed = new();   // 口 → 最近一次取放货的序号：在它之前读的结果不算数
    private long _portSeq;

    /// <summary>开始读站台之前先取这个序号，读完一起交回来</summary>
    public long StationStamp { get { lock (_diagLock) return _portSeq; } }

    /// <summary>各作业的站台现在能不能取（Drop = false）/ 放（Drop = true）。读的期间这个站台又取放过货的，结果作废，等下次</summary>
    public void SetStations(IReadOnlyDictionary<(string JobId, bool Drop), StationState> states, long stamp)
    {
        lock (_diagLock)
            _stations = states.Where(x => _store.Get(x.Key.JobId) is { } j && _portUsed.GetValueOrDefault(PortOf(x.Key.Drop ? j.Dropoff : j.Pickup)) <= stamp).ToDictionary(x => x.Key, x => x.Value);
    }

    private void PortUsed(PoseGoal at)
    {
        if (!CheckStations || !PortGate.IsPort(_map, at.CellIdx)) return;
        int port = PortOf(at);
        lock (_diagLock)
        {
            _portUsed[port] = ++_portSeq;
            _stations = _stations.Where(x => _store.Get(x.Key.JobId) is { } j && PortOf(x.Key.Drop ? j.Dropoff : j.Pickup) != port).ToDictionary(x => x.Key, x => x.Value);
        }
    }

    /// <summary>站台所在的口：层间线整条算一个口，用第一格代表</summary>
    private int PortOf(PoseGoal at) => LaneCells(at.CellIdx).Append(at.CellIdx).First();
    private bool DropsAtPort(JobRecord j) => CheckStations && PortGate.IsPort(_map, j.Dropoff.CellIdx);
    private StationState StationOf(JobRecord j, bool drop) { lock (_diagLock) return _stations.GetValueOrDefault((j.JobId, drop), StationState.Busy); }

    private IReadOnlySet<string>? _openPorts;   // 告诉过内核的：站台现在能进的作业

    /// <summary>把站台现在能取 / 能放的作业告诉内核，有变化才发：车开进站台口之前内核再核对一次，没有检测结果的不许进。没派车的也算，派出去就能直接进</summary>
    private async Task SendPortsAsync()
    {
        if (!CheckStations) return;
        bool Open(JobRecord j) => j.Segment == 1 && PortGate.IsPort(_map, j.Pickup.CellIdx) ? StationOf(j, false) == StationState.Ready : DropsAtPort(j) && StationOf(j, true) == StationState.Ready;
        var open = _store.All().Where(j => j.Kind == IntentKind.Transport && !JobRules.IsFinished(j.Status) && Open(j)).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        if (_openPorts?.SetEquals(open) == true) return;
        await _gateway.SetPortsAsync(open).ConfigureAwait(false);
        _openPorts = open;
    }

    /// <summary>
    /// 这条层间线现在归哪台别的车：一条线只能有一台车，取货、放货、换层都算。已派去取货还没取走的、已放行去放货还没放完的一直占着；
    /// 其余看车在不在线里、剩下的路线过不过（换层车也走这条线）
    /// </summary>
    private int? PortCar(JobRecord j, PoseGoal at, SiteSnapshot ks)
    {
        int port = PortOf(at);
        bool Holds(JobRecord x) => x.Segment == 1 ? PortGate.IsPort(_map, x.Pickup.CellIdx) && PortOf(x.Pickup) == port
            : x.Status == JobStatus.PickedUp && !_holding.ContainsKey(x.JobId) && DropsAtPort(x) && PortOf(x.Dropoff) == port;
        if (_store.All().FirstOrDefault(x => x.Kind == IntentKind.Transport && x.JobId != j.JobId && x.ClaimedBy is not null && JobRules.IsActive(x.Status) && Holds(x)) is { } other) return other.ClaimedBy;
        var lane = LaneCells(at.CellIdx).Append(at.CellIdx).ToHashSet();
        return ks.Vehicles.FirstOrDefault(v => v.RmsId != j.ClaimedBy && v.LastConfirmed is not null && (lane.Contains(v.LastConfirmed.CellIdx) || lane.Overlaps(v.OccupiedCells) || lane.Overlaps(ks.CellsAhead(v))))?.RmsId;
    }

    /// <summary>已取货的车现在能不能进出口放货。出发前查，开到口外内核再核对一次（SendPortsAsync），已经在线里的不再查，接着放（重启也一样）</summary>
    private TaskWait? PortWait(JobRecord j, SiteSnapshot ks) =>
        !DropsAtPort(j) || ks.Vehicles.Any(v => v.RmsId == j.ClaimedBy && LaneCells(j.Dropoff.CellIdx).Append(j.Dropoff.CellIdx).Contains(v.LastConfirmed.CellIdx)) ? null
            : PortGate.Drop(j.Dropoff.CellIdx, StationOf(j, true), PortCar(j, j.Dropoff, ks));

    /// <summary>
    /// 现在能不能派车去取货。同一起点（货位、站台一样）有 2 张以上没绑车的单（待派的，解绑后还没完成、取消的），分不清货是哪一单的，都不派，只剩一张自动恢复（不检测站台时，站台不查）；
    /// 前一张已经派了车、还没取走：它照常做，后一张不派。站台上还会来下一托，等前面的车取走、离开层间线；货位上只有一托，提示重复。toPick = 还没取走的单，按起点分好组
    /// </summary>
    private TaskWait? PickWait(JobRecord j, ILookup<int, JobRecord> toPick, IReadOnlySet<int> goods, SiteSnapshot ks)
    {
        int cell = j.Pickup.CellIdx;
        bool port = PortGate.IsPort(_map, cell);
        if ((!port || CheckStations) && toPick[cell].Any(x => x.JobId != j.JobId && (!port || x.ClaimedBy is null)))
            return new TaskWait(TaskWait.Duplicate, cell);
        return PickupWait(j, goods) ?? StuckWait(cell, null, goods) ?? (port && CheckStations ? PortGate.Pick(cell, StationOf(j, false), PortCar(j, j.Pickup, ks)) : null);
    }

    /// <summary>去同一个出口、已经派了车的单</summary>
    private IEnumerable<JobRecord> OnWayTo(JobRecord j, IEnumerable<JobRecord> jobs) =>
        jobs.Where(x => x.JobId != j.JobId && x.ClaimedBy is not null && JobRules.IsActive(x.Status) && DropsAtPort(x) && PortOf(x.Dropoff) == PortOf(j.Dropoff));

    /// <summary>取了货也要在外面排队：出口现在不能放，或者前面还有车要去</summary>
    private bool MustQueue(JobRecord j, IEnumerable<JobRecord> jobs) => DropsAtPort(j) && (StationOf(j, true) != StationState.Ready
        || OnWayTo(j, jobs).Any(x => j.ClaimedBy is null || x.Segment > j.Segment || x.Segment == j.Segment && (x.OrderTimeUtc, x.JobId).CompareTo((j.OrderTimeUtc, j.JobId)) < 0));

    /// <summary>出口正对着的通道：车放完要从这里走，排队的车不停在里面</summary>
    private IEnumerable<int> FacingLane(int cell)
    {
        var lane = LaneCells(cell).ToList();
        return lane.Count == 0 ? [] : new[] { lane[0] - 2 * _map.Width, lane[^1] + 2 * _map.Width }.Where(c => c >= 0 && c < _map.Cells.Count && _map.LayerOf(c) == _map.LayerOf(cell)).SelectMany(LaneCells);
    }

    // 自己走不了的车（故障、离线、维护、待人工）→ 占着的格；RefreshWaitsAsync 每拍更新
    private readonly Dictionary<int, HashSet<int>> _stuck = new();
    private readonly HashSet<int> _stuckAlarmed = new();   // 已报过“挡住任务”的车
    private readonly Dictionary<int, string> _still = new();   // 停着、内核又不叫它让的车（PinnedCars）→ 为什么；同上，每拍更新

    private void RefreshStuck(SiteSnapshot ks)
    {
        var manual = _store.All().Where(j => j.Status == JobStatus.ManualRequired && j.ClaimedBy is not null).Select(j => j.ClaimedBy!.Value).ToHashSet();
        _stuck.Clear();
        foreach (var v in ks.Vehicles)
            if (v.State is VehicleState.Fault or VehicleState.Offline or VehicleState.Maintenance || v.ManualRequired || manual.Contains(v.RmsId)) _stuck[v.RmsId] = [.. v.OccupiedCells, v.LastConfirmed.CellIdx];
        _still.Clear();
        foreach (var v in ks.Vehicles.Where(v => v is { State: VehicleState.Idle, RouteId: null } && (v.PendingGoal ?? v.ContinuationGoal) is null && _traffic.Pinned?.Contains(v.RmsId) == true))
            _still[v.RmsId] = _charging.TooLowToMove(v.RmsId) ? TaskWait.LowPower : TaskWait.CarManual;
    }

    /// <summary>自己走不了的车挡住了去 cell 的通道，或者就停在 cell 旁边（两台车在通道里不能挨着）；rms = 任务自己的车，不算。载货车另外过不去有货的格</summary>
    private TaskWait? StuckWait(int cell, int? rms, IReadOnlySet<int>? goods)
    {
        if (_stuck.Count == 0) return null;
        var lane = LaneCells(cell).Append(cell).ToHashSet();
        var cars = _stuck.Where(x => x.Key != rms && x.Value.Overlaps(lane)).ToList();
        if (cars.Count == 0) return null;
        var blocks = cars.SelectMany(x => x.Value).Where(lane.Contains).ToHashSet();
        if (_laneOrder.Beside(cell).Any(blocks.Contains)) return new TaskWait(TaskWait.Vehicle, RmsId: cars.Select(x => x.Key).Min());
        if (goods is not null) blocks.UnionWith(goods.Where(c => c != cell && lane.Contains(c)));
        return _laneOrder.BlockedBy(cell, blocks) is null ? null : new TaskWait(TaskWait.Vehicle, RmsId: cars.Select(x => x.Key).Min());
    }

    /// <summary>送到终点现在能不能放：先后顺序、挡路的货，再看通道里有没有走不了的车</summary>
    private TaskWait? DropWait(JobRecord j, IReadOnlySet<int> goods) => DropoffWait(j, goods) ?? (_planned is null ? null : StuckWait(j.Dropoff.CellIdx, j.ClaimedBy, goods));

    // 送货请求被拒、或半路撤掉的作业 → 原因、当时的终点；Wait 非空 = 等这个原因没了再送，其余的下一拍就再提交；Scene = 被堵在通道外面时，坏车停在哪、或路为什么不通（StuckScene、WayScene）
    private readonly Dictionary<string, (string Reason, int Goal, TaskWait? Wait, int Scene)> _refused = new(StringComparer.Ordinal);

    /// <summary>
    /// 上次送货被拒、半路撤掉的原因还在不在：地图上没有路，等人改终点；会在提升机口互相堵死，等那台车离开；
    /// 被坏车堵在通道外面，等它恢复或挪走；路不通，等隔离、停用、货有变化。没变就不再送，不然车会来回跑
    /// </summary>
    private TaskWait? RefusedWait(JobRecord j, SiteSnapshot ks)
    {
        if (!_refused.TryGetValue(j.JobId, out var r) || r.Wait is not { } w || r.Goal != j.Dropoff.CellIdx) return null;
        if (w is { Code: TaskWait.Vehicle, RmsId: int car }) return StuckScene(car) == r.Scene ? w : null;
        if (w.Code == TaskWait.NoWay) return WayScene(ks) == r.Scene ? w : null;
        return w.RmsId is not int by || ks.Vehicles.Any(v => v.RmsId == by && LaneCells(j.Dropoff.CellIdx).Contains(v.LastConfirmed.CellIdx)) ? w : null;
    }

    /// <summary>走不了的车占着哪些格；它好了为 0</summary>
    private int StuckScene(int rms)
    {
        if (!_stuck.TryGetValue(rms, out var cells)) return 0;
        var h = new HashCode();
        foreach (int c in cells.Order()) h.Add(c);
        return h.ToHashCode() | 1;
    }

    /// <summary>路通不通看的东西：隔离的格、停用的设施、哪些货位有货（派车试算不看货，goods = false 不算）</summary>
    private static int WayScene(SiteSnapshot ks, bool goods = true)
    {
        var h = new HashCode();
        foreach (var r in ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined).Select(l => l.Resource).OrderBy(r => (r.Kind, r.Id, r.CellIdx))) h.Add(r);
        if (goods) foreach (int c in (ks.LoadedCells ?? new HashSet<int>()).Order()) h.Add(c);
        return h.ToHashCode();
    }

    // 试算过、做不了的单 → 为什么、当时的样子。没再试过的（车又忙了、没轮到）照旧留着，样子变了才不算数：不然车一忙一闲，提示就来回变
    private readonly Dictionary<string, (TaskWait Wait, int Scene)> _cannot = new(StringComparer.Ordinal);
    private HashSet<string> _queued = new(StringComparer.Ordinal);  // 派车轮看过、能派却还没派出去的单
    private readonly HashSet<int> _full = new();                    // 派车轮说“层满”、到现在还满着的层
    private IReadOnlySet<int> _noPower = new HashSet<int>();        // 车都因为电量干不了活的层

    /// <summary>每轮派车算完：记下没派出去的单是为什么，给任务上提示用。走不通的先写走不了的车；挡路的车正在走，就不写，它过去就好</summary>
    private void NoteQueue(StrategySnapshot snap, AssignmentResult result, SiteSnapshot ks)
    {
        _lastSkip.Clear();
        foreach (var skip in result.Skipped) _lastSkip[skip.JobId] = skip;
        _queued = snap.Jobs.Where(j => j is { Status: JobStatus.New, Segment: 1, PreconditionsMet: true }).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        var layerOf = snap.Jobs.ToDictionary(j => j.JobId, j => j.Pickup.Layer, StringComparer.Ordinal);
        var capacity = new LayerCapacity(snap, _cfg.Layer);
        _full.RemoveWhere(l => capacity.Room(l) > 0);
        _full.UnionWith(result.Skipped.Where(x => x.Reason == SkipReason.LayerFull).Select(x => layerOf[x.JobId]));
        _noPower = DispatchEligibility.NoPower(snap, _cfg.Charging);
        var able = DispatchEligibility.Able(snap, _cfg.Charging).Where(v => !v.Blocks.HasFlag(VehicleBlock.Holding)).ToLookup(DispatchEligibility.FinalLayer);
        foreach (var id in _cannot.Keys.Where(id => !_queued.Contains(id)).Concat(result.Assignments.Select(a => a.JobId)).ToList()) _cannot.Remove(id);
        foreach (var skip in result.Skipped)
        {
            TaskWait? w = null;
            if (skip.InWay is { } by)
            {
                int? car = by.Where(r => _stuck.ContainsKey(r) || ks.Vehicles.Any(v => v.RmsId == r && v.RouteId is null)).OrderBy(r => _stuck.ContainsKey(r) ? 0 : 1).Cast<int?>().FirstOrDefault();
                if (car is not null || by.Count == 0) w = JamWait(car);
            }
            // 本层能干活的车都空着，试下来电量都不够做这一单
            else if (skip.Reason == SkipReason.EnergyInsufficient && able[layerOf[skip.JobId]] is var own && own.Any() && own.All(DispatchEligibility.IsCandidate)) w = new TaskWait(TaskWait.NoPower);
            else if (skip.Reason != SkipReason.NotSelected) continue;   // 这一轮没试
            if (w is null) _cannot.Remove(skip.JobId); else _cannot[skip.JobId] = (w, BlockScene(w.RmsId, ks));
        }
    }

    /// <summary>挡路的样子：没有车挡的看隔离、停用，有车挡的看它停在哪、是不是还走不了</summary>
    private int BlockScene(int? rms, SiteSnapshot ks) => rms is not int r ? WayScene(ks, goods: false)
        : HashCode.Combine(StuckScene(r), ks.Vehicles.FirstOrDefault(v => v.RmsId == r)?.LastConfirmed.CellIdx);

    /// <summary>挡路的车走开了、好了，隔离、停用变了：那些单原来的原因不算数，等下一轮再看</summary>
    private void DropOldReasons(SiteSnapshot ks)
    {
        foreach (var g in _cannot.GroupBy(x => x.Value.Wait.RmsId).ToList())
        {
            int now = BlockScene(g.Key, ks);
            foreach (var (id, x) in g) if (x.Scene != now) _cannot.Remove(id);
        }
    }

    /// <summary>停在这里会堵住别的车：层间线、站台，或者路口（三个以上方向能走）、禁停格</summary>
    private bool AtMouth(int cell, IEnumerable<JobRecord> jobs)
    {
        if (_map.Cells[cell].Type is CellType.Cell or CellType.Charger || _traffic.Reserved.Contains(cell)) return false;
        if (_map.Cells[cell].NoStop || LaneCells(cell).Any() || jobs.Any(j => j.Pickup.CellIdx == cell || j.Dropoff.CellIdx == cell)) return true;
        int w = _map.Width, x = _map.LocalOf(cell) % w;
        return new[] { x > 0 ? cell - 1 : -1, x < w - 1 ? cell + 1 : -1, cell - w, cell + w }
            .Count(c => c >= 0 && c < _map.Cells.Count && _map.LayerOf(c) == _map.LayerOf(cell) && _map.Cells[c].Type != CellType.Wall) >= 3;
    }

    private TrafficPlan _traffic = TrafficPlan.Empty;

    /// <summary>
    /// 把任务占用的格告诉内核（有变化才发），内核选停点时避开：已派车的单按还没做的起终点算，待派的和 WMS 已下发的只是尽量不停；
    /// 起终点在通道里的，整条通道都算。再告诉它哪些停着的车不能叫来让路（ks 为空沿用上一次的）、哪些车是驮着货在等
    /// </summary>
    private async Task SendTrafficPlanAsync(SiteSnapshot? ks = null)
    {
        HashSet<int> Lanes(IEnumerable<int> cells) => cells.Distinct().SelectMany(c => LaneCells(c).Append(c)).ToHashSet();
        var jobs = _store.All().Where(j => j.Kind == IntentKind.Transport).ToList();
        var active = Lanes(jobs.Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).SelectMany(j => j.Segment == 2 ? new[] { j.Dropoff.CellIdx } : new[] { j.Pickup.CellIdx, j.Dropoff.CellIdx }));
        var planned = Volatile.Read(ref _planned);
        var pending = Lanes(jobs.Where(j => j.Status == JobStatus.New).SelectMany(j => new[] { j.Pickup.CellIdx, j.Dropoff.CellIdx }).Concat(planned?.In.Keys ?? []).Concat(planned?.Out.Keys ?? []));
        pending.ExceptWith(active);
        var pinned = ks is null ? _traffic.Pinned : PinnedCars(ks);
        var holding = jobs.Where(j => IsHolding(j.JobId) && j.ClaimedBy is not null).ToDictionary(j => j.ClaimedBy!.Value, j => new HeldJob(j.JobId, j.ClaimVersion));
        if (_traffic != TrafficPlan.Empty && active.SetEquals(_traffic.Active) && pending.SetEquals(_traffic.Pending) && pinned?.SetEquals(_traffic.Pinned ?? new HashSet<int>()) != false
            && holding.ToHashSet().SetEquals(_traffic.Holding ?? new Dictionary<int, HeldJob>())) return;
        _traffic = new TrafficPlan(active, pending, _cfg.Layer.FreeParkingCells?.Values.SelectMany(x => x).ToHashSet() ?? new HashSet<int>(), pinned, holding);
        await _gateway.SetTrafficPlanAsync(_traffic).ConfigureAwait(false);
    }

    /// <summary>停着、但不能叫它让路的车：等人处理的、正在人工取放货的、车上的货来历不明的、电量低于关机保护线的</summary>
    private HashSet<int> PinnedCars(SiteSnapshot ks)
    {
        var cars = _store.All().Where(j => j.Status == JobStatus.ManualRequired && j.ClaimedBy is not null).Select(j => j.ClaimedBy!.Value).ToHashSet();
        lock (_diagLock) { cars.UnionWith(_byHand.Keys); cars.UnionWith(_orphans); }
        var own = _store.All().Where(j => j.Kind == IntentKind.Transport && j.ClaimedBy is not null && JobRules.IsActive(j.Status)).Select(j => j.ClaimedBy!.Value).ToHashSet();
        cars.UnionWith(ks.Vehicles.Where(v => DispatchEligibility.GoodsUnclear(v, own.Contains(v.RmsId)) || _charging.TooLowToMove(v.RmsId)).Select(v => v.RmsId));
        return cars;
    }

    /// <summary>
    /// 每拍重算哪些作业要等（同一通道的先后）：
    /// ① 待派车：取不出来、起点上还没有它的货、同一起点有 2 张以上单的不派；放不进去的，起点是货位的不派，起点是层间线（入库口）的照常派去取货，免得堵住入库口；
    ///    出库单去的出口要排队时也照常派，但每个出口在途车数不超过 MaxOutboundPerPort。驮着货等的车（入库、出库合计）每层最多到车数上限减一，留一台干活，已经取了货、又被货挡死去不了终点的除外；
    /// ② 已取货还不能放的（货位还不能放、出口在排队）：车驮着货去小黑屋（内核选的、离终点近的空货位）等，能放了就接着送；
    /// ③ 派了车还没取货、终点又变成放不了：起点是货位的放回待派，车去做别的；起点是入口的照常去取，只有本层驮着货等的超过台数才放回，留一台干活；已取货在送的路上、终点变得放不了（被放上了货，又下了更里侧的单，或里侧的单没了、空着）：改去空货位等；别的单在等的那一单，接过等它的先后；要等的那单在走不了的车手上：立即提示，那单还没取货就换车做；
    /// ④ 做这一单的车自己断线、停用、报着故障的，先写车的原因；路上被挡住停下的、被堵死放回后还派不了的，任务上提示在等哪台车；能派却没派出去的，提示走不通（哪台车挡着）、电量不够、层满，都不是就是等空车；
    /// ⑤ 走不了的车挡住任务立即报警。其余的等待只在任务上提示，等多久都不报警（用户定）
    /// </summary>
    private async Task RefreshWaitsAsync(SiteSnapshot ks, int now)
    {
        if (_planned is null)
        {
            // 接了业务桥接、还没读到业务表（刚启动，或库读不到）：先后、站台有没有货、单子取消没取消都不知道，先不派新单
            if (CheckStations) _gated.UnionWith(_store.All().Where(j => j.Kind == IntentKind.Transport && j.Status == JobStatus.New).Select(j => j.JobId));
            return;
        }
        RefreshStuck(ks);
        // 人停用的车还没取货的单马上放回，换别的车做；去充电、让位、调层的作废，把充电位、停车点让出来。故障、断线的照旧等它好。
        // 电量低得开不动的车去充电的不作废，启用后还得接着去（理由同 ChargingService.DisableAsync）
        var stopped = ks.Vehicles.Where(v => v.StateCause == VehicleStateCause.ManualEnterMaintenance).Select(v => v.RmsId).ToHashSet();
        foreach (var j in _store.All().Where(j => j is { Segment: 1, Status: JobStatus.Dispatched or JobStatus.Queued, ClaimedBy: int r } && stopped.Contains(r) && !(j.Kind == IntentKind.Charging && _charging.TooLowToMove(r))).ToList())
            await PutBackAsync(j, now, $"车{j.ClaimedBy} 被人停用").ConfigureAwait(false);
        var goods = ks.LoadedCells ?? new HashSet<int>();
        var waits = new Dictionary<string, TaskWait>(StringComparer.Ordinal);
        var jobs = _store.All().Where(j => j.Kind == IntentKind.Transport).ToList();
        var loadedWaiting = jobs.Where(j => _holding.ContainsKey(j.JobId) || j.Segment == 1 && j.ClaimedBy is not null && JobRules.IsActive(j.Status) && j.Status != JobStatus.Closing && (DropWait(j, goods) is not null || MustQueue(j, jobs)))   // 正在放回、取消的不会去取了，不算
            .GroupBy(j => j.Dropoff.Layer).ToDictionary(g => g.Key, g => g.Count());
        // 本层驮着货等的车还差几台到名额（负数 = 超了）：名额是车数上限减一，留一台干活
        int Left(int layer) => Math.Max(1, (_cfg.Layer.MaxVehicles?.GetValueOrDefault(layer) ?? 0) - 1) - loadedWaiting.GetValueOrDefault(layer);
        bool Room(int layer) => Left(layer) > 0;
        (int Priority, DateTime Order) Rank(JobRecord j) => _holding.ContainsKey(j.JobId) ? (int.MaxValue, j.OrderTimeUtc) : _lead.TryGetValue(j.JobId, out var lead) ? lead : (j.Priority, j.OrderTimeUtc);
        var toPick = jobs.Where(x => x.Segment == 1 && x.Status != JobStatus.PickedUp && !JobRules.IsFinished(x.Status)).ToLookup(x => x.Pickup.CellIdx);
        DropOldReasons(ks);
        var closed = ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell).Select(l => l.Resource.CellIdx).ToHashSet();
        var toPort = new Dictionary<int, int>();   // 出口 → 在途车数，含这一拍放行去派的
        _gated.Clear();
        foreach (var j in jobs.Where(j => j.Status == JobStatus.New).OrderByDescending(j => Rank(j).Priority).ThenBy(j => Rank(j).Order).ThenBy(j => j.JobId, StringComparer.Ordinal))
        {
            if (_cancelPending.ContainsKey(j.JobId) || _cancelAsked.Contains(j.JobId)) { _gated.Add(j.JobId); continue; }   // 要取消，900 或作废还没写进库
            if (!_loadedByLift && j.Pickup.Layer != j.Dropoff.Layer) { waits[j.JobId] = new TaskWait(TaskWait.NoRoute, j.Dropoff.CellIdx); _gated.Add(j.JobId); continue; }   // 载货车不能换层：等人改终点
            if (_putBack.Stopped(j.JobId)) { waits[j.JobId] = JamWait(_putBack.BlockedBy(j.JobId)); _gated.Add(j.JobId); continue; }
            bool slot = _map.Cells[j.Pickup.CellIdx].Type == CellType.Cell;
            var pick = PickWait(j, toPick, goods, ks);
            var w = pick ?? DropWait(j, goods);
            int layer = j.Dropoff.Layer, held = loadedWaiting.GetValueOrDefault(layer);
            bool room = Room(layer);
            if (w is null && DropsAtPort(j))
            {
                int port = PortOf(j.Dropoff), onWay = toPort.TryGetValue(port, out int c) ? c : OnWayTo(j, jobs).Count(), max = _cfg.Dispatch.MaxOutboundPerPort;
                bool queue = onWay > 0 || MustQueue(j, jobs);
                if (max > 0 && onWay >= max || queue && !room) w = PortGate.Drop(j.Dropoff.CellIdx, StationOf(j, true), null) ?? new TaskWait(TaskWait.PortFull, j.Dropoff.CellIdx);
                else
                {
                    toPort[port] = onWay + 1;
                    if (queue) loadedWaiting[layer] = held + 1;
                }
            }
            if (w is null)
            {
                if (_lastSkip.TryGetValue(j.JobId, out var sk) && sk is { Reason: SkipReason.EndpointOccupied, Blockers: { Count: > 0 } by }) waits[j.JobId] = new TaskWait(TaskWait.Endpoint, RmsId: by[0]);
                else if (sk?.Reason == SkipReason.Unbound) waits[j.JobId] = new TaskWait(TaskWait.Unbound, RmsId: _putBack.UnboundFrom(j.JobId));
                else if (_putBack.Barred(j.JobId) is not null) waits[j.JobId] = JamWait(_putBack.BlockedBy(j.JobId));
                else if (closed.Contains(j.Pickup.CellIdx) || closed.Contains(j.Dropoff.CellIdx)) waits[j.JobId] = new TaskWait(TaskWait.NoWay);
                else if (_cannot.TryGetValue(j.JobId, out var no)) waits[j.JobId] = no.Wait;
                continue;
            }
            waits[j.JobId] = w;
            if (pick is null && !w.IsPort && !slot && room) loadedWaiting[layer] = held + 1;
            else _gated.Add(j.JobId);
        }
        foreach (var j in jobs.Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status) && !_holding.ContainsKey(j.JobId)))
        {
            // 路上被走不了的车挡着，或目标通道里停着走不了的车
            var car = ks.Vehicles.FirstOrDefault(v => v.RmsId == j.ClaimedBy);
            // 开到站台口外，站台变得不能取 / 放（或还没有检测结果）：内核没放它进。去取货的在外面等，不放回；驮着货的停下来以后去空货位等，能放了再送
            if (car?.HoldBlocker?.Reason == WaitReason.PortClosed)
            {
                bool toDrop = j.Segment == 2, known;
                lock (_diagLock) known = _stations.ContainsKey((j.JobId, toDrop));
                if ((toDrop ? PortGate.Drop(j.Dropoff.CellIdx, StationOf(j, true), null) : PortGate.Pick(j.Pickup.CellIdx, StationOf(j, false), null)) is not { } port) continue;   // 刚又能进了：下一拍放行
                waits[j.JobId] = port;
                if (toDrop && known && j.Status == JobStatus.PickedUp && _halted.TryGetValue(car.RmsId, out var stop) && stop.Cell == car.LastConfirmed.CellIdx && now - stop.Since >= HintTicks && Room(j.Dropoff.Layer)
                    && await HoldOffAsync(j, port, now).ConfigureAwait(false)) loadedWaiting[j.Dropoff.Layer] = loadedWaiting.GetValueOrDefault(j.Dropoff.Layer) + 1;
                continue;
            }
            if (car?.Stalled == true) waits[j.JobId] = new TaskWait(TaskWait.Stalled, RmsId: j.ClaimedBy);
            var held = car is not null && BlockersOf(car, ks).FirstOrDefault(r => r != car.RmsId && _stuck.ContainsKey(r)) is int by and > 0 ? new TaskWait(TaskWait.Vehicle, RmsId: by) : null;
            if ((held ?? StuckWait((j.Segment == 1 ? j.Pickup : j.Dropoff).CellIdx, j.ClaimedBy, goods)) is { } stuck) waits[j.JobId] = stuck;
            if (j is { Segment: 2, Status: JobStatus.PickedUp } && car is { State: VehicleState.Idle or VehicleState.Working } and ({ InLift: false } or { RouteId: null }) && DropoffWait(j, goods) is { Code: TaskWait.Inner or TaskWait.Hole or TaskWait.Outbound or TaskWait.Blocked } drop
                && (_laneOrder.BlockedBy(j.Dropoff.CellIdx, goods) is not null || Room(j.Dropoff.Layer))   // 被货挡死的停在哪都放不了，不占着路等，不受台数限制
                && await HoldOffAsync(j, drop, now).ConfigureAwait(false)) loadedWaiting[j.Dropoff.Layer] = loadedWaiting.GetValueOrDefault(j.Dropoff.Layer) + 1;
            // 已经开到跟前、或还在入口排队，被走不了的车挡住了：不在通道里、入口干等，去空货位等
            else if (held is not null && j is { Segment: 2, Status: JobStatus.PickedUp } && car is { InLift: false } or { RouteId: null } && StuckWait(j.Dropoff.CellIdx, j.ClaimedBy, goods) is { } dead) await HoldOffAsync(j, dead, now).ConfigureAwait(false);
            // 坏车在通道外面、绕不过去，或者没有车挡、路就是不通：停在入口、出口、路口的去空货位等，别处不动。
            // 还要等别的单先放的，照样受台数限制：都去等了，路通以后那一单没有车做，会互相等死
            else if ((DropWait(j, goods) is null || Room(j.Dropoff.Layer)) && j is { Segment: 2, Status: JobStatus.PickedUp } && car is { State: VehicleState.Idle or VehicleState.Working } and ({ InLift: false } or { RouteId: null })
                && _halted.TryGetValue(car.RmsId, out var h) && h.Cell == car.LastConfirmed.CellIdx && now - h.Since >= HintTicks && AtMouth(h.Cell, jobs)
                && (held ?? (BlockersOf(car, ks) is [var self] && self == car.RmsId ? new TaskWait(TaskWait.NoWay) : null)) is { } outside)
            {
                waits[j.JobId] = outside;
                if (await HoldOffAsync(j, outside, now, outside.RmsId is int by1 ? StuckScene(by1) : WayScene(ks)).ConfigureAwait(false)) loadedWaiting[j.Dropoff.Layer] = loadedWaiting.GetValueOrDefault(j.Dropoff.Layer) + 1;
            }
            if (j.Segment != 1 || j.Status is not (JobStatus.Dispatched or JobStatus.Queued) || DropWait(j, goods) is not { } full) continue;
            if (_map.Cells[j.Pickup.CellIdx].Type != CellType.Cell && Left(j.Dropoff.Layer) >= 0) continue;   // 入口的货照常去取，免得堵住入库口；驮着货等的超了名额才不取
            waits[j.JobId] = full;
            if (car?.InLift == true) continue;   // 在层间线、轿厢里：等它开出来再放回
            if (await PutBackAsync(j, now, "终点现在放不了：" + Describe(full)).ConfigureAwait(false)) loadedWaiting[j.Dropoff.Layer] = loadedWaiting.GetValueOrDefault(j.Dropoff.Layer) - 1;
        }
        HintHalted(ks, waits, now);
        foreach (var j in jobs.Where(j => j.Status == JobStatus.Closing && ks.Vehicles.Any(v => v.RmsId == j.ClaimedBy && v.InLift))) waits[j.JobId] = new TaskWait(TaskWait.LiftLeaving, RmsId: j.ClaimedBy);
        // 停在取货这一步、托板升着，开关报无货：提示人处理
        foreach (var j in jobs.Where(j => j is { Status: JobStatus.ManualRequired, Segment: 1, ClaimedBy: not null }))
            if (ks.Vehicles.Any(v => v.RmsId == j.ClaimedBy && v is { IdleConfirmed: true, Carrying: null })) waits[j.JobId] = new TaskWait(TaskWait.PickupNoGoods, j.Pickup.CellIdx, RmsId: j.ClaimedBy);
        foreach (var id in _stayUntil.Keys.Where(k => !_holding.ContainsKey(k)).ToList()) _stayUntil.Remove(id);
        foreach (var id in _holding.Keys.OrderByDescending(k => _store.Get(k)?.Priority).ThenBy(k => _store.Get(k)?.OrderTimeUtc).ThenBy(k => k, StringComparer.Ordinal).ToList())   // 同一个出口先下单的先放行
        {
            if (_store.Get(id) is not { Status: JobStatus.PickedUp, Segment: 2, ClaimedBy: int rms } j) { _holding.TryRemove(id, out _); continue; }
            var w = DropWait(j, goods) ?? PortWait(j, ks) ?? RefusedWait(j, ks);
            if (w is not null) waits[id] = w;
            await GuardAsync(j, "驮货等待", async () =>
            {
                if (_store.Get(id)?.Version != j.Version || !_holding.ContainsKey(id)) return;   // 等读指令记录的这会儿变了
                try { await DriveHoldingAsync(j, ks.Vehicles.FirstOrDefault(v => v.RmsId == rms), w, ks, now).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not NotReadYetException) { _holding.TryUpdate(id, 0, _holding.GetValueOrDefault(id)); throw; }   // 没做完：下一拍重做，不等场上有变化
            }).ConfigureAwait(false);
        }
        PassLead(jobs, waits, Rank);
        await FreeStuckOwnersAsync(jobs, waits, ks, now).ConfigureAwait(false);
        MarkLoops(jobs, waits, goods);
        HintCannotYield(waits, ks);
        // 别的原因都没有，就是在排队。看整层，不看车这会儿忙不忙，提示不会来回变；派车轮看过一次、没派出去才写
        _queued.ExceptWith(_gated);
        foreach (var j in jobs.Where(j => j.Status == JobStatus.New && _queued.Contains(j.JobId)))
            waits.TryAdd(j.JobId, new TaskWait(_noPower.Contains(j.Pickup.Layer) ? TaskWait.NoPower : _full.Contains(j.Pickup.Layer) ? TaskWait.LayerFull : TaskWait.NoCar));
        await AlarmStuckAsync(waits, ks, now).ConfigureAwait(false);
        foreach (var (id, w) in waits.ToList()) waits[id] = Why(w, ks);
        HintOwnCar(waits, ks);
        PublishWaits(waits);
    }

    /// <summary>做这一单的车自己断线、停用、报着故障或在手动：先写车的原因，驮着货等的也一样。最后才写：上面传先后、找互相等的、报警，照旧按原来在等谁算</summary>
    private void HintOwnCar(Dictionary<string, TaskWait> waits, SiteSnapshot ks)
    {
        foreach (var j in _store.All().Where(j => j is { Kind: IntentKind.Transport, ClaimedBy: not null, Status: not JobStatus.ManualRequired } && JobRules.IsActive(j.Status)))
            if (ks.Vehicles.FirstOrDefault(v => v.RmsId == j.ClaimedBy)?.State switch { VehicleState.Fault => TaskWait.NotReady, VehicleState.Offline => TaskWait.CarOffline, VehicleState.Maintenance => TaskWait.CarMaintenance, _ => null } is { } own
                && waits.GetValueOrDefault(j.JobId)?.Code is not (TaskWait.Overlap or TaskWait.Saving or TaskWait.LiftBusy or TaskWait.LiftLeaving))   // 这几样说得更具体，不盖掉
                waits[j.JobId] = new TaskWait(own, RmsId: j.ClaimedBy);
    }

    /// <summary>给人看的：挡路的车自己走不了，换成具体原因</summary>
    private static TaskWait Why(TaskWait w, SiteSnapshot ks) => w is { Code: TaskWait.Vehicle, RmsId: int rms } ? w with { Code = WhyStuck(ks, rms).Code } : w;

    /// <summary>车自己走不了是为什么</summary>
    private static (string Code, string Text) WhyStuck(SiteSnapshot ks, int rms) => ks.Vehicles.First(v => v.RmsId == rms).State switch
    {
        VehicleState.Fault => (TaskWait.CarFault, "故障"),
        VehicleState.Offline => (TaskWait.CarOffline, "离线"),
        VehicleState.Maintenance => (TaskWait.CarMaintenance, "维护"),
        _ => (TaskWait.CarManual, "待人工"),
    };

    /// <summary>被等的单接过等它的那一单的先后，它自己也在等别的单就接着往下传；不然后来才下的里侧单排在后面，先下的外侧单跟着一直等，驮着货等的车还占着本层名额</summary>
    private void PassLead(List<JobRecord> jobs, Dictionary<string, TaskWait> waits, Func<JobRecord, (int Priority, DateTime Order)> rank)
    {
        _lead.Clear();
        _ahead.Clear();
        JobFlow Flow(JobRecord x) => InOutTurn.FlowOf(_map, x.Pickup.CellIdx, x.Dropoff.CellIdx);
        var waiting = jobs.Where(x => x.Status == JobStatus.New).ToList();
        var (byPickup, byDropoff) = (waiting.ToLookup(x => x.Pickup.CellIdx), waiting.ToLookup(x => x.Dropoff.CellIdx));
        var chain = new Queue<JobRecord>(jobs.Where(j => waits.ContainsKey(j.JobId)));
        while (chain.TryDequeue(out var j))
        {
            if (waits[j.JobId] is not { Cell: int cell, IsPort: false } w) continue;
            if ((w.Code == TaskWait.Outbound ? byPickup : byDropoff)[cell].Where(x => x.JobId != j.JobId).MinBy(x => x.OrderTimeUtc) is not { } next) continue;
            var (mine, its) = (rank(j), rank(next));
            var best = (Math.Max(mine.Priority, its.Priority), mine.Order < its.Order ? mine.Order : its.Order);
            bool ahead = (_ahead.Contains(j.JobId) || Flow(j) != Flow(next)) && _ahead.Add(next.JobId);
            if (best == its && !ahead) continue;
            _lead[next.JobId] = best;
            if (waits.ContainsKey(next.JobId)) chain.Enqueue(next);
        }
    }

    /// <summary>几张单互相等成一圈：等多久都不会动，圈里每张单都改成提示“和哪几张互相等”，由人取消一张或改终点</summary>
    private void MarkLoops(List<JobRecord> jobs, Dictionary<string, TaskWait> waits, IReadOnlySet<int> goods)
    {
        static bool Order(TaskWait w) => w.Code is TaskWait.Inner or TaskWait.Outbound or TaskWait.Inbound;
        if (Volatile.Read(ref _planned) is not { } p || waits.Values.Count(Order) < 2) return;
        var open = jobs.Where(j => !JobRules.IsFinished(j.Status)).Select(j => new LaneJob(j.JobId, j.Segment == 1 ? j.Pickup.CellIdx : null, j.Dropoff.CellIdx));
        foreach (var (id, ring) in _laneOrder.Loops(open, goods, p.In, p.Out))
            if (waits.TryGetValue(id, out var w) && Order(w))
                waits[id] = new TaskWait(TaskWait.Loop, w.Cell, string.Join("、", ring.Skip(1).Take(4).Select(j => (p.In.GetValueOrDefault(j.To) ?? (j.From is int f ? p.Out.GetValueOrDefault(f) : null))?.Barcode)) + (ring.Count > 5 ? "…" : ""));
    }

    /// <summary>要等的那一单在走不了的车手上：立即提示；车故障、停用而且还没取货的，换一台车做</summary>
    private async Task FreeStuckOwnersAsync(List<JobRecord> jobs, Dictionary<string, TaskWait> waits, SiteSnapshot ks, int now)
    {
        var inStuck = jobs.Where(x => x.ClaimedBy is int r && _stuck.ContainsKey(r) && JobRules.IsActive(x.Status)).ToList();
        foreach (var (id, w) in inStuck.Count == 0 ? [] : waits.ToList())
        {
            if (w is not { Cell: int cell, Code: TaskWait.Inner or TaskWait.Outbound or TaskWait.Inbound }) continue;
            var owner = inStuck.FirstOrDefault(x => x.JobId != id && (w.Code == TaskWait.Outbound ? x.Pickup.CellIdx : x.Dropoff.CellIdx) == cell);
            if (owner is null) continue;
            waits[id] = new TaskWait(TaskWait.Vehicle, RmsId: owner.ClaimedBy);
            if (owner is { Segment: 1, Status: JobStatus.Dispatched or JobStatus.Queued } && ks.Vehicles.First(v => v.RmsId == owner.ClaimedBy).State is VehicleState.Fault or VehicleState.Maintenance)
                await PutBackAsync(owner, now, $"车{owner.ClaimedBy} 故障或停用，{id} 在等这一单，换车做").ConfigureAwait(false);
        }
    }

    /// <summary>这一拍的等待原因给界面和业务桥接看；原因没变就保留开始时刻</summary>
    private void PublishWaits(Dictionary<string, TaskWait> waits)
    {
        lock (_diagLock)
        {
            foreach (var id in _waits.Keys.Where(k => !waits.ContainsKey(k)).ToList()) _waits.Remove(id);
            foreach (var (id, w) in waits)
                _waits[id] = _waits.TryGetValue(id, out var old) && (old.Code == w.Code || !old.IsPort && !w.IsPort) ? w with { Since = old.Since }
                    : w with { Since = _nowUtc().ToLocalTime() };   // 站台口的原因变了重新计时：出口有货等人取和设备异常不是一回事
        }
    }

    /// <summary>走不了的车挡住任务：每台车报警一次，不挡了再挡才再报。离线的满 3 分钟才报，之前只在任务上提示</summary>
    private async Task AlarmStuckAsync(Dictionary<string, TaskWait> waits, SiteSnapshot ks, int now)
    {
        var blocking = waits.Where(x => x.Value is { Code: TaskWait.Vehicle, RmsId: not null }).GroupBy(x => x.Value.RmsId!.Value).ToDictionary(g => g.Key, g => g.Select(x => x.Key).Order(StringComparer.Ordinal).ToList());
        _stuckAlarmed.RemoveWhere(r => !blocking.ContainsKey(r));
        bool JustLost(int rms) => ks.Vehicles.First(v => v.RmsId == rms) is { State: VehicleState.Offline, OnlineSinceUtc: { } since } && _nowUtc() - since < VehicleStateRules.OfflineAlarmAfter;
        foreach (var (rms, ids) in blocking.Where(x => !JustLost(x.Key) && _stuckAlarmed.Add(x.Key)))
        {
            string text = $"车 {rms}（{WhyStuck(ks, rms).Text}）挡住任务 {string.Join("、", ids.Take(3))}{(ids.Count > 3 ? $" 等 {ids.Count} 单" : "")}，它自己走不了，请人工处理";
            AddAlarm($"[{now}] {text}");
            await ManualCheckAsync(rms, text).ConfigureAwait(false);
        }
    }

    /// <summary>正在送货的路上，终点变得放不了：撤掉送货请求，车走完手上这一段就停，之后和别的驮货等待一样去空货位，能放了再送。已经到了、开始放货的不撤，返回 false。
    /// scene 非空 = 终点没问题，是被堵在外面：场面没变就一直等，见 RefusedWait</summary>
    private async Task<bool> HoldOffAsync(JobRecord j, TaskWait w, int now, int? scene = null)
    {
        bool off = false;
        await GuardAsync(j, "改去空货位等", async () =>
        {
            await _gateway.CancelRequestAsync(j.RequestId!).ConfigureAwait(false);
            if (await _gateway.QueryRequestAsync(j.RequestId!).ConfigureAwait(false) == RequestState.Completed) return;
            _refused[j.JobId] = (Describe(w), j.Dropoff.CellIdx, scene is null ? null : w, scene ?? 0);   // 这个请求号作废了，能放时换新的再送
            _holding[j.JobId] = 0;
            AddAlarm($"[{now}] {j.JobId} {(scene is null ? "送货途中终点变得放不了" : "送货的路走不通")}：{Describe(w)}，车{j.ClaimedBy} 先去空货位等");
            off = true;
        }).ConfigureAwait(false);
        return off;
    }

    /// <summary>路上被挡住在等什么：by = 挡路的车，它自己走不了、不能叫它让的写明为什么；为空 = 没有车挡着，就是没有路</summary>
    private TaskWait JamWait(int? by) => by is not int r ? new TaskWait(TaskWait.NoWay) : new TaskWait(_stuck.ContainsKey(r) ? TaskWait.Vehicle : _still.GetValueOrDefault(r, TaskWait.Traffic), RmsId: r);

    /// <summary>这台车在等哪几台车：有路线的看挂起记录，没有路线、在排队的看内核算的。是它自己 = 没有车挡着，就是没有路</summary>
    private static IReadOnlyList<int> BlockersOf(VehicleView v, SiteSnapshot ks) => v.HoldBlocker is { } hold ? hold.Blockers.Count > 0 ? hold.Blockers : [v.RmsId]
        : ks.WaitEdges.Where(e => e.FromRmsId == v.RmsId).Select(e => e.ToRmsId).ToList();

    /// <summary>
    /// 有地方要去、却停下来的车（路上被挡住、在排队等路、断线回来重算路）：停够 HintTicks 拍，写明在等哪台车；等提升机的写明哪台、有没有报故障。和别的车占了同一格、数据写不进库的、要乘的提升机还有没完成的任务组的，当场写明。
    /// 做搬运单的写在任务上，其余的写在车上；报的位置对不上的都写在车上
    /// </summary>
    private void HintHalted(SiteSnapshot ks, Dictionary<string, TaskWait> waits, int now)
    {
        var jobs = _store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).ToLookup(j => j.ClaimedBy!.Value);
        string? TaskOf(int rms) => jobs[rms].FirstOrDefault() is { Kind: IntentKind.Transport, Status: not JobStatus.ManualRequired } j && !_holding.ContainsKey(j.JobId) ? j.JobId : null;
        _carHalts.Clear();
        foreach (var v in ks.Vehicles)
        {
            if (v.Overlap is { } with)
            {
                _halted.Remove(v.RmsId);
                var w0 = new TaskWait(TaskWait.Overlap, with.Cell, RmsId: with.RmsId);
                if (TaskOf(v.RmsId) is { } id0) waits[id0] = w0; else _carHalts[v.RmsId] = w0;
                continue;
            }
            if (v.OffRouteCell is int off)
            {
                _halted.Remove(v.RmsId);
                int? holder = ks.Vehicles.FirstOrDefault(u => u.RmsId != v.RmsId && u.OccupiedCells.Contains(off))?.RmsId;
                _carHalts[v.RmsId] = new TaskWait(holder is null ? TaskWait.OffRoute : TaskWait.OffRouteTaken, off, RmsId: holder);
                continue;
            }
            if ((v.Freeze == StoreFreeze.PersistFault ? TaskWait.Saving : LiftBlockedOf?.Invoke(v.RmsId) is not null ? TaskWait.LiftBusy : null) is { } stop)
            {
                _halted.Remove(v.RmsId);
                if (TaskOf(v.RmsId) is { } id) waits[id] = new TaskWait(stop, RmsId: v.RmsId); else _carHalts[v.RmsId] = new TaskWait(stop, RmsId: v.RmsId);
                continue;
            }
            // 停着等提升机，不是被车挡住（已放行的还没走完，挡在后面的车不算）。自己断线、故障、停用的不算，见 HintOwnCar
            if (v.State == VehicleState.Working && (v.HoldBlocker is null || v.ConfirmedStep < v.GrantedStep) && LiftWaitOf?.Invoke(v.RmsId) is { } lift)
            {
                if (StoppedFor(v) < HintTicks) continue;
                string no = _map.Facilities!.First(f => f.Kind == ResourceKind.Lift && f.Id == lift.LiftId).Code.Replace("LIFT-", "");
                var w1 = lift.Fault == 0 ? new TaskWait(TaskWait.LiftWait, RmsId: v.RmsId, Lift: no) : new TaskWait(TaskWait.LiftFault, RmsId: v.RmsId, Lift: no, Fault: lift.Fault);
                if (TaskOf(v.RmsId) is not { } id1) _carHalts[v.RmsId] = w1;
                else if (waits.GetValueOrDefault(id1)?.Code is null or TaskWait.Stalled) waits[id1] = w1;
                continue;
            }
            if (v.Stalled && TaskOf(v.RmsId) is null) { _halted.Remove(v.RmsId); _carHalts[v.RmsId] = new TaskWait(TaskWait.Stalled, RmsId: v.RmsId); continue; }   // 做搬运单的 RefreshWaitsAsync 写在任务上
            bool halted = v.State is VehicleState.Idle or VehicleState.Working && !v.ManualRequired && !v.Closing && !v.CancelPending && (v.RouteId is null || v.ConfirmedStep >= v.GrantedStep)
                && (v.HoldBlocker is not null || (v.PendingGoal ?? v.ContinuationGoal) is not null);
            if (!halted) { _halted.Remove(v.RmsId); continue; }
            if (StoppedFor(v) < HintTicks || v.HoldBlocker?.Reason == WaitReason.PortClosed) continue;   // 等站台的，RefreshWaitsAsync 已经写了原因
            var by = BlockersOf(v, ks);
            var w = by.Count == 0 ? new TaskWait(TaskWait.TrafficQueue) : JamWait(by.FirstOrDefault(_stuck.ContainsKey, by[0]) is var r && r == v.RmsId ? null : r);
            if (TaskOf(v.RmsId) is { } job) waits.TryAdd(job, w);
            else _carHalts[v.RmsId] = Why(w, ks);
        }

        // 在现在这一格停了几拍
        int StoppedFor(VehicleView v)
        {
            if (!_halted.TryGetValue(v.RmsId, out var h) || h.Cell != v.LastConfirmed.CellIdx) _halted[v.RmsId] = h = (v.LastConfirmed.CellIdx, now);
            return now - h.Since;
        }
    }

    // 去充电、离桩、调层的移动每次都是新建的，兜底按车记
    private const string CarKeyPrefix = "车";
    /// <summary>这台空闲车刚被堵死放回，挡路的车还挡着：先不去充电、离桩、调层</summary>
    internal bool JammedIdle(int rms) => _putBack.Barred(CarKeyPrefix + rms) is not null;
    private static string BarKey(JobRecord j) => j.Kind == IntentKind.Transport ? j.JobId : CarKeyPrefix + j.ClaimedBy;

    /// <summary>
    /// 内核让不开的堵车：没取货的单当场放回待派，换一台车或换条路，兜底见 PutBackGuard。
    /// 车在层间线、轿厢里的不放回，等堵它的车走完。两台都没取货、换过来更快的两张都放回重新配车（暂停派车时不换）；其余只放回堵着的车里优先级最低、下单最晚的一张
    /// </summary>
    private async Task ReleaseJamsAsync(SiteSnapshot ks, int now)
    {
        _putBack.Refresh(ks, id => !id.StartsWith(CarKeyPrefix, StringComparison.Ordinal) && _store.Get(id) is not { Segment: 1, Status: not (JobStatus.Completed or JobStatus.Cancelled or JobStatus.ManualRequired) });
        _putBack.ForgetUnbound(id => _store.Get(id) is not { Status: JobStatus.ManualRequired or JobStatus.New or JobStatus.Claimed or JobStatus.Queued });
        foreach (var jam in await _gateway.TakeJamsAsync().ConfigureAwait(false))
            await GuardAsync($"{CarKeyPrefix}{string.Join("+", jam.Cars)} 堵车", null, $"车 {string.Join("、", jam.Cars)}", " ", "放回堵死的单", () => ReleaseJamAsync(jam, now)).ConfigureAwait(false);
    }

    private async Task ReleaseJamAsync(JamReport jam, int now)
    {
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        var inLift = ks.Vehicles.Where(v => v.InLift).Select(v => v.RmsId).ToHashSet();
        var all = _store.All().Where(j => j is { Segment: 1, Status: JobStatus.Dispatched or JobStatus.Queued, ClaimedBy: int r } && jam.Cars.Contains(r) && !inLift.Contains(r) && !Busy(j.JobId)).ToList();
        var jobs = new List<JobRecord>();
        var reading = new List<Task>();
        foreach (var j in all)
        {
            try { if (!await PickupSentAsync(j).ConfigureAwait(false)) jobs.Add(j); }
            catch (NotReadYetException x) { reading.Add(x.Read); }
            catch (Exception ex) { AddAlarm($"作业 {j.JobId} 的指令记录读不出来，先不放回：{ex.GetBaseException().Message}"); }
        }
        if (reading.Count > 0) throw new NotReadYetException(Task.WhenAll(reading));   // 几张单的都读完再来
        if (!jam.Swap) jobs = jobs.OrderBy(j => j.Priority).ThenByDescending(j => j.OrderTimeUtc).ThenByDescending(j => j.JobId, StringComparer.Ordinal).Take(1).ToList();
        else if (DispatchPaused || jobs.Count < jam.Cars.Count) jobs.Clear();
        foreach (var j in jobs)
        {
            int rms = j.ClaimedBy!.Value;
            var by = jam.Blockers.Where(r => r != rms).ToList();
            var (way, to) = j.Kind switch { IntentKind.Transport => ("去取货的路", "起点"), IntentKind.Charging => ("去充电的路", "充电位"), _ => ("去停车点的路", "停车点") };
            // 库出错没放成的不记：内核下一拍会再报
            if (await PutBackAsync(j, now, jam.Swap ? $"和车 {by[0]} 都还没取货，换过来做更快，重新配车" : by.Count > 0 ? $"{way}被车 {string.Join("、", by)} 堵死，让不开" : $"没有路能到{to}").ConfigureAwait(false))
                _putBack.Add(BarKey(j), rms, by, ks, jam.Way?.GetValueOrDefault(rms) ?? new HashSet<int>(), _laneOrder);
        }
        foreach (var j in all) ForgetTasks(j.JobId);
    }

    /// <summary>还没取货的单放回待派（取货指令已下发的不动），返回有没有放回。车走不了、路线收不了尾时先放单，旧认领以后再关</summary>
    private async Task<bool> PutBackAsync(JobRecord j, int now, string why)
    {
        bool done = false;
        if (Busy(j.JobId)) return false;   // 上一次改动还在写库：下一拍再看
        await GuardAsync(j, "放回待派", async () =>
        {
            if (_store.Get(j.JobId)?.Version != j.Version) return;   // 等读指令记录的这会儿变了
            if (await PickupSentAsync(j).ConfigureAwait(false)) return;
            var state = (await CancelJobCoreAsync(j.JobId, now, true, why).ConfigureAwait(false)).State;
            if (state == CancelJobState.Rejected) return;   // 没放成（正在停机）
            if (state == CancelJobState.Closing && _stuck.ContainsKey(j.ClaimedBy!.Value) && !Busy(j.JobId))   // 还在写库的，写完由每拍对账放单
                await SavedAsync(j.JobId, "放回待派", _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, why), () => { _closeLater.Add((j.ClaimedBy.Value, j.JobId, j.ClaimVersion, j.RequestId!)); IsDirty = true; return Task.CompletedTask; }).ConfigureAwait(false);
            AddAlarm($"[{now}] {j.JobId} 放回待派（车{j.ClaimedBy}）：{why}");
            done = true;
        }).ConfigureAwait(false);
        return done;
    }

    /// <summary>等待原因的中文说明（报警用；界面按 Code 翻译）</summary>
    private string Describe(TaskWait w)
    {
        string cell = w.Cell is int c ? CodeOf(c) ?? $"Cell{c}" : "";
        return w.Code switch
        {
            TaskWait.Inner => $"等待里侧货位 {cell} 先入库（{w.Barcode}）",
            TaskWait.Hole => $"里侧货位 {cell} 空着、没有任务，请在界面处理（改成有货后外侧自动接着放）",
            TaskWait.Blocked => $"路径不通，被货位 {cell} 的货挡住，请先移走，或改终点",
            TaskWait.Outbound => $"等待货位 {cell} 先出库（{w.Barcode}）",
            TaskWait.Inbound => $"等待货位 {cell} 先入库（{w.Barcode}）",
            TaskWait.Loop => $"和 {w.Barcode} 互相等，请取消其中一张，或改终点",
            TaskWait.NoGoods => $"起点货位 {cell} 没有货，先不派车",
            TaskWait.Duplicate => $"相同起点 {cell} 有 2 条以上任务，不能执行，请取消多余的",
            TaskWait.Vehicle => $"车 {w.RmsId} 挡住了任务，它自己走不了",
            TaskWait.NotReady => $"车 {w.RmsId} 报着故障或在手动，指令先不发，好了自动接着做",
            TaskWait.Unbound => $"刚和车 {w.RmsId} 解绑，等本层别的车来做",
            TaskWait.NoCar => "在排队，等空车",
            TaskWait.LayerFull => "这一层的车数已到上限，别的层的车进不来，等本层的车空出来",
            TaskWait.NoPower => "这一层的车电量不够（在充电、电量低，或读不到电量）",
            TaskWait.Traffic => $"路上被车 {w.RmsId} 挡住，等它让开",
            TaskWait.TrafficQueue => "路上堵车，等路空出来",
            TaskWait.NoWay => "路不通，没有车挡着：格被隔离、有货挡着，或提升机、充电位停用",
            TaskWait.Stalled => $"车 {w.RmsId} 有路可走却没往前走",
            TaskWait.Saving => $"车 {w.RmsId} 的数据还没写进库，写成前不放行",
            TaskWait.Overlap => $"和车 {w.RmsId} 占了同一格 {cell}，两台都先停住，等它们分开",
            TaskWait.LiftBusy => "要乘的提升机还有没完成的换层任务组，完成或删除以后才能再换层",
            TaskWait.LiftWait => $"车 {w.RmsId} 在等提升机 {w.Lift}",
            TaskWait.LiftFault => $"车 {w.RmsId} 在等提升机 {w.Lift}，它报着故障 {w.Fault}",
            TaskWait.LiftLeaving => $"等车 {w.RmsId} 开出提升机后取消",
            TaskWait.NoRoute => $"地图上没有路到 {cell}，请改终点",
            TaskWait.PickupNoGoods => $"车 {w.RmsId} 在 {cell} 取完货，有货开关报无货",
            TaskWait.PortGoods => $"出口 {cell} 有货，等待取走",
            TaskWait.PortLogic => $"出口 {cell} 没货，但逻辑有货没清，请核对后清除逻辑有货",
            TaskWait.PortEmpty => $"入口 {cell} 还没有货",
            TaskWait.PortBusy => $"站台 {cell} 的设备还没准备好",
            TaskWait.PortError => $"站台 {cell} 读不到，请检查设备通信和检测配置",
            TaskWait.PortCar => $"等待车 {w.RmsId} 离开站台 {cell}",
            TaskWait.PortFull => $"去出口 {cell} 的车已经够多，先不派",
            TaskWait.NoSpot => $"车 {w.RmsId} 挡着起点或终点，让不开：没有能停的地方",
            TaskWait.NoPath => $"车 {w.RmsId} 挡着起点或终点，让不开：出去的路被挡住了",
            TaskWait.LowPower => $"车 {w.RmsId} 挡着起点或终点，让不开：电量太低，开不动",
            _ => $"起点或终点停着车 {w.RmsId}",
        };
    }
}
