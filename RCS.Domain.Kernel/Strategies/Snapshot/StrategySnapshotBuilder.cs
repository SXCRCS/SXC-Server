using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Snapshot;

// 快照构造方：一次派车轮只取一次快照，合并
//      内核只读查询（ISiteRuntime.Query）+ 业务作业存储（认领/令牌/口票据）+ 电量遥测 + 车型档案 + 场地配置版本。
//      他车有效计划投影由 SiteSnapshot.Routes 的公开预约窗派生（含晚点顺延、已许可段从现在起占用），静止车/隔离格永久占用。

/// <summary>宿主登记的车辆档案（内核 VehicleView 不含倍率/能力，由宿主补齐）。</summary>
public sealed record VehicleProfile(int RmsId, double TimingMultiplier = 1.0, VehicleCapability? Capability = null);

/// <summary>充电位配置（一桩一 Code；Healthy 由业务/设备状态维护）。</summary>
public sealed record ChargerConfig(string Code, int Layer, int CellIdx, TravelAxis EntryAxis = TravelAxis.Cross);

/// <summary>
/// 电量遥测存储：校验 0–100、乱序/重复（Sequence 单调）、时间回退；不合格样本拒收。
/// </summary>
public sealed class TelemetryStore
{
    private readonly object _lock = new();
    private readonly Dictionary<int, EnergySample> _latest = new();

    /// <param name="charging">车自己报的是不是在充电，null = 没报</param>
    public bool Report(int rmsId, double socPercent, DateTime sampleUtc, long sequence, bool? charging = null)
    {
        if (double.IsNaN(socPercent) || socPercent < 0 || socPercent > 100) return false;
        lock (_lock)
        {
            if (_latest.TryGetValue(rmsId, out var old) && (sequence <= old.Sequence || sampleUtc < old.SampleUtc)) return false;
            _latest[rmsId] = new EnergySample(socPercent, sampleUtc, sequence, charging);
            return true;
        }
    }

    public EnergySample? Latest(int rmsId)
    {
        lock (_lock) return _latest.TryGetValue(rmsId, out var s) ? s : null;
    }
}

public sealed class StrategySnapshotBuilder
{
    private readonly string _siteId;
    private readonly ISiteRuntime _kernel;
    private readonly SiteMap _map;
    private readonly Func<StrategyConfig> _config;
    private readonly IJobStore _store;
    private readonly TelemetryStore _telemetry;
    private readonly IReadOnlyDictionary<int, VehicleProfile> _profiles;
    private readonly IReadOnlyList<ChargerConfig> _chargers;
    private readonly Func<DateTime> _nowUtc;

    public StrategySnapshotBuilder(string siteId, ISiteRuntime kernel, SiteMap map, Func<StrategyConfig> config, IJobStore store,
        TelemetryStore telemetry, IEnumerable<VehicleProfile> profiles, IEnumerable<ChargerConfig> chargers, Func<DateTime> nowUtc)
    {
        _siteId = siteId; _kernel = kernel; _map = map; _config = config; _store = store; _telemetry = telemetry;
        _profiles = profiles.ToDictionary(p => p.RmsId);
        _chargers = chargers.OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        _nowUtc = nowUtc;
        foreach (var lane in map.Lanes ?? []) foreach (int c in lane.Cells) _laneOf[c] = lane.LaneId;
    }

    public SiteMap Map => _map;
    private readonly Dictionary<int, int> _laneOf = new();   // 格 → 通道

    /// <summary>正按路线在走：故障、掉线、收尾、取消中的车停在原地，后面没走的路线不作数（与内核规划视图同一口径）</summary>
    private static bool Driving(VehicleView v) => v.RouteId is not null && v.State == VehicleState.Working && !v.Closing && !v.CancelPending;

    /// <summary>长期占着该格的车（静止车的脚下 / 占用格、行驶车的路线终点），升序；执行器判断"挂起的任务能不能重新算"用</summary>
    public static IReadOnlyList<int> HoldersOf(SiteSnapshot ks, int cell)
    {
        var ends = ks.Routes.Where(r => RouteStateRules.IsActive(r.Status)).ToDictionary(r => r.Route.RouteId, r => r.Route.Poses[^1].CellIdx);
        return ks.Vehicles.Where(v => Driving(v) && ends.TryGetValue(v.RouteId!, out int end) ? end == cell
                : v.LastConfirmed.CellIdx == cell || v.OccupiedCells.Contains(cell))
            .Select(v => v.RmsId).OrderBy(x => x).ToList();
    }

