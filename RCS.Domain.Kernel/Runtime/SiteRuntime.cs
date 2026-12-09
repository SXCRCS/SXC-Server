// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// yzc: 场地运行时（方案 §13，修复方案 T1/T9）——内核唯一入口，取代 v0.6 demo 的 KernelFacade + Orchestrator。
/// yzc: 【章节13-编排层】单写者：所有公开入口与事件回调都作为消息进同一个收件箱（Channel），由唯一的循环线程依次执行，
/// yzc: 内核状态不加锁；"检查不相交 + 登记许可"在一条消息内完成，天然原子（循环本体见 SiteRuntime.Loop.cs）。
/// yzc: 时间只从注入的 IClock 取，同样的输入顺序必然得到同样的输出（可回放，输入记录见 IKernelInputRecorder）。
/// yzc: 文件按职责分为：入口与编排 / 单写者循环（Loop）/ 位置事件（§6.2）/ 段许可（§8.7A）/ 活性（§9）/ 快照。
/// </summary>
public sealed partial class SiteRuntime : ISiteRuntime, ISegmentPermitPort, IDisposable {
    private readonly SiteMap _map;
    private readonly KernelConfig _cfg;
    private readonly Dictionary<string, IVehicleAdapter> _models;
    private readonly IVehicleCommandPort _cmd;
    private readonly IClock _clock;
    private readonly IKernelStore _store;
    // yzc: v0.7A：保存事件端口与订阅的委托，Dispose 时退订，旧实例"死掉"后不再处理任何事件（重启模拟、宿主换实例）
    private readonly IVehicleEventPort _events;
    private readonly Action<VehiclePositionEvent> _onPosition;
    private readonly Action<VehicleTaskProgress> _onProgress;
    private readonly Action<VehicleOffline> _onOffline;
    private readonly Action<VehicleOnline> _onOnline;
    private readonly Action<VehicleFaulted> _onFaulted;
    private readonly Action<VehicleTelemetry> _onTelemetry;
    private readonly Action<VehicleCommandsInvalidated> _onInvalidated;   // yzc: 【章节8.3-Shk-车辆状态机】E-10 R5：作废全部命令的异步确认

    private readonly ReservationTable _table = new();
    // yzc: 【章节8.1-Shk-资源类型】资源目录（巷道 / 设施 / 区域，场地配置只读）+ 资源账本（运行态）；_lanes / _zones 是目录的两个索引
    private readonly ResourceCatalog _catalog;
    private readonly ResourceLedger _ledger;
    private readonly LaneIndex _lanes;
    private readonly ZoneIndex _zones;
    private readonly DistanceCache _dist;
    private readonly PathPlanner _planner = new();
    // yzc: 避让模块（方案 §11.2）：评分器可替换，默认 DefaultEvasionScorer；系数来自 SiteMap.Evasion.Weights
    private readonly IEvasionScorer _evasionScorer;
    private readonly EvasionConfig _evasionCfg;
    private readonly IReadOnlySet<int> _keyCells;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = new();
    private readonly List<Alarm> _alarms = new();

    private DateTime _origin;
    private SiteRunState _runState = SiteRunState.Running;
    // yzc: 编排层 #17：路线号不再用内存计数 _routeSeq（重启 / 记录删净后会从 R1 重编），改由 IKernelStore.NextRouteSeqAsync 持久序列分配
    // yzc: D-13 修复：用 long 且初值足够小但不会溢出；原来 int.MinValue 让 now - _lastLivenessTick 溢出成负数，活性扫描永远不启动
    private long _lastLivenessTick = long.MinValue / 4;
    private List<WaitEdgeView> _lastEdges = new();
    // yzc: 【章节9.2-Shk-死锁与活性】L3：环登记簿（观测 / 节流，不落库）：同一环按 DeadlockRetryTicks 重试，首见告警一次，首次全员失败才升 Critical
    private readonly CycleRegistry _cycleRegistry = new();
    // yzc: 场地变化版本号：车推进、路线结束、状态迁移、人工处置时加一；排队的移动请求只在它变化后才重试（事件唤醒，不空转）
    private long _changeVersion;
    private long _retriedVersion = -1;

    // yzc: 段许可推送（阻塞解除 / 预放行），适配层订阅
    public event Action<PermitPush>? PermitAvailable;

    public SiteRuntime(SiteMap map, IEnumerable<IVehicleAdapter> models,
                       IVehicleCommandPort commandPort, IVehicleEventPort eventPort,
                       IClock clock, IKernelStore? store = null, IEvasionScorer? evasionScorer = null,
                       IKernelInputRecorder? inputRecorder = null,   // yzc: 【章节13-编排层】可选输入消息记录器（回放日志）
                       IKernelAuditSink? auditSink = null) {   // shk：可选审计 / 告警外发端口，放在末尾不影响现有构造调用【迁移方案§1.2-阶段0】
        // 有序外发通道最先建：之后任何 Raise 都经它外发告警（2026-12-09 自 Host 抽出为 HostOutbox）
        _host = new HostOutbox(auditSink, p => PermitAvailable?.Invoke(p), ReportHostFault);
        _map = map;
        // shk：多层地图自检：格数必须 = 每层格数 × 层数、层号不重复，否则全局格号换算会错位（宁可不启动）【迁移方案§2.3.10】
        if (map.Cells.Count != map.LayerSize * map.LayerCount)
            throw new ArgumentException($"地图格数 {map.Cells.Count} ≠ 每层 {map.LayerSize} × {map.LayerCount} 层", nameof(map));
        if (map.Layers is { Count: > 0 } ls && ls.Distinct().Count() != ls.Count)
            throw new ArgumentException("地图层号有重复", nameof(map));
        _recorder = inputRecorder;
        _cfg = map.Config ?? new KernelConfig();
        // shk：生产配置要求必须注入持久化实现；漏配时直接拒绝启动，而不是静默退回内存库（重启会丢全部占用）【迁移方案§1.2-阶段0】
        if (store == null && _cfg.RequireStore)
            throw new ArgumentNullException(nameof(store), "KernelConfig.RequireStore=true：生产模式必须注入 IKernelStore，不允许退回内存库");
        _evasionScorer = evasionScorer ?? new DefaultEvasionScorer();   // yzc: 避让模块
        _evasionCfg = map.Evasion ?? new EvasionConfig();
        _keyCells = new HashSet<int>(map.KeyCells ?? Array.Empty<int>());
        _models = models.ToDictionary(m => m.ModelId);
        // yzc: 【章节6.3-Shk-位置事件】§6.3.1 / §5.3 注册校验：既不带序号也不带设备时间的车型判不出位置新旧，拒绝接入
        // yzc: 【章节6.3-Shk-位置事件】E-9：校验规则收进 PositionOrdering.ValidateCapability（另加"声明会话号必须声明序号"），注册与运行时规范化同一份声明
        foreach (var m in _models.Values)
            if (PositionOrdering.ValidateCapability(m.PositionReporting) is string why)
                throw new ArgumentException($"车型 {m.ModelId} {why}，拒绝注册");
        _cmd = commandPort;
        _clock = clock;
        _store = store ?? new InMemoryKernelStore();
        _catalog = new ResourceCatalog(map);   // yzc: 【章节8.1-Shk-资源类型】编码重复等配置错误在这里抛，宁可不启动
        _ledger = new ResourceLedger(_catalog);
        _lanes = _catalog.Lanes;
        _zones = _catalog.Zones;
        _dist = new DistanceCache(_cfg.DistanceCacheSize);
        _origin = clock.UtcNow;

        // yzc: 上行事件只投递进单写者收件箱，适配层线程不直接改内核状态（方案 §2.4；编排层 #18 见 Post）
        _events = eventPort;
        // yzc: 【章节13-编排层】事件对象本身作为输入消息的载荷记录（回放用）
        _onPosition = e => Post(e, () => OnPosition(e));
        _onProgress = e => Post(e, () => OnTaskProgress(e));
        _onOffline = e => Post(e, () => OnOffline(e.RmsId));
        _onOnline = e => Post(e, () => OnOnline(e.RmsId));
        _onFaulted = e => Post(e, () => OnFaulted(e));
        _onTelemetry = e => Post(e, () => OnTelemetry(e));
        _onInvalidated = e => Post(e, () => OnCommandsInvalidated(e));   // yzc: 【章节8.3-Shk-车辆状态机】E-10 R5
        eventPort.PositionChanged += _onPosition;
        eventPort.TaskProgress += _onProgress;
        eventPort.Offline += _onOffline;
        eventPort.Online += _onOnline;
        eventPort.Faulted += _onFaulted;
        eventPort.Telemetry += _onTelemetry;
        eventPort.CommandsInvalidated += _onInvalidated;
        StartLoop();   // yzc: 【章节13-编排层】启动单写者循环（构造期间投递的消息排在队列里，循环启动后依次处理）
    }


    public ISegmentPermitPort PermitPort => this;

    // yzc: 拍号只在内存：由 IClock 换算，不落库（方案 §7.1，T1）
    private int Now => (int)Math.Floor((_clock.UtcNow - _origin).TotalMilliseconds / _map.TickMs);

    private void Raise(AlarmLevel level, AlarmKind kind, int? rmsId, string msg) {
        var a = new Alarm(_clock.UtcNow, level, kind, rmsId, msg);
        _alarms.Add(a);
        if (_alarms.Count > 1000) _alarms.RemoveRange(0, _alarms.Count - 1000);
        EmitAlarm(a);   // shk：同时交给审计外发通道（接了 IKernelAuditSink 才有效），内存缓冲被覆盖也不丢【迁移方案§5-C-14】
    }

    /// <summary>yzc: 编排层 #7：设置 / 撤销普通排队请求并同步落库（业务拿到 Queued=true 即视为请求已接受，重启后要能接着排）。
    /// yzc: 避让规格 §16.2：排队的是新请求时，原请求进展记账一并换成新请求的（同步落库，重启后期限与预算照常）</summary>
    private void SetPending(VehicleRuntime v, PendingRecord? p) {
        WaitStore(SaveVehicleTask(v, VehicleWriteKind.Pending, s => s with { Pending = p }), "SavePendingAsync");   // yzc: 避让规格 §6.4：先落库再改内存，写失败不留半改状态   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】   // shk：线 B 整行快照写，待生效新值经 with 带出【迁移方案§2.3.8】
        // yzc: 【章节12-Shk-策略模块】E-13：新排队顶掉另一个请求的排队 → 旧请求声明"被覆盖"（撤销排队 p = null 的结局由调用方声明）
        if (p != null && v.Pending?.Job.RequestId is string oldRid && oldRid != p.Job.RequestId)
            DeclareEnd(v, oldRid, RequestOutcome.Superseded, null, $"排队被同车新请求 {p.Job.RequestId} 覆盖");
        v.Pending = p;
        // yzc: 活跃路线仍在执行原请求时不换记账（否则原请求的无进展预算 / 期限被新排队请求覆盖）；新请求的记账在它真正提交时由 CommitAndDispatch 新建
        bool activeOwnsProgress = v.Route?.Job?.RequestId is string act && act == v.ReqProgress?.RequestId;
        if (p != null && p.Job.RequestId is string rid && v.ReqProgress?.RequestId != rid && !activeOwnsProgress)
            SetReqProgress(v, NewProgress(v, rid, p.GoalCell));
    }

