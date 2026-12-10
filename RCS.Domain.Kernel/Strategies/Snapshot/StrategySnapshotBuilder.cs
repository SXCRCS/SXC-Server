using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Snapshot/StrategySnapshotBuilder.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Snapshot，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Snapshot;

// yzc: 策略规格 §2 / D6 —— 快照构造方：一次派车轮只取一次快照，合并
//      内核只读查询（ISiteRuntime.Query）+ 业务作业存储（认领/令牌/口票据）+ 电量遥测 + 车型档案 + 场地配置版本。
//      他车有效计划投影由 SiteSnapshot.Routes 的公开预约窗派生（含晚点顺延、已许可段从现在起占用），静止车/隔离格永久占用。

/// <summary>yzc: 宿主登记的车辆档案（内核 VehicleView 不含倍率/能力，D6 缺口由宿主补齐）。</summary>
public sealed record VehicleProfile(int RmsId, double TimingMultiplier = 1.0, VehicleCapability? Capability = null);

/// <summary>yzc: 充电位配置（一桩一 Code；Healthy 由业务/设备状态维护）。</summary>
public sealed record ChargerConfig(string Code, int Layer, int CellIdx, TravelAxis EntryAxis = TravelAxis.Cross);

/// <summary>
/// yzc: 电量遥测存储（§4.3）：校验 0–100、乱序/重复（Sequence 单调）、时间回退；不合格样本拒收。
/// </summary>
public sealed class TelemetryStore
{
    private readonly object _lock = new();
    private readonly Dictionary<int, EnergySample> _latest = new();

    public bool Report(int rmsId, double socPercent, DateTime sampleUtc, long sequence)
    {
        if (double.IsNaN(socPercent) || socPercent < 0 || socPercent > 100) return false;
        lock (_lock)
        {
            if (_latest.TryGetValue(rmsId, out var old) && (sequence <= old.Sequence || sampleUtc < old.SampleUtc)) return false;
            _latest[rmsId] = new EnergySample(socPercent, sampleUtc, sequence);
            return true;
        }
    }

    public EnergySample? Latest(int rmsId)
    {
        lock (_lock) return _latest.TryGetValue(rmsId, out var s) ? s : null;
    }
}

/// <summary>
/// shk：线程安全的名称集合（按序号比较）：一把锁保护内部 HashSet，提供 Add / Remove / Contains / Clear / Count / 副本。
/// shk：用于 UnhealthyChargers 这类"业务线程写、快照组合线程读"的小集合，保留原 HashSet 的 Add / Contains 用法，调用方不用改【迁移方案§5-C-8】
/// </summary>
public sealed class ConcurrentNameSet
{
    private readonly HashSet<string> _set = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public bool Add(string name) { lock (_lock) return _set.Add(name); }
    public bool Remove(string name) { lock (_lock) return _set.Remove(name); }
    public bool Contains(string name) { lock (_lock) return _set.Contains(name); }
    public void Clear() { lock (_lock) _set.Clear(); }
    public int Count { get { lock (_lock) return _set.Count; } }
    /// <summary>shk：当前内容的副本（遍历用）</summary>
    public IReadOnlyList<string> Snapshot() { lock (_lock) return _set.ToList(); }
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
    private readonly DateTime _epochUtc;
    private readonly object _genLock = new();
    // shk：每车代次记录增加 SnapVer = 最近一次用来刷新代次的内核快照版本（SiteSnapshot.Version），用于识别晚到的旧快照【迁移方案§5-C-8】
    private readonly Dictionary<int, (string Fp, long Gen, long SnapVer)> _gen = new();

    // shk：充电桩故障集合改为线程安全集合——业务线程写（标记 / 恢复桩故障）、组合快照线程读，原 HashSet 无同步会并发损坏【迁移方案§5-C-8】
    public ConcurrentNameSet UnhealthyChargers { get; } = new();