    /// <summary>该车最近一次上报的电量（%），没有上报为 null</summary>
    public double? SocOf(int rmsId) => EnergyOf(rmsId)?.SocPercent;

    /// <summary>该车最近一次上报的电量和是不是在充电，没有上报为 null</summary>
    public EnergySample? EnergyOf(int rmsId) => _telemetry.Latest(rmsId);

    /// <summary>对内核取一次只读快照（执行器每拍只取一次，置脏签名 / 对账 / 组合共用）</summary>
    public Task<SiteSnapshot> CaptureAsync() => _kernel.QueryAsync();

    /// <summary>内核里当前空闲可派的车号，执行器据此判断有没有车刚空下来（口径同 DispatchEligibility.IsIdle）</summary>
    public static IReadOnlyList<int> IdleVehicleIds(SiteSnapshot ks) =>
        ks.Vehicles.Where(v => DispatchEligibility.IsIdle(v, ks.RunState)).Select(v => v.RmsId).OrderBy(x => x).ToList();

    /// <summary>取一次内核快照（同时记下取数时刻）再组合（= Compose(CaptureAsync(), 取数时刻)）</summary>
    public async Task<StrategySnapshot> BuildAsync() => Compose(await _kernel.QueryAsync().ConfigureAwait(false), _nowUtc());

    /// <summary>取数时刻（与 Capture 同时取，作为 Compose 的输入，组合过程中不再读时钟）</summary>
    public DateTime NowUtc() => _nowUtc();

    /// <summary>
    // 一次取数 + 组合。只用传入的内核快照 ks，不再在构造过程中另取内核状态（巷道驶出判定也用 ks），
    /// 同一 ks（及同一作业库 / 遥测 / 配置）得到同一策略快照，可复现、可回放。
    /// 作业库与内核是两个数据源，不能同一时刻读取：二者的不同步由提交时复核闭合（作业 Version 条件认领 + 车辆代次 / 构建号 / 配置版本校验）
    /// </summary>
    // nowUtc = 取数时刻（决定遥测龄期，属语义输入）：由调用方与 ks 同时取得传入，组合过程不读时钟（SM-8 曾抓到组合时读时钟导致同一快照组合结果不同）
    public StrategySnapshot Compose(SiteSnapshot ks, DateTime nowUtc)
    {
        var cfg = _config();
        int now = ks.NowTick;
        var jobs = _store.All();
        var activeByVehicle = jobs.Where(j => JobRules.IsActive(j.Status) && j.ClaimedBy is not null)
            .GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => g.First());
        var routes = ks.Routes.ToDictionary(r => r.Route.RouteId, r => r);