    /// <summary>yzc: 避让规格 §16.3：新建排队请求——记下请求被接受的 UTC（排队期限从它起算，之后重试 / 改原因都不刷新）</summary>
    private PendingRecord NewPending(int goal, JobContext job, RouteFailReason reason, RoutePurpose purpose = RoutePurpose.BusinessMove) =>
        new(goal, job, reason, AcceptedUtc: _clock.UtcNow, Purpose: purpose);

    /// <summary>yzc: 避让规格 §1.1 批次 A：遥测带载货 / 高度时更新本车固定输入；变化后规划代次加一，基于旧值的规划结果不得提交</summary>
    private void OnTelemetry(VehicleTelemetry e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        v.BatteryPercent = e.BatteryPercent;
        var load = e.Load ?? v.Load;
        var height = e.Height ?? v.Height;
        if (load == v.Load && height == v.Height) return;
        bool loadChanged = load != v.Load;
        // yzc: 载货补全（评审修正）：内存跟随物理事实——车上的货是真实发生的，写库失败也必须按新载货规划 / 签发；
        // yzc: 原来先落库、失败就整条事件被吞掉，内核会一直把载货车当空车。写库失败转落库待对账冻结，由 PersistVehicleAll 重写载货状态
        Exception? saveError = null;
        try { WaitStore(SaveVehicleTask(v, VehicleWriteKind.LoadState, s => s with { Height = height, Load = load }), "SaveLoadStateAsync"); }   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】   // shk：线 B 整行快照写【迁移方案§2.3.8】
        catch (Exception ex) { saveError = ex; }
        v.Load = load; v.Height = height;
        v.Generation++;
        _changeVersion++;   // yzc: 变化后场地版本加一，排队 / 续程请求按新载货重试
        if (saveError != null) {
            // yzc: 【章节10-Shk-指令与任务状态机】E-11：两种冻结独立，转落库待对账不再覆盖"下发结果未知"（原来为此在这里打的特例补丁已删）
            EnterPersistFault(v, null, saveError, "载货状态");
        }
        if (loadChanged) CheckRouteAfterLoadChange(v);
    }

    /// <summary>yzc: 载货补全：本车按当前载货不能进入该格（载货禁入格）。只看载货规则这一项——其余可入性规划时已按动作校验过</summary>
    private bool LoadBlocksCell(VehicleRuntime v, int cell) => v.Load == LoadState.Loaded && _map.Cells[cell].LoadedNoEntry;