    public StrategySnapshotBuilder(string siteId, ISiteRuntime kernel, SiteMap map, Func<StrategyConfig> config, IJobStore store,
        TelemetryStore telemetry, IEnumerable<VehicleProfile> profiles, IEnumerable<ChargerConfig> chargers, Func<DateTime> nowUtc,
        DateTime epochUtc)
    {
        _siteId = siteId; _kernel = kernel; _map = map; _config = config; _store = store; _telemetry = telemetry;
        _profiles = profiles.ToDictionary(p => p.RmsId);
        _chargers = chargers.OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        _nowUtc = nowUtc; _epochUtc = epochUtc;
    }

    public SiteMap Map => _map;

    /// <summary>yzc: 本车当前局部代次（网关首次登记请求时校验）。</summary>
    public long GenerationOf(int rmsId)
    {
        lock (_genLock) return _gen.TryGetValue(rmsId, out var g) ? g.Gen : 0;
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：对内核取一次只读快照（执行器每拍只取一次，置脏签名 / 对账 / 组合共用）</summary>
    public SiteSnapshot Capture() => _kernel.Query();

    /// <summary>yzc: 内核里当前空闲可派的车号，供执行器判“车转空闲”自动置脏。【章节12-Shk-策略模块】E-12：口径 = DispatchEligibility.IsIdle（与快照 / 候选同一映射）</summary>
    public IReadOnlyList<int> IdleVehicleIds() => IdleVehicleIds(_kernel.Query());

    public static IReadOnlyList<int> IdleVehicleIds(SiteSnapshot ks) =>
        ks.Vehicles.Where(v => DispatchEligibility.IsIdle(v, ks.RunState)).Select(v => v.RmsId).OrderBy(x => x).ToList();

    /// <summary>yzc: 取一次内核快照（同时记下取数时刻）再组合（= Compose(Capture(), 取数时刻)）</summary>
    public StrategySnapshot Build() => Compose(_kernel.Query(), _nowUtc());

    /// <summary>yzc: 【章节12-Shk-策略模块】取数时刻（与 Capture 同时取，作为 Compose 的输入，组合过程中不再读时钟）</summary>
    public DateTime NowUtc() => _nowUtc();

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】E-12 §12.2：一次取数 + 组合。只用传入的内核快照 ks，不再在构造过程中另取内核状态（巷道驶出判定也用 ks），
    /// yzc: 同一 ks（及同一作业库 / 遥测 / 配置）得到同一策略快照，可复现、可回放。
    /// yzc: 作业库与内核是两个数据源，不能同一时刻读取：二者的不同步由提交时复核闭合（作业 Version 条件认领 + 车辆代次 / 构建号 / 配置版本校验，§12.4）
    /// </summary>
    // yzc: 【章节12-Shk-策略模块】nowUtc = 取数时刻（决定遥测龄期，属语义输入）：由调用方与 ks 同时取得传入，组合过程不读时钟（SM-8 曾抓到组合时读时钟导致同一快照组合结果不同）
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
        foreach (var v in ks.Vehicles.OrderBy(v => v.RmsId))
        {
            var prof = _profiles.TryGetValue(v.RmsId, out var p) ? p : new VehicleProfile(v.RmsId);
            RouteView? rv = v.RouteId is not null && routes.TryGetValue(v.RouteId, out var r0) ? r0 : null;
            // yzc: 【章节12-Shk-策略模块】E-12：活跃判定直接用内核纯函数 RouteStateRules.IsActive（不再手写三态）
            bool activeRoute = rv is not null && RouteStateRules.IsActive(rv.Status);

            // yzc: 【章节12-Shk-策略模块】E-12：不可派标记唯一映射（DispatchUnknown 取独立标志、CancelPending 置取消位、待终点确认单独成位）
            var blocks = DispatchEligibility.Blocks(v, ks.RunState);

            activeByVehicle.TryGetValue(v.RmsId, out var claim);
            DispatchPurpose? purpose = claim is null ? null : claim.Kind switch
            {
                IntentKind.Charging => DispatchPurpose.Charging,
                IntentKind.Relocation => DispatchPurpose.Relocation,
                _ => claim.Segment == 2 || claim.Status == JobStatus.PickedUp ? DispatchPurpose.JobLoaded : DispatchPurpose.JobEmpty,
            };

            // yzc: 剩余意图能耗（§4.2 在途处置）：当前路线剩余动作按预约窗时长估算；终点取路线终点（demo 近似，未含段2/取放）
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

            var ctx = new MotionContext(v.LastConfirmed.Axis, v.Height, v.Load, true, prof.TimingMultiplier);
            // yzc: 局部代次：本车位姿/层、水位/路线、可派状态、车型倍率/真实上下文、能耗依据变化时递增；他车变化不递增本车
            string fp = string.Join("|", v.State, v.LastConfirmed, v.RouteId, v.ConfirmedStep, v.GrantedStep, v.PendingGoal, v.ContinuationGoal,
                v.RequestId, v.Freeze, v.Closing, v.ManualRequired, v.Height, v.Load, prof.TimingMultiplier, cfg.Charging.EnergyModelVersion);
            long gen;
            lock (_genLock)
            {
                // shk：两个线程（如界面与 Tick）并发组合时，旧快照可能晚于新快照到达这里；原逻辑按指纹变化递增，会让代次在新旧之间来回抖动，
                // shk：网关随即误判"依据过期"拒单。现在：快照版本比已记录的旧 → 不刷新记录；指纹也不同 → 返回 0（基于旧数据的决策提交时被网关拒绝，
                // shk：符合"依据过期"本意）；版本为 0（测试替身不提供版本）按原逻辑处理【迁移方案§5-C-8】
                if (!_gen.TryGetValue(v.RmsId, out var g)) { gen = 1; _gen[v.RmsId] = (fp, gen, ks.Version); }
                else if (ks.Version != 0 && ks.Version < g.SnapVer) gen = g.Fp == fp ? g.Gen : 0;
                else
                {
                    gen = g.Fp == fp ? g.Gen : g.Gen + 1;
                    _gen[v.RmsId] = (fp, gen, Math.Max(ks.Version, g.SnapVer));
                }
            }

            vehicles.Add(new StrategyVehicle(v.RmsId, v.ModelId, prof.TimingMultiplier, v.State, v.LastConfirmed, ctx, v.RouteId, v.RequestId, gen,
                blocks, _telemetry.Latest(v.RmsId), cfg.Charging.EnergyModelVersion, prof.Capability ?? new VehicleCapability(),
                claim?.JobId, purpose, remainWh, remainEnd));

            // ---- 占用投影 ----
            if (activeRoute)
            {
                var route = rv!.Route;
                int from = Math.Max(0, v.ConfirmedStep);
                for (int s = from; s <= route.LastStep; s++)
                {
                    var w = route.Reservations[s];
                    int a = w.FromTick, b = w.ToTick == Tick.Forever ? Tick.Forever : Tick.AddSaturating(w.ToTick, v.DelayTicks);
                    if (s <= v.GrantedStep) { a = Math.Min(a, now); b = Math.Max(b, now + 1); }   // yzc: 已许可未走完：从现在起就占
                    occupancy.Add(new OccupancyWindow(v.RmsId, w.Layer, w.CellIdx, a, b));
                }
                foreach (var c in v.OccupiedCells) occupancy.Add(new OccupancyWindow(v.RmsId, v.LastConfirmed.Layer, c, now, now + 1));
            }
            else
            {
                // yzc: 无有效路线的车（空闲/故障/离线/排队中）静止在原地：脚下格与占用格永久占用
                foreach (var c in v.OccupiedCells.Append(v.LastConfirmed.CellIdx).Distinct())
                    occupancy.Add(new OccupancyWindow(v.RmsId, v.LastConfirmed.Layer, c, now, Tick.Forever));
            }
        }

        var blocked = ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell)
            .Select(l => l.Resource.CellIdx).Distinct().OrderBy(c => c).ToList();