        var vehicles = new List<StrategyVehicle>();
        var occupancy = new List<OccupancyWindow>();
        var workers = new Dictionary<int, int?>();   // 在做搬运的车 → 正要去的格
        foreach (var v in ks.Vehicles.OrderBy(v => v.RmsId))
        {
            var prof = _profiles.TryGetValue(v.RmsId, out var p) ? p : new VehicleProfile(v.RmsId);
            RouteView? rv = v.RouteId is not null && routes.TryGetValue(v.RouteId, out var r0) ? r0 : null;
            // 活跃判定直接用内核纯函数 RouteStateRules.IsActive（不再手写三态）
            bool activeRoute = rv is not null && RouteStateRules.IsActive(rv.Status);

            // 不可派标记唯一映射（DispatchUnknown 取独立标志、CancelPending 置取消位、待终点确认单独成位）
            var blocks = DispatchEligibility.Blocks(v, ks.RunState);
            activeByVehicle.TryGetValue(v.RmsId, out var claim);
            // 车上有货，或托板升着却没检测到货（派去取货车会报异常）：不派新任务。刚取到货、还没重新报空闲时按载货状态算。
            // 载着自己那一单的货不算（刚停稳、马上要放）：有作业本来就不派新单，标了反而当成本层没车，会马上从别层叫车
            bool ownGoods = claim is { Kind: IntentKind.Transport, Status: not JobStatus.ManualRequired };
            if (DispatchEligibility.GoodsUnclear(v, ownGoods) || !ownGoods && v is { IdleConfirmed: true, Carrying: true } or { State: VehicleState.Idle, IdleConfirmed: false, Load: LoadState.Loaded }) blocks |= VehicleBlock.ManualRequired;
            DispatchPurpose? purpose = claim is null ? null : claim.Kind switch
            {
                IntentKind.Charging => DispatchPurpose.Charging,
                IntentKind.Relocation => DispatchPurpose.Relocation,
                _ => claim.Segment == 2 || claim.Status == JobStatus.PickedUp ? DispatchPurpose.JobLoaded : DispatchPurpose.JobEmpty,
            };

            // 剩余意图能耗（在途处置）：当前路线剩余动作按预约窗时长估算；终点取路线终点（近似，未含段2/取放）
            double remainWh = 0;
            Pose? remainEnd = null;
            if (activeRoute)
            {
                var route = rv!.Route;
                var power = cfg.Charging.EffectivePower;
                for (int s = Math.Max(1, v.ConfirmedStep + 1); s <= route.LastStep; s++)
                {
                    var w = route.Reservations[s - 1];
                    double sec = Math.Max(1, route.Reservations[s].FromTick - w.FromTick) * _map.TickMs / 1000.0;
                    remainWh += Trial.EnergyModel.ActionWh(route.Actions[s]?.Kind, v.Load, sec, power);
                }
                remainEnd = route.Poses[^1];
            }

            if (claim is { Kind: IntentKind.Transport }) workers[v.RmsId] = v.ContinuationGoal ?? remainEnd?.CellIdx ?? v.PendingGoal;

            // 正在去哪些层（每层车数上限用）：路线终点、排队目标（人工移车没有认领，只能从这两项看出来）、认领的作业
            var heading = new List<int>();
            if (remainEnd is { } re) heading.Add(re.Layer);
            if (v.PendingGoal is int pg) heading.Add(_map.LayerOf(pg));
            if (claim is not null)
            {
                if (claim.Segment == 1 && claim.Status != JobStatus.PickedUp) heading.Add(claim.Pickup.Layer);
                heading.Add(claim.Dropoff.Layer);
            }
            heading = heading.Where(l => l != v.LastConfirmed.Layer).Distinct().ToList();

            var ctx = new MotionContext(v.LastConfirmed.Axis, v.Height, v.Load, true, prof.TimingMultiplier);
            // 局部代次：本车位姿/层、水位/路线、可派状态、请求、冻结、收尾、高度载货变化即变；他车变化不影响本车
            // 代次 = 车辆依据指纹 VehicleBasis.Of（无状态纯函数）：内核在提交准入时按当前车辆视图重算比对，对不上就判依据过期
            // 车型倍率与能耗模型版本是会话内常量，不参与
            long gen = VehicleBasis.Of(v);

            vehicles.Add(new StrategyVehicle(v.RmsId, v.ModelId, prof.TimingMultiplier, v.State, v.LastConfirmed, ctx, v.RouteId, v.RequestId, gen,
                blocks, _telemetry.Latest(v.RmsId), cfg.Charging.EnergyModelVersion, prof.Capability ?? new VehicleCapability(),
                claim?.JobId, purpose, remainWh, remainEnd, heading.Count > 0 ? heading : null));

            // ---- 占用投影 ----
            if (activeRoute && Driving(v))
            {
                var route = rv!.Route;
                int from = Math.Max(0, v.ConfirmedStep);
                // 正送往站台、还没开到的：放完就走，不算一直占着站台，去同一出口的下一单照样派得出去，先后由排队规则管（PortGate）。已经停在站台上的照旧
                bool leaves = claim is { Kind: IntentKind.Transport, Segment: 2 } && PortGate.IsPort(_map, claim.Dropoff.CellIdx) && route.Poses[^1].CellIdx == claim.Dropoff.CellIdx && v.LastConfirmed.CellIdx != claim.Dropoff.CellIdx;
                for (int s = from; s <= route.LastStep; s++)
                {
                    var w = route.Reservations[s];
                    int end = leaves && w.ToTick == Tick.Forever ? w.FromTick + 1 : w.ToTick;
                    int a = w.FromTick, b = end == Tick.Forever ? Tick.Forever : Tick.AddSaturating(end, v.DelayTicks);
                    if (s <= v.GrantedStep) { a = Math.Min(a, now); b = Math.Max(b, now + 1); }   // 已许可未走完：从现在起就占
                    occupancy.Add(new OccupancyWindow(v.RmsId, w.Layer, w.CellIdx, a, b));
                }
                foreach (var c in v.OccupiedCells) occupancy.Add(new OccupancyWindow(v.RmsId, v.LastConfirmed.Layer, c, now, now + 1));
            }
            else
            {
                // 无有效路线的车（空闲/故障/离线/排队中）静止在原地：脚下格与占用格永久占用
                foreach (var c in v.OccupiedCells.Append(v.LastConfirmed.CellIdx).Distinct())
                    occupancy.Add(new OccupancyWindow(v.RmsId, v.LastConfirmed.Layer, c, now, Tick.Forever));
            }
        }