    /// <summary>
    /// yzc: 载货补全（评审修正）：载货在路线执行中变化（如业务先派车、载货遥测后到）时，已提交路线是按旧载货规划的，
    /// yzc: 停点表也按旧载货算好。已许可未确认的段收不回来，只能告警；未许可的剩余段若有新载货下不可进入的格，立即从已许可步重规划。
    /// yzc: 重规划没成（预算 / 间隔 / 无路）也不会走进去：许可判据 CheckStep 按当前载货拦截不可进入的步，挂起超时后照常绕行
    /// </summary>
    private void CheckRouteAfterLoadChange(VehicleRuntime v) {
        if (v.Route is not { } r || v.IsClosing) return;
        bool Bad(int s) => LoadBlocksCell(v, r.Poses[s].CellIdx);
        int c = Math.Max(v.ConfirmedStep, 0), g = Math.Max(v.GrantedStep, 0);
        if (Enumerable.Range(c + 1, Math.Max(0, g - c)).FirstOrDefault(Bad) is int sg and > 0)
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"车{v.RmsId} 载货变为 {v.Load}，但已许可的第 {sg} 步（Cell{r.Poses[sg].CellIdx}）载货不可进入，已许可段无法收回，请人工确认");
        // yzc: 剩余未许可段：有载货禁入格，或随路线下发的停点表把现在的载货禁停格标成了合法停点（表按旧载货算），都要重规划（新路线重算停点表）
        bool StaleStop(int s) => s < r.LastStep && r.LegalStops is { } ls && s < ls.Count && ls[s] && !IsLegalStopCore(v, r, s, null);
        bool remainBad = Enumerable.Range(g + 1, Math.Max(0, r.LastStep - g)).Any(s => Bad(s) || StaleStop(s));
        if (!remainBad) return;
        if (!TryReplan(v, Array.Empty<int>(), $"载货变为 {v.Load}，剩余路线含载货不可进入的格"))
            Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"车{v.RmsId} 载货变为 {v.Load} 后剩余路线不合规，暂未重规划成功；许可将在不合规步前停住，挂起超时后再绕行");
    }

    // ==================== 避让规格 §14.2 / §16.2：请求身份与进展 ====================

    /// <summary>yzc: 当前未结束的业务请求身份：活跃路线 → 排队 → 续程 → 进展记账，取第一个非空的</summary>
    private static string? CurrentRequestId(VehicleRuntime v) =>
        v.Route?.Job?.RequestId ?? v.Pending?.Job.RequestId ?? v.Continuation?.Job.RequestId ?? v.ReqProgress?.RequestId;

    /// <summary>yzc: 本车是否在任一槽位（续程 → 排队 → 进展记账 → 活跃路线）持有该请求号；持有时返回该槽位记下的原目标</summary>
    private static (bool Held, int? Goal) HeldRequestGoal(VehicleRuntime v, string rid) {
        if (v.Continuation is { } c && c.Job.RequestId == rid) return (true, c.GoalCell);
        if (v.Pending is { } p && p.Job.RequestId == rid) return (true, p.GoalCell);
        if (v.ReqProgress is { } q && q.RequestId == rid) return (true, q.GoalCell);
        if (v.Route is { } r && r.Job?.RequestId == rid) return (true, r.Poses[r.LastStep].CellIdx);
        return (false, null);
    }

    /// <summary>yzc: 内核生成的请求号：取自存储的持久单调序列（与路线号共用），全历史唯一、可回放；取号失败返回 null</summary>
    private string? NewRequestId(VehicleRuntime v) {
        try { return $"Q{WaitStore(_store.NextRouteSeqAsync(), "NextRouteSeqAsync")}-V{v.RmsId}"; }   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        catch (Exception ex) {
            Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 取请求号失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>yzc: 避让规格 §16.2：车型静态距离（车型松弛动作图上的最少换格数，与占用 / 时间无关），不可达为 DistanceCache.Unreachable</summary>
    private int StaticDistance(VehicleRuntime v, int cell, int goal) => _dist.Get(_map, _map.Layer, v.Model, goal)[cell];

    /// <summary>yzc: 新请求的进展记账：最好距离 = 当前确认位置到原目标的静态距离</summary>
    private RequestProgressRecord NewProgress(VehicleRuntime v, string requestId, int goal) =>
        new(requestId, goal, StaticDistance(v, v.LastConfirmed.CellIdx, goal), 0, null, false);

    /// <summary>yzc: 进展记账写库后改内存（同步）；null = 请求已结束</summary>
    private void SetReqProgress(VehicleRuntime v, RequestProgressRecord? p) {
        WaitStore(SaveVehicleTask(v, VehicleWriteKind.RequestProgress, s => s with { RequestProgress = p }), "SaveRequestProgressAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】   // shk：线 B 整行快照写【迁移方案§2.3.8】
        v.ReqProgress = p;
    }

    // ==================== 入口：注册 / 提交 / 人工 ====================

    public void RegisterVehicle(int rmsId, string modelId, Pose start, double timingMultiplier = 1.0) =>
        Run(() => RegisterVehicleCore(rmsId, modelId, start, timingMultiplier), (rmsId, modelId, start, timingMultiplier));

    /// <summary>yzc: 【章节13-编排层】注册车辆的异步形式（投递进单写者收件箱，不阻塞调用线程）</summary>
    public Task RegisterVehicleAsync(int rmsId, string modelId, Pose start, double timingMultiplier = 1.0) =>
        RunAsync<object?>(() => { RegisterVehicleCore(rmsId, modelId, start, timingMultiplier); return null; }, (rmsId, modelId, start, timingMultiplier),
                          nameof(RegisterVehicle));

    private void RegisterVehicleCore(int rmsId, string modelId, Pose start, double timingMultiplier) {
        if (!_models.TryGetValue(modelId, out var model)) throw new ArgumentException($"未注册的车型 {modelId}");
        // yzc: 新车进入"离线"（定位中、不在线），等适配层第一条 Confirmed 隐式上线并判自洽后才转空闲（方案 §8.3）
        var v = new VehicleRuntime {
            RmsId = rmsId, ModelId = modelId, Model = model, TimingMultiplier = timingMultiplier,
            LastConfirmed = start, ConfirmedAtTick = Now,
        };
        // shk：先落库、后入内存字典——原来先 _vehicles[rmsId] = v 再落库，库写失败（或超时）会留下"内存里有车、库里没有、状态没初始化"的半注册车；
        // shk：现在任一步落库 / 状态初始化抛异常，车都不进字典，注册对调用方整体失败，可原样重试【迁移方案§5-C-9】
        // yzc: v0.7A：车辆登记与初始位姿同步落库，重启时据此重建车辆（方案 §8.9）
        // yzc: 载货补全：注册时内存是空车 / 低位，库里同步写一次，避免同号车上一轮残留的载货记录在重启后被恢复
        // yzc: 编排层 #16：初始位置组（最后确认位姿）同步落库
        // shk：线 B：登记 / 载货 / 初始位置组三次写合并为一次整行快照写（Kind=Register）；状态列先写注册初始写组（定位中、不在线），
        // shk：紧接着 InitLife 的状态写组再带操作身份写一次。同号车上一轮的残留整行被覆盖【迁移方案§2.3.8】
        var initRecord = new VehicleStateRecord(VehicleState.Offline, VehicleLife.Locating, false, VehicleStateCause.Registered, _clock.UtcNow, "注册",
                                                Array.Empty<string>(), _clock.UtcNow);
        WaitStore(SaveVehicleTask(v, VehicleWriteKind.Register, s => s with { StateRecord = initRecord, State = initRecord.State }), "SaveVehicleAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        // yzc: 【章节8.3-Shk-车辆状态机】§8.3.2 初始化：未注册 → 离线（定位中、不在线），等适配层第一条有效确认隐式上线并判自洽
        InitLife(v, VehicleLife.Locating, online: false, VehicleStateCause.Registered, "注册");
        _vehicles[rmsId] = v;   // shk：全部落库与状态初始化成功后才对内核可见【迁移方案§5-C-9】
    }

    /// <summary>
    /// yzc: 提交移动请求。编排层 #7/#12：请求在这里定下完整定序键 OrderKey(优先级, 作业创建时间 ?? 首次提交 UTC, 车号)，
    /// yzc: 之后排队重试、续程、重规划、重启都沿用这个键（不再用提交拍）；新请求排队不改当前活跃作业的键（#10）
    /// </summary>
    public MoveResult SubmitMove(int rmsId, int goalCellIdx, int priority = 0, string? jobId = null, bool dryRun = false, DateTime? jobCreatedUtc = null,
                                 string? requestId = null, long? claimVersion = null) {   // shk：线 B 补 claimVersion【迁移方案§2.3.8】
        GuardWrite(nameof(SubmitMove));   // yzc: 【章节13-编排层】同步重入 / 已关闭在调用线程上直接拒绝（异常类型与原门锁版一致）
        return SubmitMoveAsync(rmsId, goalCellIdx, priority, jobId, dryRun, jobCreatedUtc, requestId, claimVersion).GetAwaiter().GetResult();
    }

    /// <summary>
    /// yzc: 【章节13-编排层】提交移动的三段式链路：
    /// yzc: ① 进收件箱：入口校验、定序键 / 请求号、构造规划依据（不可变快照 PlanningView + PlanBasis）与路线号；作业中的车进入"规划在途"（新增许可 Defer）；
    /// yzc: ② 不进收件箱：线程池对不可变快照算路（多台车的提交可并行规划）；
    /// yzc: ③ 规划结果作为"规划结果提交"消息进收件箱：提交校验（PlanBasis 代次 / 旧路线号 / 起点步 + 当前完整投影复查）→ 软预约 → 落库 → 下发；
    /// yzc:    校验不符或入口前提已变 → 丢弃草稿，在循环内从现状重走一遍（依据必然最新，最多一次）。
    /// </summary>
    public async Task<MoveResult> SubmitMoveAsync(int rmsId, int goalCellIdx, int priority = 0, string? jobId = null, bool dryRun = false,
                                                  DateTime? jobCreatedUtc = null, string? requestId = null, long? claimVersion = null) {   // shk：线 B 补 claimVersion【迁移方案§2.3.8】
        GuardWrite(nameof(SubmitMove));
        var args = new SubmitMoveRequest(rmsId, goalCellIdx, priority, jobId, dryRun, jobCreatedUtc, requestId, claimVersion);
        var (stage, p1) = await Enqueue(KernelMessageKind.Write, nameof(SubmitMove), args, () => SubmitBegin(args, null)).ConfigureAwait(false);
        Publish(p1);
        if (stage.Final is MoveResult done) return done;
        var draft = stage.Draft!;
        var planned = await Task.Run(() => PlanDetached(draft)).ConfigureAwait(false);
        var (res, p2) = await Enqueue(KernelMessageKind.PlanCommit, "PlanResult", planned, () => SubmitFinish(draft, planned, allowRetry: true))
                              .ConfigureAwait(false);
        Publish(p2);
        return res;
    }

    // yzc: 【章节13-编排层】三段式链路的中间结果：Final = 第①段就有结论（拒绝 / 幂等 / 排队）；Draft = 待规划的草稿
    private sealed record SubmitStage(MoveResult? Final, SubmitDraft? Draft) {
        public static implicit operator SubmitStage(MoveResult r) => new(r, null);   // yzc: 第①段里原有的各处 return MoveResult 直接成为结论
    }
    // yzc: 草稿只带不可变输入（车型适配器、时长倍率、规划依据快照、路线号），线程池规划不读任何可变内核状态
    private sealed record SubmitDraft(SubmitMoveRequest Args, VehicleRuntime V, JobContext Job, string? ReqId, PlanBasis Basis, string RouteId,
                                      IVehicleAdapter Model, double TimingMultiplier);
    // yzc: 规划结果（"规划结果提交"消息的载荷，回放时按它重放即可，不必重新算路）；PlannerError = 规划器自检失败 / 异常的说明
    private sealed record PlannedRoute(Route Route, string? PlannerError);

    /// <summary>yzc: 【章节13-编排层】第①段（循环线程）：原 SubmitMove 的入口校验与排队逻辑，末尾改为产出规划草稿。fixedJob = 重走时沿用原定序键</summary>
    private SubmitStage SubmitBegin(SubmitMoveRequest a, JobContext? fixedJob) {
        int rmsId = a.RmsId, goalCellIdx = a.GoalCellIdx;
        bool dryRun = a.DryRun;
        string? requestId = a.RequestId;
        if (!_vehicles.TryGetValue(rmsId, out var v)) return new MoveResult(false, null, RouteFailReason.None, "车辆未注册");
        // yzc: 避让规格 §14.2 / §18.2 #13：同号重复提交幂等——不重新规划、不刷新提交时间；同号改目标拒绝（业务改段必须用新请求号）
        if (requestId != null && !dryRun) {
            if (requestId == v.LastCompletedRequestId)
                return new MoveResult(true, null, RouteFailReason.None, $"请求 {requestId} 已完成（重复提交，幂等）", RequestId: requestId, Outcome: CommitOutcome.Committed);
            // yzc: 【章节12-Shk-策略模块】E-13 墓碑：已结束（非完成）的请求同号再提交 → 确定拒绝、无副作用（原来请求挂在记账上被当成"处理中"，不规划也不报错）
            if (requestId == v.LastEndedRequestId && v.LastEndedOutcome is RequestOutcome ended && ended != RequestOutcome.Completed)
                return new MoveResult(false, null, RouteFailReason.None, $"请求 {requestId} 已结束（{ended}），重新派车请用新请求号", RequestId: requestId,
                                      Outcome: CommitOutcome.NotCommitted);
            // yzc: 幂等改为“任一槽位持有该请求号”：活跃路线是请求 A、排队的是请求 B 时，B 重复提交也要幂等（原来只认 CurrentRequestId，
            // yzc: B 会重新 SetPending 刷新接受时间 = 排队期限被延长）；原目标、是否排队都按匹配到的那个槽位取
            if (HeldRequestGoal(v, requestId) is (true, var g0)) {
                if (g0 is int g && g != goalCellIdx)
                    return new MoveResult(false, null, RouteFailReason.None, $"请求 {requestId} 的原目标是 Cell{g}，同一请求号不能改目标", RequestId: requestId);
                bool queued = v.Pending?.Job.RequestId == requestId;
                return new MoveResult(!queued, queued ? null : v.Route?.RouteId, RouteFailReason.None, $"请求 {requestId} 已在处理中（重复提交，幂等）",
                                      Queued: queued, Outcome: CommitOutcome.Committed, RequestId: requestId);
            }
        }
        if (v.State is not (VehicleState.Idle or VehicleState.Working))
            return new MoveResult(false, null, RouteFailReason.None, $"车处于 {v.State}，不能派任务");
        if (v.CancelRequested)
            return new MoveResult(false, null, RouteFailReason.None, "正在取消当前路线");
        // yzc: 避让模块（方案 §9.2、§13）：临时退让续程中，业务再次提交不覆盖也不撤销续程请求；要改派须先显式取消原作业（CancelRoute）
        if (v.Continuation is { } cont && !dryRun)
            return new MoveResult(false, null, RouteFailReason.None,
                $"车{rmsId} 在临时退让续程中（原终点 Cell{cont.GoalCell}），不接受新提交；如需改派请先取消原作业");
        // yzc: 避让规格 §14.2：请求身份在这里定下（业务没给就由内核从持久序列取号），之后排队 / 重规划 / 临时退让 / 续程 / 重启都沿用
        string? reqId = requestId;
        if (!dryRun && reqId == null && (reqId = NewRequestId(v)) == null)
            return new MoveResult(false, null, RouteFailReason.None, "请求号序列不可用（存储异常），本次不受理");
        var job = fixedJob ?? new JobContext(a.JobId, new OrderKey(a.Priority, a.JobCreatedUtc ?? _clock.UtcNow, rmsId), RequestId: reqId, ClaimVersion: a.ClaimVersion);   // yzc: 【章节13】重走时沿用原定序键   // shk：认领版本随作业上下文【迁移方案§2.3.8】
        // yzc: v0.7A：场地恢复中不规划（软预约还没重建，别的车的计划不可见），请求排队，恢复完成后按统一优先序重试（§8.9）
        if (_runState == SiteRunState.Recovering) {
            if (dryRun) return new MoveResult(false, null, RouteFailReason.None, "场地恢复中，暂不试算");
            SetPending(v, NewPending(goalCellIdx, job, RouteFailReason.None));
            return new MoveResult(false, null, RouteFailReason.None, "场地恢复中，已排队，恢复完成后自动重试", Queued: true, RequestId: reqId);
        }
        // yzc: 编排层 #3/#15/#14a：新增许可冻结（下发结果未知 / 落库待对账）或收尾中（等停稳证据）时不能提交新路线，请求排队，
        // yzc: 冻结解除 / 路线结束后（场地变化版本号加一）按统一优先序自动重试
        if (CommitBlockedReason(v) is string blocked) {
            if (dryRun) return new MoveResult(false, null, RouteFailReason.None, blocked);
            SetPending(v, NewPending(goalCellIdx, job, RouteFailReason.None));
            return new MoveResult(false, null, RouteFailReason.None, blocked + "，已排队，解除后自动重试", Queued: true, RequestId: reqId);
        }
        if (!CanReplace(v)) {
            if (dryRun) return new MoveResult(false, null, RouteFailReason.None, "上一次覆盖式重发还没走完旧的已许可段");
            SetPending(v, NewPending(goalCellIdx, job, RouteFailReason.None));
            return new MoveResult(false, null, RouteFailReason.None, "上一次覆盖式重发还没走完旧的已许可段，已排队，走完后自动重试", Queued: true, RequestId: reqId);
        }
        // yzc: 【章节13-编排层】构造规划依据（不可变快照）与路线号；非试算时该车进入"规划在途"——规划结果提交（或失败）之前不给它签发新许可，
        // yzc: 其许可请求进待重评估（§8.9 Defer 条件 1），第③段处理完即解除
        var basis = MakePlanBasis(v, null);
        if (NewRouteId(v) is not string routeId)
            return new MoveResult(false, null, RouteFailReason.None, "路线号序列不可用（存储异常），本次不规划", RequestId: reqId);
        if (!dryRun) v.PlanningInFlightCount++;   // shk：规划在途计数加一（与 SubmitFinish 成对）【迁移方案§5-C-11】
        return new SubmitStage(null, new SubmitDraft(a with { RequestId = reqId }, v, job, reqId, basis, routeId, v.Model, v.TimingMultiplier));
    }

    /// <summary>yzc: 【章节13-编排层】第②段（线程池）：只读草稿里的不可变输入算路；任何异常都折成失败结果，保证第③段消息一定会发</summary>
    private PlannedRoute PlanDetached(SubmitDraft d) {
        var b = d.Basis;
        try {
            return new PlannedRoute(_planner.Plan(_map, d.Model, d.TimingMultiplier, b.Start, b.StartTick, b.Height, b.Load,
                                                  d.Args.GoalCellIdx, b.View, _cfg, _dist, d.RouteId), null);
        } catch (Exception ex) {
            return new PlannedRoute(FailedRoute(d.RouteId), ex.Message);
        }
    }

    /// <summary>
    /// yzc: 【章节13-编排层】第③段（循环线程，"规划结果提交"消息）：解除规划在途 → 校验 → 提交 / 排队（原 SubmitMove 后半段语义不变）。
    /// yzc: 提交校验不符（规划依据过期 / 当前投影冲突）或两段之间入口前提已变 → 丢弃草稿，从现状同步重走一遍（allowRetry=false，最多一次）
    /// </summary>
    private MoveResult SubmitFinish(SubmitDraft d, PlannedRoute planned, bool allowRetry) {
        var a = d.Args; var v = d.V;
        if (!a.DryRun) v.PlanningInFlightCount = Math.Max(0, v.PlanningInFlightCount - 1);   // shk：规划在途计数减一，不会清掉同车另一次在途【迁移方案§5-C-11】
        // yzc: 两段之间车被重置 / 重新注册（已不是同一个运行时对象）→ 规划结果作废
        if (!_vehicles.TryGetValue(a.RmsId, out var cur) || !ReferenceEquals(cur, v))
            return new MoveResult(false, null, RouteFailReason.None, "车辆在规划期间已重置或重新注册，丢弃规划结果", RequestId: d.ReqId);
        // yzc: 编排层：规划器自检失败是程序缺陷——告警并按"搜索截断"处理（可重试，不当作可证不可达）
        if (planned.PlannerError is string err)
            Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 规划器自检失败，丢弃本次规划结果：{err}");
        var route = planned.Route with { Job = d.Job };
        MoveResult res;
        if (!route.Success) res = new MoveResult(false, null, route.FailReason, $"规划失败：{route.FailReason}");
        else if (a.DryRun)
            return new MoveResult(true, null, RouteFailReason.None, $"试算成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s（未提交）", RequestId: d.ReqId);
        else if (SubmitPreconditionBroken(v) is string broken) {
            if (allowRetry) return SubmitSync(a, d.Job);
            res = new MoveResult(false, null, RouteFailReason.None, broken);
        } else {
            // yzc: 避让规格 §16.4：新请求覆盖该车之前排队的请求——不再先单独清排队，而是随新路线的原子写组一起清（Pending = null）
            res = CommitAndDispatch(v, route, d.Basis, new CommitIntent(RoutePurpose.BusinessMove, v.Continuation, null, "派车"));
            if (res.Outcome == CommitOutcome.ConflictNoSideEffect && allowRetry) return SubmitSync(a, d.Job);   // yzc: §13 提交校验不符 → 从现状重算
        }
        // yzc: 编排层 #19 防抖②：作业车规划失败 / 提交被拒后立即重评估许可（规划在途冻结的是新增许可，不能让它等到下一拍）
        if (!res.Accepted && v.Route != null) Reevaluate();
        res = res with { RequestId = d.ReqId };
        // yzc: 规划失败按 §13 排队：只排"条件会变化"的失败（终点暂时被占、搜索 / 时域截断、被冻结车或停着的车挡住）；
        // yzc: 可证不可达（NoPath，#32）重试也没用，直接返回
        if (!a.DryRun && !res.Accepted && res.FailReason != RouteFailReason.NoPath && res.FailReason != RouteFailReason.None) {
            SetPending(v, NewPending(a.GoalCellIdx, d.Job, res.FailReason));
            return res with { Queued = true, Message = res.Message + "，已排队，条件变化后自动重试" };
        }
        return res;
    }

    /// <summary>yzc: 【章节13-编排层】从现状同步重走一遍（循环线程内：入口校验 → 规划 → 提交），依据必然是最新的；沿用原请求号与定序键</summary>
    private MoveResult SubmitSync(SubmitMoveRequest a, JobContext job) {
        var st = SubmitBegin(a, job);
        if (st.Final is MoveResult done) return done;
        return SubmitFinish(st.Draft!, PlanDetached(st.Draft!), allowRetry: false);
    }

    /// <summary>yzc: 【章节13-编排层】第①段放行之后、第③段提交之前可能被其他消息改掉的入口前提（null = 仍成立）</summary>
    private string? SubmitPreconditionBroken(VehicleRuntime v) {
        if (v.State is not (VehicleState.Idle or VehicleState.Working)) return $"车处于 {v.State}，不能派任务";
        if (v.CancelRequested) return "正在取消当前路线";
        if (v.Continuation != null) return "车在临时退让续程中";
        if (_runState == SiteRunState.Recovering) return "场地恢复中";
        if (CommitBlockedReason(v) is string blocked) return blocked;
        if (!CanReplace(v)) return "上一次覆盖式重发还没走完旧的已许可段";
        return null;
    }

    /// <summary>yzc: 规划失败的空路线（规划器自检失败 / 异常时按"搜索截断"处理，可重试）</summary>
    private static Route FailedRoute(string routeId) =>
        new(routeId, Array.Empty<Pose>(), Array.Empty<MoveAction?>(), Array.Empty<CellWindow>(), Array.Empty<ResourceNeed>(),
            0, 0, false, RouteFailReason.SearchLimitExceeded);

    /// <summary>
    /// yzc: 能否覆盖当前 Route：没有残余占用，或者有残余但新 Route 还没许可过第 0 步之后的格。
    /// yzc: 后一种情况直接替换当前 Route、保留原残余，不会出现"残余套残余"（修复残余段车无法当牺牲车的问题）。
    /// </summary>
    private static bool CanReplace(VehicleRuntime v) => v.Residual == null || v.GrantedStep == v.ConfirmedStep;

    /// <summary>
    /// yzc: 避让规格 §16.4：一次提交的意图——路线用途，以及提交后该车续程 / 排队请求的完整新值（不是增量：保持原样就把当前值传进来）。
    /// yzc: FinalStop = 最终临时停靠检查（§16.1 第三关），提交前按最新状态再查一次；Label 只用于日志
    /// </summary>
    private sealed record CommitIntent(RoutePurpose Purpose, ContinuationRecord? Continuation, PendingRecord? Pending, string Label,
                                       Func<Route, string?>? FinalStop = null);

    /// <summary>yzc: 沿用当前路线用途、续程与排队不变的提交意图（重规划 / 晚点重排 / 死锁解除用）</summary>
    private static CommitIntent KeepIntent(VehicleRuntime v, string label) =>
        new(v.Route?.Purpose ?? RoutePurpose.BusinessMove, v.Continuation, v.Pending, label);

    /// <summary>
    /// yzc: 规划 → 提交软预约 → 落库 Route → 下发（方案 §13）。失败只丢规划结果，不碰任何执行期占用（业务评审 A3）。
    /// yzc: 作业中的车从 GrantedStep 起重规划（已许可不可撤回，业务评审 A4），旧 Route 已许可未走完的部分转为残余占用。
    /// yzc: 编排层 #3/#15：落库与下发拆成两个阶段，失败语义不同（见 CommitAndDispatch）。
    /// yzc: 避让规格 §16.4：intent 给出路线用途与提交后续程 / 排队的新值，随原子写组一起落库
    /// </summary>
    private MoveResult PlanAndDispatch(VehicleRuntime v, int goalCell, JobContext job, bool dryRun, IEnumerable<int>? obstacles, bool isReplan,
                                       IReadOnlySet<int>? excludeSoft = null, CommitIntent? intent = null) {
        // yzc: 编排层：冻结 / 收尾中的车不提交新路线（排队、重规划、晚点重排、死锁解除各入口统一在这里兜住）
        if (!dryRun && CommitBlockedReason(v) is string blocked) return new MoveResult(false, null, RouteFailReason.None, blocked);
        var basis = MakePlanBasis(v, obstacles, excludeSoft);
        if (NewRouteId(v) is not string routeId)
            return new MoveResult(false, null, RouteFailReason.None, "路线号序列不可用（存储异常），本次不规划");
        var route = PlanRoute(v, basis, goalCell, routeId) with { Job = job };
        MoveResult res;
        if (!route.Success) res = new MoveResult(false, null, route.FailReason, $"规划失败：{route.FailReason}");
        else if (dryRun) return new MoveResult(true, null, RouteFailReason.None, $"试算成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s（未提交）");
        else res = CommitAndDispatch(v, route, basis, intent ?? KeepIntent(v, isReplan ? "重规划" : "派车"));
        // yzc: 编排层 #19 防抖②：作业车规划失败 / 提交被拒后立即重评估许可（规划期间冻结的是新增许可，不能让它等到下一拍）
        if (!res.Accepted && v.Route != null) Reevaluate();
        return res;
    }

    /// <summary>
    /// yzc: 编排层 #17：从存储的持久序列取下一个路线号，格式 "R{序号}-V{车号}"（与 v0.7A 相同）。
    /// yzc: 序列全历史单调，进程重启、库里路线删净都不会复用旧号，迟到的旧路线事件不会被当成新路线的输入。取号失败返回 null（不规划）
    /// </summary>
    private string? NewRouteId(VehicleRuntime v) {
        try { return $"R{WaitStore(_store.NextRouteSeqAsync(), "NextRouteSeqAsync")}-V{v.RmsId}"; }   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        catch (Exception ex) {
            Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 取路线号失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// yzc: 编排层：此刻不能给该车提交新路线的原因（null = 可以提交）。
    /// yzc: ① 新增许可冻结（#3 下发结果未知 / #15 落库待对账）；② 收尾中（#14a 路线已失败 / 取消，还没有有效停稳证据）
    /// </summary>
    private static string? CommitBlockedReason(VehicleRuntime v) {
        if (v.Freeze is { } f) return f == StoreFreeze.DispatchUnknown ? "上一条路线下发结果未知，正在按同一路线号重发" : "落库状态待对账，新增许可已冻结";
        if (v.IsClosing) return "当前路线收尾中，等待停稳证据";
        return null;
    }

    /// <summary>
    /// yzc: 一次规划的依据（避让模块：同一次避让的多个候选共用一份，§11.3 搜索起点始终是本车第 已许可步 步）。
    /// yzc: 编排层 #4：除起点、起点拍与规划视图外，还记下本车代次、旧路线号、起点步（G）、高度 / 载货，以及构造视图用的障碍与牺牲车豁免——
    /// yzc: 提交时任一不符即丢弃重算，并用同样的障碍 / 豁免重建"当前完整投影"复查跨车冲突（同步持锁不能代替这一复查）
    /// </summary>
    // yzc: 避让规格 §18.2 #5：BuiltAtTick = 构造规划依据的拍；提交时拍已变即视为过期（起点拍与窗口按当时计算，不能跨拍复用）
    private sealed record PlanBasis(Pose Start, int StartTick, PlanningView View, long Generation, string? OldRouteId, int StartStep,
                                    HeightState Height, LoadState Load,
                                    IReadOnlyCollection<int>? Obstacles, IReadOnlySet<int>? ExcludeSoft, int BuiltAtTick);

    private PlanBasis MakePlanBasis(VehicleRuntime v, IEnumerable<int>? obstacles, IReadOnlySet<int>? excludeSoft = null) {
        int now = Now;
        UpdateDelays(now);   // yzc: 编排层 #23：规划前先刷新各车顺延量（不等到下一拍），投影按当前实际进度
        Pose start; int startTick;
        if (v.Route == null) { start = v.LastConfirmed; startTick = now; }
        else {
            var r = v.Route;
            start = r.Poses[v.GrantedStep];
            // yzc: 预计走到 GrantedStep 的拍 = 当前拍 + 计划里从已确认步到已许可步的时长
            startTick = now + Math.Max(0, VehicleRuntime.PlannedArrival(r, v.GrantedStep) - VehicleRuntime.PlannedArrival(r, v.ConfirmedStep));
        }
        var obs = obstacles as IReadOnlyCollection<int> ?? obstacles?.ToList();
        var view = new PlanningView(_vehicles, _table, _ledger, _cfg, _map.Layer, now, v.RmsId, obs, excludeSoft, start.CellIdx);
        return new PlanBasis(start, startTick, view, v.Generation, v.Route?.RouteId, v.Route != null ? v.GrantedStep : -1,
                             v.Height, v.Load, obs, excludeSoft, now);
    }

    private Route PlanRoute(VehicleRuntime v, PlanBasis basis, int goalCell, string routeId, TravelAxis? goalAxis = null) {
        // yzc: 段许可更新 §8.9 开发规格 Defer 条件 1：规划在途期间该车的许可请求一律 Defer。
        // yzc: 【章节13-编排层】这里是循环线程内的同步规划（死锁解除 / 挂起超时 / 排队重试 / 避让等决策链需要当场拿结果），外部观察不到在途；
        // yzc: 业务提交的线程池规划在 SubmitBegin / SubmitFinish 之间真实置位（见 SubmitMoveAsync）
        v.PlanningInFlightCount++;   // shk：循环内同步规划同样计数【迁移方案§5-C-11】
        // yzc: 编排层 #28：本次搜索固定使用规划依据里的高度 / 载货（不再硬编码 Low / Empty）
        try { return _planner.Plan(_map, v.Model, v.TimingMultiplier, basis.Start, basis.StartTick, basis.Height, basis.Load,
                                   goalCell, basis.View, _cfg, _dist, routeId, goalAxis); }   // yzc: 避让规格 §16.1：临时退让传目标轴
        catch (PlannerInvariantException ex) {
            // yzc: 编排层：规划器自检失败是程序缺陷——告警并按"搜索截断"处理（可重试，不当作可证不可达），不让异常冲出写入口
            Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 规划器自检失败，丢弃本次规划结果：{ex.Message}");
            return FailedRoute(routeId);
        }
        finally { v.PlanningInFlightCount = Math.Max(0, v.PlanningInFlightCount - 1); }   // shk：与上面的加一成对【迁移方案§5-C-11】
    }

    /// <summary>
    /// yzc: 编排层 #4：提交校验。① 规划依据：本车代次、旧路线号、起点步（G）、高度 / 载货与规划时一致（任一不符 = 基于过期状态的结果，丢弃重算）；
    /// yzc: ② 用同样的障碍 / 牺牲车豁免重建"当前完整投影"，新路线每一步窗口（含第 0 步脚下格）都必须空闲——软预约（含顺延、跟车间隔）、
    /// yzc: 执行占用含车尾、收尾 / 冻结永久占用、残余、隔离都在里面。返回拒绝原因，null = 通过。只判不写，通过后才 Commit
    /// </summary>
    private string? CheckCommit(VehicleRuntime v, Route route, PlanBasis basis, int now) {
        if (v.Generation != basis.Generation || v.Route?.RouteId != basis.OldRouteId
            || (v.Route != null && v.GrantedStep != basis.StartStep) || v.Height != basis.Height || v.Load != basis.Load)
            return "规划依据已过期（车辆状态 / 路线 / 已许可步 / 高度载货有变化），丢弃重算";
        if (now != basis.BuiltAtTick)   // yzc: 避让规格 §18.2 #5：起点拍与窗口按构造时的拍算，拍变了必须重规划，不能平移
            return $"规划依据构造于第 {basis.BuiltAtTick} 拍，当前已是第 {now} 拍，丢弃重算";
        var current = new PlanningView(_vehicles, _table, _ledger, _cfg, _map.Layer, now, v.RmsId, basis.Obstacles, basis.ExcludeSoft, route.Poses[0].CellIdx);
        bool atStart = true;   // yzc: 【章节9.2】§7.3 "TryCommit 用同一豁免"：首次离开起点格之前的各步按起点豁免口径复查（只对牺牲车生效）
        for (int s = 0; s < route.Reservations.Count; s++) {
            var w = route.Reservations[s];
            atStart &= w.CellIdx == route.Poses[0].CellIdx;
            bool free = atStart ? current.IsFreeFromStart(w.CellIdx, w.FromTick, w.ToTick, out _) : current.IsFree(w.CellIdx, w.FromTick, w.ToTick, out _);
            if (!free)
                return $"提交复查：第 {s} 步 Cell{w.CellIdx} [{w.FromTick},{(w.ToTick == Tick.Forever ? "∞" : w.ToTick.ToString())}) 与当前占用投影冲突，丢弃草稿";
        }
        return null;
    }

    /// <summary>
    /// yzc: 提交软预约 → 原子写组落库 → 下发（原 PlanAndDispatch 后半段，避让模块拆出来供临时退让复用）。
    /// yzc: 避让规格 §16.4：新 Route（用途 / 请求 / 续程身份 / 提交版本）、G=0、旧路线删除、续程 / 排队 / 请求进展新值、位置组、状态、待发命令
    /// yzc: 是一个原子写组；写组成功后内存才算提交，之后才允许外部发送。写组抛异常 = 提交结果不明：按提交版本向存储核对——
    /// yzc: 已写成则照常继续；确认没写成则内存回滚（库里本来就是旧状态，不需要补偿写）；核对不了则回滚内存并进 PersistFault 对账。
    /// yzc: 避让规格 §16.5：返回 Outcome 分型，调用方只有在"确定无副作用"时才能换候选
    /// </summary>
    private MoveResult CommitAndDispatch(VehicleRuntime v, Route route, PlanBasis basis, CommitIntent intent) {
        int now = Now;
        // yzc: 编排层 #4：提交前复查规划依据与当前完整投影，失败丢草稿，不碰任何车辆状态与执行期占用
        if (CheckCommit(v, route, basis, now) is string reject)
            return new MoveResult(false, null, RouteFailReason.None, reject, Outcome: CommitOutcome.ConflictNoSideEffect);
        // yzc: 避让规格 §16.1 第三关：最终临时停靠按最新状态再查一次（无末步豁免）
        if (intent.FinalStop?.Invoke(route) is string stopReject)
            return new MoveResult(false, null, RouteFailReason.None, $"最终停靠检查不通过：{stopReject}", Outcome: CommitOutcome.ConflictNoSideEffect);

        long version = v.CommitVersion + 1;
        // yzc: 避让规格 §6.1 / §16.4：临时退让路线绑定续程链身份；续程记录的当前临时路线号随新路线原子更新（嵌套退让 / 普通重规划临时路线都一样）
        var cont = intent.Continuation;
        if (intent.Purpose == RoutePurpose.TemporaryEvasion && cont != null)
            cont = cont with { TempRouteId = route.RouteId, ContinuationId = cont.ContinuationId ?? $"C-{route.RouteId}", EligibleSinceUtc = null };
        // yzc: 段许可更新 §8.9 合法停点表：按内核同一套规则（禁停格 + 车尾 Entry）算好，随路线下发，适配层选段尾直接查表，与内核签发一致
        // yzc: 段许可更新（评审第 7 条）：放到试算返回之后，只试算不提交时不算
        route = route with {
            LegalStops = ComputeLegalStops(v, route),
            Purpose = intent.Purpose, CommitVersion = version,
            ContinuationId = intent.Purpose == RoutePurpose.TemporaryEvasion ? cont?.ContinuationId : null,
            // shk：线 B：每步动作占格快照与合法停点表同处算好随路线携带（落 route_step.footprint_json，v0.4 §3.3），运行期不读【迁移方案§2.3.8】
            Footprints = Enumerable.Range(0, route.Poses.Count).Select(s => (IReadOnlyList<int>)v.FootprintOf(route, s)).ToList(),
        };
        // yzc: 避让规格 §16.2：请求进展沿用同一请求号的记账（临时退让 / 续程 / 重规划不新建基准），新请求才新建
        string? reqId = route.Job?.RequestId;
        var progress = reqId == null ? v.ReqProgress
                     : v.ReqProgress?.RequestId == reqId ? v.ReqProgress
                     : NewProgress(v, reqId, intent.Purpose == RoutePurpose.TemporaryEvasion && cont != null ? cont.GoalCell : route.Poses[route.LastStep].CellIdx);
        var command = new DispatchCommandRecord($"CMD-{route.RouteId}", route.RouteId, version, DispatchStatus.Prepared);

        // yzc: 编排层 #15：提交前的快照，只用于写组失败时恢复内存（此时还没下发）
        var snap = (Route: v.Route, C: v.ConfirmedStep, G: v.GrantedStep, Residual: v.Residual,
                    ResC: v.Residual?.Confirmed ?? 0, RState: v.RouteState, RTick: v.RouteStateSinceTick,   // yzc: 【章节10-Shk-指令与任务状态机】整条路线状态记录一并快照
                    Hold: v.HoldBlocker, HoldSince: v.HoldSinceTick, GrantTick: v.LastGrantTick, Delay: v.DelayTicks,
                    // yzc: 段许可更新 §8.9 开发规格：待重评估与下发确认状态一并快照，回滚时恢复
                    Pend: v.PendingReeval, PendSince: v.PendingSinceTick, PendCause: v.PendingCause, PendAlarm: v.PendingAlarmTick,
                    Unconfirmed: v.DispatchUnconfirmed,
                    Cont: v.Continuation,          // yzc: 避让模块：续程请求一并快照
                    Pending: v.Pending, Progress: v.ReqProgress, Command: v.Command,   // yzc: 避让规格 §16.4：写组内的其余字段
                    Completed: v.CompletedReported, // yzc: 编排层 #14c：旧路线的"待终点确认"记账一并快照
                    Exempt: v.YieldExempt);        // yzc: 编排层 #25：牺牲车豁免一并快照
        string? oldRouteId = v.Route?.RouteId;
        string label = intent.Label;

        // yzc: 【章节8.3-Shk-车辆状态机】不再写"作业中"：可调度的车有了路线即作业中（§8.3.1 派生）。前提由 SubmitMove 等入口保证，
        // yzc: 这里在任何改动之前做不变量校验（冻结车不能被提交路线；开发阶段直接抛异常暴露调用方缺陷）
        if (v.Life != VehicleLife.Schedulable || !v.Online)
            throw new InvalidOperationException($"车{v.RmsId} 处于 {v.State}（生命周期 {v.Life}，在线 {v.Online}），不能提交路线");

        // yzc: 复查已通过：整条路线的软预约一次写入（全成或全败，§7.3）；窗口带作业定序键副本（W2）
        // yzc: 【章节12-Shk-策略模块】E-13：本次提交之后不再留在执行槽里的其他请求 = 被同车新请求覆盖（仍在槽里的声明随操作收尾丢弃；写组回滚时同样丢弃）
        foreach (var heldRid in SlotRequestIds(v).Where(x => x != reqId).ToList())
            DeclareEnd(v, heldRid, RequestOutcome.Superseded, v.Route?.Job?.RequestId == heldRid ? v.Route.RouteId : null, $"被同车新请求 {reqId ?? "（无请求号）"} 覆盖（{label}）");
        _table.Commit(v.RmsId, route);

        // ---------- yzc: 内存草稿：换路线（旧路线已许可未走完的部分转残余）、状态、续程 / 排队 / 进展 / 待发命令 ----------
        if (v.Route != null) ReplaceRoute(v, route);
        else { v.Route = route; v.ConfirmedStep = 0; v.GrantedStep = 0; }
        v.ApplyRouteState(NewRouteState(route), now);   // yzc: 【章节10-Shk-指令与任务状态机】新路线初始化为已规划：内存草稿，随下面写组的位置组原子落库
        v.CompletedReported = false;   // yzc: 编排层 #14c：新路线重新等 Completed
        v.Generation++;                // yzc: 编排层 #4：换了路线
        // yzc: 编排层 #25：死锁环的牺牲车——豁免绑定这条新路线（失败则随快照恢复，不留豁免）
        v.YieldExempt = basis.ExcludeSoft is { Count: > 0 } exSoft ? (route.RouteId, exSoft) : null;
        SetHold(v, null);   // yzc: 段许可更新（评审第 8 条）：挂起记录只经 SetHold 写
        v.HoldSinceTick = now; v.LastGrantTick = now; v.DelayTicks = 0;
        ClearPendingReeval(v);   // yzc: 段许可更新 §8.9 开发规格：换了新路线，旧的待重评估记账作废
        v.Continuation = cont; v.Pending = intent.Pending; v.ReqProgress = progress; v.Command = command;
        // shk：线 B：写组改为携带整行快照（内存草稿已是提交后的完整新值；提交版本在写成后才记入内存，快照里显式带上本次版本）【迁移方案§2.3.8】
        var commitOp = NewOp("RouteCommit", v.RmsId, route.Job?.RequestId);   // shk：写组带操作身份，存储同事务写回执【v0.4 §3.7】
        var group = new RouteCommitGroup(BuildSnapshot(v) with { CommitVersion = version, LastOperationId = commitOp.OperationId }, oldRouteId,
                                         commitOp);   // yzc: 【章节8.3-Shk-车辆状态机】写组不再带车辆状态

        // ---------- yzc: 避让规格 §16.4 阶段一：原子写组（尚未下发） ----------
        Exception? writeError = null;
        try { WaitStore(_store.CommitRouteGroupAsync(group), "CommitRouteGroupAsync"); }   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        catch (Exception ex) { writeError = ex; }
        bool committed = writeError == null;
        if (!committed) {
            // yzc: 提交结果不明：按提交版本核对（§16.4 失败界限）——写成了就照常继续，确定没写成就回滚内存，核对不了也回滚内存并冻结对账
            try {
                // shk：先按操作号查回执（v0.4 kernel_operation），查不到再按提交版本核对；任一证明已写成即按已提交继续【v0.4 §10.2-5】
                committed = WaitStore(_store.GetOperationAsync(group.Op!.OperationId), "GetOperationAsync") is not null
                            || WaitStore(_store.GetCommitVersionAsync(v.RmsId), "GetCommitVersionAsync") >= version;
            }   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            catch (Exception ex2) {
                RollbackCommit(v, route, snap.Route, snap.C, snap.G, snap.Residual, snap.ResC, snap.RState, snap.RTick, snap.Hold, snap.HoldSince,
                               snap.GrantTick, snap.Delay, snap.Pend, snap.PendSince, snap.PendCause, snap.PendAlarm, snap.Unconfirmed,
                               snap.Cont, snap.Pending, snap.Progress, snap.Command, snap.Completed, snap.Exempt);
                // yzc: 提交结果不明：库里可能已写成 version，烧掉这个号，下次从 version+1 起编；
                // yzc: 否则复用同号时真实库会拒绝，或再次核对时把这次残留的写组当成下次已提交
                v.CommitVersion = version;
                EnterPersistFault(v, route.RouteId, ex2);
                Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                      $"车{v.RmsId} 新路线 {route.RouteId} 写组失败且核对不了提交版本（尚未下发），内存已恢复原状态，转对账：{writeError!.Message}");
                return new MoveResult(false, null, RouteFailReason.None, $"落库失败，提交结果待对账：{writeError.Message}", Outcome: CommitOutcome.PersistFailed);
            }
            if (!committed) {
                RollbackCommit(v, route, snap.Route, snap.C, snap.G, snap.Residual, snap.ResC, snap.RState, snap.RTick, snap.Hold, snap.HoldSince,
                               snap.GrantTick, snap.Delay, snap.Pend, snap.PendSince, snap.PendCause, snap.PendAlarm, snap.Unconfirmed,
                               snap.Cont, snap.Pending, snap.Progress, snap.Command, snap.Completed, snap.Exempt);
                Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                      $"车{v.RmsId} 新路线 {route.RouteId} 写组失败（已核对未写入，尚未下发），已恢复原状态：{writeError!.Message}");
                return new MoveResult(false, null, RouteFailReason.None, $"落库失败，已恢复原状态：{writeError.Message}", Outcome: CommitOutcome.PersistFailed);
            }
            Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"车{v.RmsId} 新路线 {route.RouteId} 写组抛异常，但核对提交版本 {version} 已写成，按已提交继续：{writeError!.Message}");
        }
        v.CommitVersion = version;
        OnOpPersisted(v, commitOp);   // shk：写组已写成（或核对已写成）：记下最近操作号【迁移方案§2.3.8】
        v.Generation++;
        _changeVersion++;   // yzc: 换了路线，排队的请求可能可以重试了（原 SaveState 的副作用）
        // yzc: 【章节8.4-Shk-执行期占用】写组已成功：记下被替换的旧路线、发结构化 RouteReplaced（下发前发，下发里重入的停稳步能对上旧路线号）
        if (snap.Route != null) {
            OnRouteReplacedCommitted(v, snap.Route, snap.C, snap.G, route, label);
            AuditRouteSuperseded(v, snap.Route, snap.RState, route);   // yzc: 【章节10-Shk-指令与任务状态机】旧路线 → 失败（被覆盖），与 RouteReplaced 配对
        }
        OnRouteCommitted(v, route, label);   // yzc: 【章节10-Shk-指令与任务状态机】写组成功后才发"已规划"审计

        // ---------- yzc: 编排层 #3 阶段二：下发。抛异常 = 结果未知（可能已送达，甚至已经重入拿到了新路线的许可）：
        // yzc: 不回滚、保留新路线与残余，冻结新增许可，Pump 按同一路线号幂等重发；超时转收尾 ----------
        // yzc: 段许可更新 §8.9 开发规格 Defer 条件 2：下发后到适配层确认收到（Accepted / Executing / 新路线的位置确认）之前，许可一律 Defer。
        // yzc: 模拟适配层在 DispatchRouteAsync 里同步回 Accepted（同线程重入门锁），所以下发返回时通常已确认
        v.DispatchUnconfirmed = true;
        try {
            WaitDevice(ct => _cmd.DispatchRouteAsync(v.RmsId, route, ct), "下发路线");   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
        } catch (Exception ex) {
            // yzc: 下发调用里同线程重入可能已经结束了这条路线（如单步路线回了 Completed），那就没有要重发的了
            if (v.Route?.RouteId == route.RouteId) {
                MarkDispatched(v, route.RouteId);
                // yzc: 【章节10-Shk-指令与任务状态机】E-11：已有本路线的接收证据（命令已接受）→ 按已送达处理，不进"结果未知"（与证据和异常谁先处理无关）；
                // yzc: 路线已不在可重发状态（重入里已转收尾 / 已请求取消）也不进；否则进结果未知、同号重发
                if (v.Command is { Status: DispatchStatus.Accepted } acc && acc.RouteId == route.RouteId)
                    Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                          $"车{v.RmsId} 路线 {route.RouteId} 下发调用抛异常（{ex.Message}），但已收到本路线的接收证据，按已送达处理，不重发");
                else if (RouteStateRules.ShouldResend(v.RouteStatus, v.RouteState?.CancelMode)) {
                    EnterDispatchUnknown(v, ex);
                    SetCommandStatus(v, route.RouteId, DispatchStatus.Unknown, sync: true);   // yzc: 避让规格 §16.5 / §18.2 #7：Unknown 持久化，重启后先对账
                }
            }
            return new MoveResult(true, route.RouteId, RouteFailReason.None,
                $"{label}已提交（{route.Poses.Count} 步），下发结果未知：{ex.Message}；新增许可已冻结，内核按同一路线号重发",
                Outcome: CommitOutcome.DispatchUnknown);
        }
        MarkDispatched(v, route.RouteId);
        SetCommandStatus(v, route.RouteId, DispatchStatus.Sent, sync: false);
        return new MoveResult(true, route.RouteId, RouteFailReason.None,
            $"{label}成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s", Outcome: CommitOutcome.Committed);
    }

    /// <summary>yzc: 避让规格 §16.4：写组确定没写成（或核对不了）时恢复内存：删新路线软预约，恢复旧路线（含全部窗口）、水位、残余、状态与写组内其余字段</summary>
    private void RollbackCommit(VehicleRuntime v, Route route, Route? oldRoute, int c, int g, ResidualRoute? residual, int resC, RouteStateRecord? rstate, int rtick,
                                PermitBlocker? hold, int holdSince, int grantTick, int delay,
                                bool pend, int pendSince, DeferCause pendCause, int pendAlarm, bool unconfirmed,
                                ContinuationRecord? cont, PendingRecord? pending, RequestProgressRecord? progress, DispatchCommandRecord? command,
                                bool completed, (string RouteId, IReadOnlySet<int> RmsIds)? exempt) {
        _table.RemoveRoute(route.RouteId);
        v.Route = oldRoute; v.ConfirmedStep = c; v.GrantedStep = g; v.Residual = residual;
        if (v.Residual != null) v.Residual.Confirmed = resC;
        v.ApplyRouteState(rstate, rtick);   // yzc: 【章节10-Shk-指令与任务状态机】整条路线状态记录按快照恢复（不是迁移：新路线从未存在，不发审计）
        SetHold(v, hold);   // yzc: 段许可更新（评审第 8 条）：挂起记录只经 SetHold 写；起始拍与待重评估状态紧接着按快照恢复
        v.HoldSinceTick = holdSince; v.LastGrantTick = grantTick; v.DelayTicks = delay;
        v.PendingReeval = pend; v.PendingSinceTick = pendSince; v.PendingCause = pendCause; v.PendingAlarmTick = pendAlarm;
        v.DispatchUnconfirmed = unconfirmed;
        v.Continuation = cont; v.Pending = pending; v.ReqProgress = progress; v.Command = command;
        v.CompletedReported = completed;
        v.YieldExempt = exempt;
        v.Generation++;
        if (oldRoute != null) {
            _table.RemoveRoute(oldRoute.RouteId);
            _table.Commit(v.RmsId, oldRoute);
        }
        _changeVersion++;
    }

    /// <summary>yzc: 避让规格 §16.5：更新待发命令状态（只更新当前路线的命令；Unknown 同步写，其余可异步）</summary>
    private void SetCommandStatus(VehicleRuntime v, string routeId, DispatchStatus status, bool sync) {
        if (v.Command is not { } cmd || cmd.RouteId != routeId || cmd.Status == status) return;
        if (!RouteStateRules.CommandCanAdvance(cmd.Status, status)) return;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：按待发命令边表推进（已接受是吸收态，不被"发送返回 / 抛异常"降级）
        var upd = cmd with { Status = status };
        var task = SaveVehicleTask(v, VehicleWriteKind.DispatchCommand, s => s with { Command = upd });   // shk：线 B 整行快照写【迁移方案§2.3.8】
        if (sync) WaitStore(task, "待发命令");   // shk：同步写限时等待【迁移方案§5-C-2】
        else ObserveAsyncWrite(task, v.RmsId, "待发命令");   // shk：异步写原来发出后无人观察，失败被吞；改为入观测队列，Pump 里告警并补写【迁移方案§5-C-2】
        v.Command = upd;
    }

    /// <summary>
    /// yzc: 避让规格 §16.5 对账：收到当前路线的接受 / 执行 / 位置证据——命令记为已接受；正处在"下发结果未知"冻结的就此解冻（确认新路线有效），不必再重发
    /// </summary>
    private void OnDispatchEvidence(VehicleRuntime v, string routeId) {
        if (v.Route?.RouteId != routeId) return;
        SetCommandStatus(v, routeId, DispatchStatus.Accepted, sync: false);
        if (v.DispatchUnknown) ClearDispatchUnknown(v, $"收到路线 {routeId} 的接受 / 执行证据，对账确认新路线有效");
    }

    /// <summary>
    /// yzc: 编排层 #18（与 #3 同处改）：下发返回后把路线标为 Dispatched——只在路线没变、状态还是 Planned 时回写。
    /// yzc: 下发调用里适配层同线程重入回的 Executing / Completed / Rejected 已经推进或结束了路线，不能被 Dispatched 覆盖成"未执行"。
    /// </summary>
    private void MarkDispatched(VehicleRuntime v, string routeId) {
        // yzc: 【章节10-Shk-指令与任务状态机】经唯一入口：已规划 → 已下发（原因 = 下发调用返回）
        if (v.Route?.RouteId == routeId && v.RouteStatus == RouteStatus.Planned)
            ChangeRouteState(v, RouteStatus.Dispatched, RouteStateCause.DispatchReturned, "下发调用返回");
    }

    /// <summary>yzc: 编排层 #3：进入"下发结果未知"冻结：新增许可冻结（已获许可不撤销），从下一个重发周期起按同一路线号重发</summary>
    private void EnterDispatchUnknown(VehicleRuntime v, Exception ex) {
        int now = Now;
        v.DispatchUnknown = true;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：独立冻结原因（不被落库待对账覆盖）
        v.DispatchUnknownSinceTick = now;
        v.DispatchRetryTick = now + _cfg.DispatchRetryIntervalTicks;
        ClearPendingReeval(v);
        Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 路线 {v.Route!.RouteId} 下发抛异常、结果未知：{ex.Message}。不回滚，保留新路线与已获许可，冻结新增许可，按同一路线号重发");
    }

    /// <summary>yzc: 编排层 #15：进入"落库待对账"冻结。staleRouteId = 库里可能残留、内存里已不存在的新路线号，对账时删除</summary>
    private void EnterPersistFault(VehicleRuntime v, string? staleRouteId, Exception ex, string? what = null) {   // yzc: 【章节8.4-Shk-执行期占用】S4：增加 what（写的是什么），告警文案带上
        int now = Now;
        v.PersistFaulted = true;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：独立冻结原因（下发结果未知若同时成立，同号重发义务保留）
        v.PersistFaultSinceTick = now;
        v.PersistRetryTick = now + _cfg.PersistRetryIntervalTicks;
        v.PersistStaleRouteId = staleRouteId ?? v.PersistStaleRouteId;   // yzc: E-11：对账前再次失败且没有新残留号时，保留原残留号（不丢待删记录）
        ClearPendingReeval(v);
        Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              what != null
                  ? $"车{v.RmsId} {what}落库失败：{ex.Message}。库里状态未知，冻结新增许可，每 {_cfg.PersistRetryIntervalTicks} 拍重写对账，成功才解冻"
                  : $"车{v.RmsId} 落库补偿也失败：{ex.Message}。库里状态未知，冻结新增许可，每 {_cfg.PersistRetryIntervalTicks} 拍重写对账，成功才解冻");
    }

    /// <summary>yzc: 编排层 #3：解除"下发结果未知"冻结；场地变化版本号加一，让排队的请求与待重评估的许可重新判。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：两种冻结独立解除，这里只清下发结果未知（落库待对账另由 ClearPersistFault 清）</summary>
    private void ClearDispatchUnknown(VehicleRuntime v, string msg) {
        if (!v.DispatchUnknown) return;
        v.DispatchUnknown = false;
        _changeVersion++;
        Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}，解除下发结果未知冻结");
    }

    /// <summary>yzc: 编排层 #15：解除"落库待对账"冻结（整组重写成功后）。【章节10-Shk-指令与任务状态机】E-11：不动下发结果未知（同号重发义务保留）</summary>
    private void ClearPersistFault(VehicleRuntime v, string msg) {
        v.PersistFaulted = false; v.PersistStaleRouteId = null;
        _changeVersion++;
        Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}，解除落库待对账冻结");
    }

    /// <summary>
    /// yzc: 编排层 #3/#15：定时拍里处理冻结（恢复期也处理）。【章节10-Shk-指令与任务状态机】E-11：两种冻结各自计时、各自解除，可同时成立——
    /// yzc: ① PersistFault：每 PersistRetryIntervalTicks 拍把当前内存状态整组重写，成功才解除（不动下发结果未知）；
    /// yzc: ② DispatchUnknown：只有路线仍可重发（活跃且未请求取消，RouteStateRules.ShouldResend）才每 DispatchRetryIntervalTicks 拍按同一路线号重发，
    /// yzc:    成功解除（是否收到仍按 Accepted / Executing / 位置确认判定）；收尾中的路线停止重发（重发 = 把已作废的命令再发给设备）；
    /// yzc:    已请求取消的路线不重发，等停稳证据；超过 DispatchRetryTimeoutTicks 仍无结论 → 转收尾（意图：取消中 = 已取消，否则失败），占用保持，等停稳证据 / 人工
    /// </summary>
    private void ServiceFreezes(int now) {
        foreach (var v in _vehicles.Values.Where(x => x.PersistFaulted || x.DispatchUnknown).ToList()) {
            if (v.PersistFaulted && now >= v.PersistRetryTick) {
                try { PersistVehicleAll(v, v.PersistStaleRouteId, "落库对账"); ClearPersistFault(v, "落库对账成功"); }
                catch { v.PersistRetryTick = now + _cfg.PersistRetryIntervalTicks; }
            }
            if (!v.DispatchUnknown || now < v.DispatchRetryTick) continue;
            if (v.Route is not { } r) { ClearDispatchUnknown(v, "路线已结束，无需重发"); continue; }
            if (v.IsClosing) { StopResend(v, $"路线 {r.RouteId} 已进收尾中，停止同号重发"); continue; }
            bool cancel = v.CancelPending;
            if (now - v.DispatchUnknownSinceTick >= _cfg.DispatchRetryTimeoutTicks) {
                EnterClosing(v, RouteStateCause.DispatchTimeout, null,
                             cancel ? $"路线 {r.RouteId} 已请求取消、下发结果 {_cfg.DispatchRetryTimeoutTicks} 拍仍无结论"
                                    : $"路线 {r.RouteId} 重发 {_cfg.DispatchRetryTimeoutTicks} 拍仍未成功");
                continue;
            }
            if (!RouteStateRules.ShouldResend(v.RouteStatus, v.RouteState?.CancelMode)) {   // yzc: 已请求取消：不重发，只等停稳证据或超时
                v.DispatchRetryTick = now + _cfg.DispatchRetryIntervalTicks;
                continue;
            }
            try {
                WaitDevice(ct => _cmd.DispatchRouteAsync(v.RmsId, r, ct), "下发路线");   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
                // yzc: 重发期间重入的进度事件可能已结束或替换了路线；仍是同一路线且仍冻结才解冻
                if (v.DispatchUnknown && v.Route?.RouteId == r.RouteId) {
                    SetCommandStatus(v, r.RouteId, DispatchStatus.Sent, sync: true);   // yzc: 避让规格 §16.5：同号重发返回，命令记为已发送
                    ClearDispatchUnknown(v, $"路线 {r.RouteId} 同号重发成功");
                }
            } catch {
                v.DispatchRetryTick = now + _cfg.DispatchRetryIntervalTicks;
            }
        }
    }

    /// <summary>
    /// yzc: 覆盖式重发：旧 Route 已许可未走完的格转为残余占用，之后的窗口作废（方案 §8.4、§8.7A 覆盖时序）。
    /// yzc: 已有残余时只允许在当前 Route 还停在第 0 步时替换（CanReplace），此时直接删当前 Route、保留原残余。
    /// </summary>
    private void ReplaceRoute(VehicleRuntime v, Route newRoute) {
        var old = v.Route!;
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：生成残余时立即按 c* 判一次——c* == g（许可末端只差原地步）即视为已走完，不生成残余
        // yzc: （新路线第 0 步 = 旧 g 的格 = 当前格，占用不变；原实现按 c 判，生成一段永远推不完、要等新路线第 1 步才清的残余）
        bool makeResidual = v.HasUnwalkedGrant;
        if (makeResidual) {
            v.Residual = new ResidualRoute { Route = old, Confirmed = v.ConfirmedStep, Granted = v.GrantedStep };
            _table.RemoveStepsAfter(old.RouteId, v.GrantedStep);
        } else {
            _table.RemoveRoute(old.RouteId);
        }
        // yzc: v0.7A：旧 Route 的库记录改由 PlanAndDispatch 在新 Route 落库之后删除
        v.Route = newRoute; v.ConfirmedStep = 0; v.GrantedStep = 0;
        // yzc: 避让规格 §16.4：残余随位置组进入路线提交的原子写组（与新路线、旧路线删除同一事务），这里只改内存，不再单独落库
    }

    // yzc: 【章节10-Shk-指令与任务状态机】原 EndRoute 迁到 SiteRuntime.RouteState.cs 的 FinishRoute（进终态的唯一入口：终态校验 + §8.4 收回 + 结束写组 + 审计）

    /// <summary>yzc: 避让规格 §16.6：请求结束（业务移动在原目标完成）——记下请求号供业务判完成，清除进展记账（同步落库）</summary>
    // yzc: 【章节12-Shk-策略模块】E-13：完成在这里声明（先于路线终态声明，故优先），由操作收尾的唯一出口 EndRequest 发 RequestEnded(Completed)
    private void FinishRequest(VehicleRuntime v, string requestId, string? routeId = null) {
        v.LastCompletedRequestId = requestId;
        if (v.ReqProgress?.RequestId == requestId) SetReqProgress(v, null);
        DeclareEnd(v, requestId, RequestOutcome.Completed, routeId, routeId != null ? $"路线 {routeId} 在原目标完成" : "续程时已在原终点");
    }

    // yzc: 【章节8.3-Shk-车辆状态机】E-10 R8：返回 ManualResult（已执行 / 已拒绝 / 待确认），处置界面据此提示，不再只能翻告警
    public ManualResult Manual(ManualCommand cmd) => Run(() => ManualCore(cmd), cmd);

    /// <summary>yzc: 【章节13-编排层】人工处置的异步形式（投递进单写者收件箱，不阻塞调用线程）</summary>
    public Task<ManualResult> ManualAsync(ManualCommand cmd) => RunAsync(() => ManualCore(cmd), cmd, nameof(Manual));

    private ManualResult ManualCore(ManualCommand cmd) {
        _changeVersion++;   // yzc: 人工处置可能改变阻塞条件（如解除隔离），排队请求随之重试
        var res = ManualResult.Ok("已执行");
        switch (cmd) {
            case ManualCommand.QuarantineCell q: {
                var l = _ledger.Quarantine(Resource.Cell(_map.LayerOf(q.CellIdx), q.CellIdx), _clock.UtcNow, q.Reason);   // yzc: 【章节8.1-Shk-资源类型】经工厂方法构造   // shk：多层：层号按全局格号求（单层图恒为本层）【迁移方案§2.3.10】
                WaitStore(_store.SaveLeaseAsync(l), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
                Raise(AlarmLevel.Warning, AlarmKind.ManualAction, null, $"人工隔离 Cell{q.CellIdx}：{q.Reason}");
                break;
            }
            case ManualCommand.ReleaseQuarantine rq: {
                // yzc: 解除前校验该格不在任何车的占用内（方案 §8.11）
                var holder = _vehicles.Values.FirstOrDefault(v => v.OccupiedCells().Contains(rq.CellIdx));
                if (holder != null) {
                    Raise(AlarmLevel.Warning, AlarmKind.ManualAction, holder.RmsId, $"Cell{rq.CellIdx} 仍在车{holder.RmsId} 的占用内，拒绝解除隔离");
                    res = ManualResult.No($"Cell{rq.CellIdx} 仍在车{holder.RmsId} 的占用内，拒绝解除隔离");
                    break;
                }
                foreach (var l in _ledger.ReleaseQuarantine(Resource.Cell(_map.LayerOf(rq.CellIdx), rq.CellIdx))) WaitStore(_store.SaveLeaseAsync(l), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】   // shk：多层：层号按全局格号求（单层图恒为本层）【迁移方案§2.3.10】
                Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, $"解除隔离 Cell{rq.CellIdx}");
                Reevaluate();
                break;
            }
            case ManualCommand.QuarantineResource qr: {
                ManualQuarantineFacility(qr.Resource, qr.Reason);   // yzc: 【章节8.1-Shk-资源类型】设施停用（坏桩、提升机检修）
                break;
            }
            case ManualCommand.ReleaseResourceQuarantine rr: {
                ManualReleaseFacility(rr.Resource);                 // yzc: 【章节8.1-Shk-资源类型】设施恢复
                break;
            }
            case ManualCommand.RegisterPosition rp when _vehicles.TryGetValue(rp.RmsId, out var v): {
                // yzc: 【章节8.3-Shk-车辆状态机】人工登记位置（§8.13 原子操作：校验 / 取消确认 / 清占用来源 / 释放全部资源 / 一次迁移到定位中）
                // yzc: 编排层 #14a：人工登记是唯一不需要停稳证据的结束方式（有附加冻结格、收尾中时也只认它）
                // yzc: E-10 R5：两段式——异步确认的车型返回"待确认"，确认事件到达后才提交
                res = ManualRegisterPosition(v, rp.CellIdx, rp.Operator);
                break;
            }
            case ManualCommand.ExitMaintenance em when _vehicles.TryGetValue(em.RmsId, out var v): {
                res = ManualExit(v, em.Operator);   // yzc: 【章节8.3-Shk-车辆状态机】§8.3.5：只接受故障 / 维护车，带附加冻结格拒绝
                break;
            }
            case ManualCommand.EnterMaintenance enm when _vehicles.TryGetValue(enm.RmsId, out var v): {
                // yzc: 【章节8.3-Shk-车辆状态机】任何生命周期都可人工转维护（离线车转维护后仍保持不在线标志）；出待重评估清单由迁移入口统一做
                res = ManualEnterMaintenance(v, enm.Reason, enm.Operator);
                break;
            }
            case ManualCommand.CancelRoute cr when _vehicles.TryGetValue(cr.RmsId, out var v): {
                // yzc: 避让模块（§9.2）：显式取消 = 取消原作业，续程一并撤销。先清续程：落库失败（已告警）则整条取消不执行，
                // yzc: 不能在续程仍留在内存 / 库里的情况下继续清排队、清进展、取消路线（内存与库不一致，续程还会被自动续跑）
                DeclareEndAll(v, RequestOutcome.Cancelled, "人工取消");   // yzc: 【章节12-Shk-策略模块】E-13：排队 / 续程里的请求立即结束；路线上的请求等路线终态（仍在槽里的声明随操作收尾丢弃）
                if (!ClearContinuation(v, "显式取消原作业")) { res = ManualResult.No("续程撤销落库失败，取消未执行（见告警）"); break; }
                SetPending(v, null);   // yzc: 取消也撤销该车排队的请求（编排层 #7：同步落库）
                if (v.ReqProgress != null) SetReqProgress(v, null);   // yzc: 避让规格 §6.3：显式取消原作业，进展记账一并结束
                if (v.Route == null) break;
                // yzc: 取消：停止签发新许可，等适配层回报 Cancelled + 停稳步后收回占用（§10 补充表）
                // yzc: 【章节10-Shk-指令与任务状态机】E-11：经取消属性的唯一入口——先同步落库（重启后不续跑、重发取消），再对外发取消；调用抛错只告警不中断
                var mode = (v.Model.Devices & DeviceCapabilities.InstantStop) != 0 ? cr.Mode : CancelMode.FinishCurrentSegment;
                RequestRouteCancel(v, mode, RouteStateCause.ManualCancel, $"人工取消（{mode}）", notifyAdapter: true);
                Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"取消车{v.RmsId} 的路线（{mode}）");
                break;
            }
            case ManualCommand.ResumeRequest rr when _vehicles.TryGetValue(rr.RmsId, out var v): {
                ResumeRequest(v);
                break;
            }
            default:
                res = ManualResult.No("车辆未注册或指令不支持");   // yzc: 【章节8.3-Shk-车辆状态机】E-10 R8：原来静默忽略
                break;
        }
        return res;
    }

    // shk：ResetAll 只清内存、不清库；生产配置（AllowResetAll=false）下直接拒绝，防止内存与库变成两份、重启后复活旧占用【迁移方案§1.2-阶段0】
    public void ResetAll() {
        if (!_cfg.AllowResetAll)
            throw new InvalidOperationException("KernelConfig.AllowResetAll=false：生产模式禁止 ResetAll（它只清内存不清库）");
        Run(() => {
            _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _dist.Clear(); _alarms.Clear(); _lastEdges.Clear(); _cycleRegistry.Clear();
            _audit.Clear();   // yzc: 【章节8.4-Shk-执行期占用】审计事件随场地重置清空
            _origin = _clock.UtcNow; _runState = SiteRunState.Running; _recoveryStartTick = 0; _lastLivenessTick = long.MinValue / 4; _changeVersion = 0; _retriedVersion = -1;
        });
    }

    // ==================== 快照 ====================

    /// <summary>yzc: 【章节13-编排层】构造只读快照（只在循环线程上、或实例关闭后不再有写者时调用；公开入口 Query 见 SiteRuntime.Loop.cs）</summary>
    private SiteSnapshot BuildSnapshot() {
        {
            var vehicles = _vehicles.Values.OrderBy(v => v.RmsId).Select(v => new VehicleView(
                v.RmsId, v.ModelId, v.State, v.LastConfirmed, v.Route?.RouteId, v.ConfirmedStep, v.GrantedStep,
                v.OccupiedCells().OrderBy(c => c).ToList(), v.HoldBlocker, v.DelayTicks, v.ReplanCount, v.Pending?.GoalCell,
                v.PendingReeval ? (DeferCause?)v.PendingCause : null,   // yzc: 段许可更新 §8.9 开发规格：待重评估细分原因对外可查
                v.Continuation?.GoalCell,                               // yzc: 避让模块：临时退让续程的原终点（非空 = 对派车策略不算空闲）
                v.Freeze, v.CompletedReported && v.Route != null, v.IsClosing,   // yzc: 编排层 ADR-04：冻结原因 / 待终点确认 / 收尾中
                // yzc: 避让规格批次 A：请求身份 / 业务完成证据 / 路线用途 / 待人工 / 无进展恢复次数 / 高度载货
                CurrentRequestId(v), v.LastCompletedRequestId, v.Route?.Purpose, IsManualRequired(v),
                v.ReqProgress?.NoProgressRecoveries ?? 0, v.Height, v.Load,
                v.Online, v.StateCause, v.StateSinceTick,   // yzc: 【章节8.3-Shk-车辆状态机】在线性与最近迁移原因 / 进入拍对外可查（§8.13）
                v.StateDetail, v.StateSinceUtc, v.OnlineSinceUtc, v.PendingRegistration?.Cell,   // yzc: 【章节8.3-Shk-车辆状态机】E-10 R8：说明 / 进入 UTC / 失联时长 / 待确认登记
                // yzc: 【章节10-Shk-指令与任务状态机】E-11：取消中、最近一条已结束路线的结果、两种冻结独立可查
                v.CancelPending, v.Route == null ? v.RouteState?.RouteId : null, v.Route == null ? v.RouteState?.Status : null, v.DispatchUnknown,
                v.LastEndedRequestId, v.LastEndedOutcome)).ToList();   // yzc: 【章节12-Shk-策略模块】E-13：最近一个已结束请求的号与结局（墓碑）
            var routes = _vehicles.Values.Where(v => v.Route != null)
                .Select(v => new RouteView(v.RmsId, v.Route!, v.RouteStatus, v.RouteState?.Cause, v.RouteState?.Intent, v.CancelPending)).ToList();
            return new SiteSnapshot(Now, _runState, vehicles, routes, _ledger.All.ToList(), _lastEdges.ToList(), _alarms.ToList(),
                                    _audit.ToList(),   // yzc: 【章节8.4-Shk-执行期占用】结构化审计事件
                                    Interlocked.Increment(ref _snapshotVersion));   // shk：快照版本号单调加一；关闭后多个线程可能同时直接构造，用原子加保证不重号【迁移方案§5-C-8】
        }
    }
}