        var strategyJobs = jobs.Where(j => j.Kind == IntentKind.Transport && j.Status != JobStatus.Completed && j.Status != JobStatus.Cancelled)
            .Select(j => new StrategyJob(j.JobId, j.Segment, j.Pickup, j.Dropoff, j.Priority, j.OrderTimeUtc, j.DeadlineTick, j.Version, j.Status,
                j.Requirement, j.ServicePointKey, j.PortKey, j.Lane, j.PreconditionsMet))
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
            // yzc: 评审修正：物理占位车没有本桩的活动充电认领 → 停占（不会自己离开），供 ChargerReach.Usable 判不可用
            bool parked = physical is int pr && !jobs.Any(j => j.Kind == IntentKind.Charging && j.ChargerCode == ch.Code
                                                               && j.ClaimedBy == pr && JobRules.IsActive(j.Status));
            chargers.Add(new ChargerView(ch.Code, ch.Layer, ch.CellIdx, ch.EntryAxis, !UnhealthyChargers.Contains(ch.Code), occupant, queue, parked));
        }

        // ---- 【章节12-Shk-策略模块】巷道视图（§3.2/§3.3：只给 LaneLoad 软项与诊断用巷内车辆，不做派车期容量）----
        var lanes = new List<LaneView>();
        foreach (var lane in (_map.Lanes ?? Array.Empty<Lane>()).OrderBy(l => l.LaneId))
        {
            var occupants = new List<LaneOccupant>();
            foreach (var v in ks.Vehicles.OrderBy(v => v.RmsId))
            {
                int ord = IndexIn(lane, v.LastConfirmed.CellIdx);
                if (ord < 0 || v.LastConfirmed.Layer != lane.Layer) continue;
                occupants.Add(new LaneOccupant(v.RmsId, ord, IsDrivingOut(ks, v, lane)));
            }
            // yzc: 【章节12-Shk-策略模块】LaneLoad = 目标巷道当前作业车数（活动认领、非排队）+ 排队数（Queued）
            var laneJobs = jobs.Where(j => j.Kind == IntentKind.Transport && JobRules.IsActive(j.Status) && j.Lane?.LaneId == lane.LaneId).ToList();
            int queued = laneJobs.Count(j => j.Status == JobStatus.Queued);
            int active = laneJobs.Where(j => j.Status != JobStatus.Queued && j.ClaimedBy is not null).Select(j => j.ClaimedBy!.Value).Distinct().Count();
            lanes.Add(new LaneView(lane.LaneId, lane.Cells.Count, active, queued, occupants));
        }

        var kc = _map.Config ?? new KernelConfig();
        return new StrategySnapshot(_siteId, _map.BuildId, cfg.Version, now, _epochUtc, nowUtc, _map.TickMs, ks.RunState,
            vehicles, strategyJobs, chargers, lanes, _store.PortRemaining(), occupancy, blocked, cfg.Dispatch.EffectiveBudget,
            kc.MinFollowGapTicks, kc.PlanHorizonTicks);
    }

    /// <summary>yzc: 驶出中：车在巷内、有活跃路线，且路线剩余步会离开本巷（诊断用）。</summary>
    public bool IsDrivingOutOfLane(int rmsId, int laneId)
    {
        var ks = _kernel.Query();
        var v = ks.Vehicles.FirstOrDefault(x => x.RmsId == rmsId);
        var lane = _map.Lanes?.FirstOrDefault(l => l.LaneId == laneId);
        return v is not null && lane is not null && IsDrivingOut(ks, v, lane);
    }

    private static bool IsDrivingOut(SiteSnapshot ks, VehicleView v, Lane lane)
    {
        if (v.RouteId is null || IndexIn(lane, v.LastConfirmed.CellIdx) < 0) return false;
        var rv = ks.Routes.FirstOrDefault(r => r.Route.RouteId == v.RouteId);
        if (rv is null) return false;
        for (int s = Math.Max(0, v.ConfirmedStep); s <= rv.Route.LastStep; s++)
            if (IndexIn(lane, rv.Route.Poses[s].CellIdx) < 0) return true;
        return false;
    }

    private static int IndexIn(Lane lane, int cell)
    {
        for (int i = 0; i < lane.Cells.Count; i++) if (lane.Cells[i] == cell) return i;
        return -1;
    }

    /// <summary>yzc: 由格推导作业巷道引用（作业格在巷道中的序号 + 进入端）。不在任何巷道返回 null。</summary>
    public static JobLaneRef? LaneRefFor(SiteMap map, int cellIdx, int entryEnd)
    {
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>())
        {
            int i = IndexIn(lane, cellIdx);
            if (i >= 0) return new JobLaneRef(lane.LaneId, entryEnd, i);
        }
        return null;
    }
}