        // 隔离的格，加上停用的提升机、充电位占的格：内核算路时都不让进，试算要一样，不然派出去才发现没有路
        var closed = ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined).Select(l => l.Resource).ToHashSet();
        var blocked = closed.Where(r => r.Kind == ResourceKind.Cell).Select(r => r.CellIdx)
            .Concat((_map.Facilities ?? []).Where(f => closed.Contains(new Resource(f.Kind, -1, -1, f.Id))).SelectMany(f => f.Cells).Where(c => _map.HasLayer(c.Layer)).Select(c => _map.GlobalOf(c.Layer, c.CellIdx)))
            .Distinct().OrderBy(c => c).ToList();

        var strategyJobs = jobs.Where(j => j.Kind == IntentKind.Transport && j.Status != JobStatus.Completed && j.Status != JobStatus.Cancelled)
            .Select(j => new StrategyJob(j.JobId, j.Segment, j.Pickup, j.Dropoff, j.Priority, j.OrderTimeUtc, j.Version, j.Status,
                j.PreconditionsMet, InOutTurn.FlowOf(_map, j.Pickup.CellIdx, j.Dropoff.CellIdx), _laneOf.TryGetValue(j.Pickup.CellIdx, out int at) ? at : null))
            .ToList();

        // ---- 充电位：物理占用者优先，其次按认领先后排队 ----
        var chargers = new List<ChargerView>();
        foreach (var ch in _chargers)
        {
            int? physical = ks.Vehicles.FirstOrDefault(v => v.LastConfirmed.Layer == ch.Layer
                && (v.LastConfirmed.CellIdx == ch.CellIdx || v.OccupiedCells.Contains(ch.CellIdx)))?.RmsId;
            var claimers = jobs.Where(j => j.Kind == IntentKind.Charging && j.ChargerCode == ch.Code && JobRules.IsActive(j.Status) && j.ClaimedBy != physical)
                .OrderBy(j => j.ClaimVersion).ThenBy(j => j.JobId, StringComparer.Ordinal).Select(j => j.ClaimedBy!.Value).ToList();
            int? occupant = physical ?? (claimers.Count > 0 ? claimers[0] : null);
            int queue = physical is null ? Math.Max(0, claimers.Count - 1) : claimers.Count;
            // 物理占位车没有本桩的活动充电认领 → 停占（不会自己离开），供 ChargerReach.Usable 判不可用
            bool parked = physical is int pr && !jobs.Any(j => j.Kind == IntentKind.Charging && j.ChargerCode == ch.Code
                                                               && j.ClaimedBy == pr && JobRules.IsActive(j.Status));
            chargers.Add(new ChargerView(ch.Code, ch.Layer, ch.CellIdx, ch.EntryAxis, !ks.IsChargerDisabled(ch.CellIdx), occupant, queue, parked));
        }

        // ---- 通道里有没有车在忙：做搬运的车正要进来，或在里面还没走。双通道的车已经在往外开的不算，后车能从另一头进 ----
        var lanes = new List<LaneView>();
        foreach (var lane in (_map.Lanes ?? Array.Empty<Lane>()).OrderBy(l => l.LaneId))
        {
            bool busy = ks.Vehicles.Any(v => v.LastConfirmed.Layer == lane.Layer && lane.Cells.Contains(v.LastConfirmed.CellIdx) && workers.ContainsKey(v.RmsId) && (lane.DeadEnd || !IsDrivingOut(ks, v, lane)))
                || workers.Values.Any(c => c is int to && _laneOf.TryGetValue(to, out int id) && id == lane.LaneId);
            lanes.Add(new LaneView(lane.LaneId, busy));
        }

        var kc = _map.Config ?? new KernelConfig();
        return new StrategySnapshot(_siteId, _map.BuildId, cfg.Version, now, nowUtc, _map.TickMs, ks.RunState,
            vehicles, strategyJobs, chargers, lanes, occupancy, blocked, cfg.Dispatch.EffectiveBudget,
            kc.MinFollowGapTicks, kc.PlanHorizonTicks);
    }

    /// <summary>驶出中：车在通道里、有路线在走，而且剩下的步会离开这条通道</summary>
    private static bool IsDrivingOut(SiteSnapshot ks, VehicleView v, Lane lane)
    {
        if (v.RouteId is null) return false;
        var rv = ks.Routes.FirstOrDefault(r => r.Route.RouteId == v.RouteId);
        if (rv is null) return false;
        for (int s = Math.Max(0, v.ConfirmedStep); s <= rv.Route.LastStep; s++)
            if (!lane.Cells.Contains(rv.Route.Poses[s].CellIdx)) return true;
        return false;
    }
}
