using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// 场地运行时——内核唯一入口。
/// 单写者：所有公开入口与事件回调都作为消息进同一个收件箱（Channel），由唯一的循环线程依次执行，
/// 内核状态不加锁；"检查不相交 + 登记许可"在一条消息内完成，天然原子（循环本体见 SiteRuntime.Loop.cs）。
/// 时间只从注入的 IClock 取，同样的输入顺序必然得到同样的输出（可回放，输入记录见 IKernelInputRecorder）。
/// 文件按职责分为：入口与编排 / 单写者循环（Loop）/ 段许可问询（Permit）/ 定时拍（Liveness）/ 请求撤销与查询（RequestLife）/ 重启重建（Recovery）/ 宿主接入（Host）/ 任务流只读（TaskFlow）。
/// </summary>
public sealed partial class SiteRuntime : ISiteRuntime, ISegmentPermitPort, IAsyncDisposable {
    private readonly SiteMap _map;
    private readonly KernelConfig _cfg;
    private readonly Dictionary<string, IVehicleAdapter> _models;
    private readonly IVehicleCommandPort _cmd;
    private readonly IClock _clock;
    private readonly IKernelStore _store;
    private readonly List<Action> _unsubscribe = new();   // 退订上行事件，Dispose 时逐个执行，旧实例不再处理任何事件（重启模拟、宿主换实例）

    private readonly ReservationTable _table = new();
    // 资源目录（巷道 / 设施，场地配置只读）+ 资源账本（运行态）；_lanes 是目录的索引
    private readonly ResourceCatalog _catalog;
    private readonly ResourceLedger _ledger;
    private readonly LaneIndex _lanes;
    private readonly DistanceCache _dist;
    private readonly PathPlanner _planner = new();
    private readonly EvasionConfig _evasionCfg;
    private readonly IReadOnlySet<int> _keyCells;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = new();
    private readonly KernelJournal _journal;   // 告警 / 审计缓冲
    private readonly StepGuard _guard;         // 一步、一台车出错不带累别的
    private readonly SiteTicks _ticks;   // 拍号换算
    private readonly StoreQueue _saves;   // 写库队列与路线号
    private readonly SiteState _state = new();   // 运行状态 / 场地变化版本号
    private readonly RequestTracker _requests;   // 请求记账
    private readonly VehicleFlags _flags;   // 冻结与等待标记
    private readonly LeaseService _leases;   // 资源租约申请 / 释放 / 设施人工停用恢复
    private readonly GoodsState _goods;   // 货位实时有货状态与载货禁穿判据
    private readonly PermitService _permits;   // 段许可判据、签发与重评估
    private readonly RouteLifecycle _routes;   // 路线状态机唯一写入口
    private readonly VehicleLifecycle _life;   // 车辆状态机唯一迁移入口与人工处置
    private readonly ExecutionTracker _exec;   // 执行跟踪：位置事件、任务进度、停稳证据与收尾
    private readonly RouteDispatcher _dispatch;   // 规划、提交写组与下发
    private readonly EvasionService _evasion;   // 临时避让与续程
    private readonly LivenessMonitor _liveness;   // 停滞 / 滞留检测、排队重试、不变量检查
    private readonly JamResolver _jams;   // 堵车处理
    private readonly LiftZone _lifts;   // 提升机口：进去以后不换路、不取消、不让
    private readonly RecoveryService _recovery;   // 重启重建与恢复期结束判定
    // 段许可推送（阻塞解除 / 预放行），适配层订阅
    public event Action<PermitPush>? PermitAvailable;

    public SiteRuntime(SiteMap map, IEnumerable<IVehicleAdapter> models,
                       IVehicleCommandPort commandPort, IVehicleEventPort eventPort,
                       IClock clock, IKernelStore? store = null,
                       IKernelInputRecorder? inputRecorder = null,   // 可选输入消息记录器（回放日志）
                       IKernelAuditSink? auditSink = null) {   // 可选审计 / 告警外发端口
        // 有序外发通道最先建：之后任何 Raise 都经它外发告警
        _host = new HostOutbox(auditSink, p => PermitAvailable?.Invoke(p), ReportHostFault);
        _journal = new KernelJournal(clock, () => Now, _host, _vehicles);
        _map = map;
        // 地图自检：格数必须 = 每层格数 × 层数、层号不重复，否则全局格号换算会错位（宁可不启动）
        if (map.Cells.Count != map.LayerSize * map.LayerCount)
            throw new ArgumentException($"地图格数 {map.Cells.Count} ≠ 每层 {map.LayerSize} × {map.LayerCount} 层", nameof(map));
        if (map.Layers is { Count: > 0 } ls && ls.Distinct().Count() != ls.Count)
            throw new ArgumentException("地图层号有重复", nameof(map));
        _recorder = inputRecorder;
        _cfg = map.Config ?? new KernelConfig();
        // 生产配置要求必须注入持久化实现；漏配时直接拒绝启动，而不是静默退回内存库（重启会丢全部占用）
        if (store == null && _cfg.RequireStore)
            throw new ArgumentNullException(nameof(store), "KernelConfig.RequireStore=true：生产模式必须注入 IKernelStore，不允许退回内存库");
        _evasionCfg = map.Evasion ?? new EvasionConfig();
        _keyCells = new HashSet<int>(map.KeyCells ?? Array.Empty<int>());
        _models = models.ToDictionary(m => m.ModelId);
        // 注册校验：既不带序号也不带设备时间的车型判不出位置新旧，拒绝接入
        foreach (var m in _models.Values)
            if (PositionOrdering.ValidateCapability(m.PositionReporting) is string why)
                throw new ArgumentException($"车型 {m.ModelId} {why}，拒绝注册");
        _cmd = commandPort;
        _clock = clock;
        _store = store ?? new InMemoryKernelStore();
        _catalog = new ResourceCatalog(map);   // 编码重复等配置错误在这里抛，宁可不启动
        _ledger = new ResourceLedger(_catalog);
        _lanes = _catalog.Lanes;
        _dist = new DistanceCache(_cfg.DistanceCacheSize);
        _ticks = new SiteTicks(clock, map);
        var io = new KernelIo(_store, _cfg, _fence, _journal);
        _guard = new StepGuard(clock, _journal);
        _saves = new StoreQueue(_store, _cfg, map, clock, _ticks, _fence, _state, _guard, _journal, _vehicles, (what, handle) => Deliver(what, handle));
        var spots = new SpotMap(map);
        _lifts = new LiftZone(map, spots, _catalog, _ledger, _vehicles);
        var ctx = new RuntimeContext
        {
            Map = map, Cfg = _cfg, Clock = clock, Cmd = _cmd, Store = _store, Models = _models,
            Vehicles = _vehicles, Table = _table, Catalog = _catalog, Ledger = _ledger, Lanes = _lanes,
            Dist = _dist, Planner = _planner, State = _state, Ticks = _ticks, Io = io, Saves = _saves, Journal = _journal, Guard = _guard,
            Pushes = _pushes, EvasionCfg = _evasionCfg, KeyCells = _keyCells, Spots = spots, Lifts = _lifts,
        };
        _requests = new RequestTracker(ctx);
        _flags = new VehicleFlags(ctx);
        _leases = new LeaseService(ctx, _requests);
        _goods = new GoodsState(map);
        _permits = new PermitService(ctx, _flags, _leases, _goods);
        _routes = new RouteLifecycle(ctx, _flags, _leases);
        _life = new VehicleLifecycle(ctx, _flags, _leases, _permits, _requests, _routes);
        _exec = new ExecutionTracker(ctx, _flags, _leases, _permits, _requests, _routes, _life);
        _dispatch = new RouteDispatcher(ctx, _flags, _goods, _permits, _requests, _routes, _exec);
        _saves.OnSaved = _dispatch.SendSavedAsync;
        _evasion = new EvasionService(ctx, _goods, _requests, _dispatch);
        _liveness = new LivenessMonitor(ctx, _permits, _requests, _life, _dispatch, _evasion);
        _jams = new JamResolver(ctx, _goods, _permits, _requests, _dispatch, _evasion);
        _recovery = new RecoveryService(ctx, _leases, _life, _jams, _requests);

        // 上行事件只投递进单写者收件箱，适配层线程不直接改内核状态（见 Post）；事件对象本身作为输入消息的载荷记录（回放用）
        On<VehiclePositionEvent>(h => eventPort.PositionChanged += h, h => eventPort.PositionChanged -= h, Sync<VehiclePositionEvent>(_exec.OnPosition));
        On<VehicleTaskProgress>(h => eventPort.TaskProgress += h, h => eventPort.TaskProgress -= h, _exec.OnTaskProgressAsync);
        On<VehicleOffline>(h => eventPort.Offline += h, h => eventPort.Offline -= h, Sync<VehicleOffline>(e => _exec.OnOffline(e.RmsId)));
        On<VehicleOnline>(h => eventPort.Online += h, h => eventPort.Online -= h, Sync<VehicleOnline>(e => _exec.OnOnline(e.RmsId)));
        On<VehicleFaulted>(h => eventPort.Faulted += h, h => eventPort.Faulted -= h, Sync<VehicleFaulted>(_exec.OnFaulted));
        On<VehicleTelemetry>(h => eventPort.Telemetry += h, h => eventPort.Telemetry -= h, OnTelemetryAsync);
        On<VehicleCommandsInvalidated>(h => eventPort.CommandsInvalidated += h, h => eventPort.CommandsInvalidated -= h, _life.OnCommandsInvalidatedAsync);
        On<VehicleIdleConfirmed>(h => eventPort.IdleConfirmed += h, h => eventPort.IdleConfirmed -= h, _exec.OnIdleConfirmedAsync);
        // 换层结束 → 释放提升机租约；重启后接着换层 → 从实际位置重新算路
        On<VehicleLiftReleased>(h => eventPort.LiftReleased += h, h => eventPort.LiftReleased -= h,
            Sync<VehicleLiftReleased>(e => { if (_vehicles.TryGetValue(e.RmsId, out var v)) _leases.OnLiftReleased(v, e.LiftId); }));
        On<VehicleLiftNotCalled>(h => eventPort.LiftNotCalled += h, h => eventPort.LiftNotCalled -= h,
            Sync<VehicleLiftNotCalled>(e => { if (_vehicles.TryGetValue(e.RmsId, out var v)) v.LiftNotCalledId = e.RouteId; }));   // 取消由 RunHeldCancelsAsync 补做
        On<VehicleLiftResume>(h => eventPort.LiftResume += h, h => eventPort.LiftResume -= h, _life.OnLiftResumeAsync);
        StartLoop();   // 启动单写者循环（构造期间投递的消息排在队列里，循环启动后依次处理）

        void On<T>(Action<Action<T>> add, Action<Action<T>> remove, Func<T, Task> handle) where T : class {
            Action<T> h = e => Post(e, () => handle(e));
            add(h);
            _unsubscribe.Add(() => remove(h));
        }
        static Func<T, Task> Sync<T>(Action<T> handle) => e => { handle(e); return Task.CompletedTask; };   // 当场处理完，不用等的
    }

    public ISegmentPermitPort PermitPort => this;

    // 拍号只在内存：由 IClock 换算，不落库
    private int Now => _ticks.Now;

    private void Raise(AlarmLevel level, AlarmKind kind, int? rmsId, string msg) => _journal.Raise(level, kind, rmsId, msg);

    /// <summary>遥测带载货 / 高度时更新本车固定输入；变化后规划代次加一，基于旧值的规划结果不得提交</summary>
    private async Task OnTelemetryAsync(VehicleTelemetry e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        v.BatteryPercent = e.BatteryPercent;
        if (e.Moving) v.MovingAtTick = Now;
        var load = v.Delivering ? LoadState.Loaded : e.Load ?? v.Load;
        var height = e.Height ?? v.Height;
        if (load == v.Load && height == v.Height) return;
        bool loadChanged = load != v.Load;
        v.Load = load; v.Height = height;
        _saves.Mark(v);
        if (loadChanged) v.IdleAtTick = int.MinValue / 2;   // 之前的空闲证据里的带货情况已经不对，等车重新报空闲
        v.Generation++;
        _state.ChangeVersion++;   // 变化后场地版本加一，排队 / 续程请求按新载货重试
        if (loadChanged) await CheckRouteAsync(v, $"载货变为 {v.Load}", loadChanged: true).ConfigureAwait(false);
    }

    /// <summary>
    /// 一键登记要跳过的车及原因（null = 可以登记）。登记会让车退出维护、结束路线并清掉排队请求，批量做时只该动真正卡住的车；
    /// 确需处理被跳过的车时，用单车"人工登记位置"
    /// </summary>
    private static string? BulkRegisterSkipReason(VehicleRuntime v) {
        if (v.Life == VehicleLife.Maintenance && v.StateCause == VehicleStateCause.ManualEnterMaintenance) return "人工停用 / 维护中";
        if (!v.Online) return "车不在线，上次报的位置可能已过时";
        if (v.LastReportedCell < 0) return "本次运行还没收到车上报的位置";
        if (v.State == VehicleState.Working && !v.HoldsIndefinitely) return "正在作业";
        if (v.State == VehicleState.Idle && (v.Pending != null || v.Continuation != null) && !RequestTracker.IsManualRequired(v)) return "有排队中的移车请求";
        return null;
    }

    /// <summary>初始化全场地货位有货状态（异步入口，供启动命令等异步上下文 await）</summary>
    public Task SetInitialGoodsStateAsync(IEnumerable<int> loadedCells) {
        var list = loadedCells as IReadOnlyList<int> ?? loadedCells.ToList();
        return RunAsync(() => { _goods.SetInitial(list); _state.ChangeVersion++; return Task.CompletedTask; }, list, "SetInitialGoodsState");
    }

    /// <summary>实时更新单个货位有货状态（异步入口，供桥接与人工命令等异步上下文 await）</summary>
    public Task SetGoodsStateAsync(int cellIdx, bool hasGoods) =>
        RunAsync(() => SetGoodsStateCoreAsync(cellIdx, hasGoods), (cellIdx, hasGoods), "SetGoodsState");

    /// <summary>记一条"需人工核对"报警（派车执行器用：任务停在某一步、车上方的货来历不明）</summary>
    public Task RaiseManualCheckAsync(int? rmsId, string message) =>
        RunAsync(() => { Raise(AlarmLevel.Warning, AlarmKind.ManualCheckRequired, rmsId, message); return Task.CompletedTask; }, message, "RaiseManualCheck");

    private async Task SetGoodsStateCoreAsync(int cellIdx, bool hasGoods) {
        if (!_goods.SetCell(cellIdx, hasGoods)) return;
        _state.ChangeVersion++;
        if (!hasGoods) { _permits.Reevaluate(); return; }
        foreach (var v in _vehicles.Values.Where(x => x.Load == LoadState.Loaded).ToList())
            await _guard.RunAsync("货位变化后核对路线", v.RmsId, () => CheckRouteAsync(v, $"货位 Cell{cellIdx} 变为有货", loadChanged: false)).ConfigureAwait(false);
    }

    /// <summary>
    /// 货位变为有货、或载货在路线执行中变化（如业务先派车、载货遥测后到）后，核对这台车的路线还走不走得通：
    /// 已许可未确认的段收不回来，只能告警；未许可的剩余段若有现在不可进入的格，立即从已许可步重规划。
    /// 重规划没成也不会走进去：许可判据 CheckStep 按当前载货拦截不可进入的步，停下后换路（JamResolver）
    /// </summary>
    private async Task CheckRouteAsync(VehicleRuntime v, string what, bool loadChanged) {
        if (v.Route is not { } r || v.IsClosing) return;
        bool Bad(int s) => _goods.LoadBlocksCell(v, r.Poses[s].CellIdx);
        int c = Math.Max(v.ConfirmedStep, 0), g = Math.Max(v.GrantedStep, 0);
        if (Enumerable.Range(c + 1, Math.Max(0, g - c)).FirstOrDefault(Bad) is int sg and > 0)
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"{what}，车{v.RmsId} 已许可的第 {sg} 步（Cell{r.Poses[sg].CellIdx}）当前载货状态不可进入，已许可段无法收回，请人工确认");
        if (_state.RunState == SiteRunState.Recovering || v.IsFrozen || v.CancelRequested) return;   // 正在取消的走完放行的就停，不用重算
        // 停点表随路线下发、按旧载货算：把现在的载货禁停格标成了合法停点的，也要重规划（新路线重算停点表）
        bool StaleStop(int s) => loadChanged && s < r.LastStep && r.LegalStops is { } ls && s < ls.Count && ls[s] && !_permits.IsLegalStopCore(v, r, s, null);
        if (!Enumerable.Range(g + 1, Math.Max(0, r.LastStep - g)).Any(s => Bad(s) || StaleStop(s))) return;
        if (!await _dispatch.ReplanAsync(v, null, $"{what}，剩余路线含不可进入的格").ConfigureAwait(false))
            Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"{what}后车{v.RmsId} 剩余路线不合规，暂未重规划成功；许可将在不合规步前停住，停下后再换路");
    }

    // ==================== 入口：注册 / 提交 / 人工 ====================

    /// <summary>注册车辆的异步形式（投递进单写者收件箱，不阻塞调用线程）</summary>
    public Task RegisterVehicleAsync(int rmsId, string modelId, Pose start, double timingMultiplier = 1.0) =>
        RunAsync(() => { RegisterVehicle(rmsId, modelId, start, timingMultiplier); return Task.CompletedTask; }, (rmsId, modelId, start, timingMultiplier), "RegisterVehicle");

    private void RegisterVehicle(int rmsId, string modelId, Pose start, double timingMultiplier) {
        if (!_models.TryGetValue(modelId, out var model)) throw new ArgumentException($"未注册的车型 {modelId}");
        // 新车进入"离线"（定位中、不在线），等适配层第一条 Confirmed 隐式上线并判自洽后才转空闲。
        // 同号车重新登记：版本接着往上编，库里那一行才会被覆盖
        _vehicles.TryGetValue(rmsId, out var old);
        var v = new VehicleRuntime {
            RmsId = rmsId, ModelId = modelId, Model = model, TimingMultiplier = timingMultiplier,
            SnapshotVersion = old?.SnapshotVersion ?? 0, CommitVersion = old?.CommitVersion ?? 0,
        };
        v.PlaceAt(start);
        v.TouchConfirmed(Now);
        _life.InitLife(v, VehicleLife.Locating, online: false, VehicleStateCause.Registered, "注册");
        _vehicles[rmsId] = v;
    }

    /// <summary>
    /// 提交移动的三段式链路：
    /// ① 进收件箱：入口校验、定序键 / 请求号、构造规划依据（不可变快照 PlanningView + PlanBasis）与路线号；作业中的车进入"规划在途"（新增许可 Defer）；
    /// ② 不进收件箱：线程池对不可变快照算路（多台车的提交可并行规划）；
    /// ③ 规划结果作为"规划结果提交"消息进收件箱：提交校验（PlanBasis 代次 / 旧路线号 / 起点步 + 当前完整投影复查）→ 软预约 → 写库 → 下发；
    /// 校验不符或入口前提已变 → 丢弃草稿，在循环内从现状重走一遍（依据必然最新，最多一次）。
    /// 还没写进库的回 InProgress，马上返回；要等写库结果的再调 MoveSavedAsync
    /// </summary>
    public async Task<MoveResult> SubmitMoveAsync(MoveAdmission admission, int rmsId, int goalCellIdx, int priority = 0, string? jobId = null, bool dryRun = false,
                                                  DateTime? jobCreatedUtc = null, string? requestId = null, long? claimVersion = null) {
        ArgumentNullException.ThrowIfNull(admission);   // 来源必填，没有绕过准入的提交
        GuardWrite("SubmitMove");
        return await SubmitAsync(new SubmitMoveRequest(rmsId, goalCellIdx, priority, jobId, dryRun, jobCreatedUtc, requestId, claimVersion, admission)).ConfigureAwait(false);
    }

    /// <summary>提交时还在写库的（InProgress），等写库有结果再看这个请求；没写成的原样返回，后台接着重写，按请求号再问</summary>
    public async Task<MoveResult> MoveSavedAsync(int rmsId, MoveResult res) {
        if (res is not { Outcome: CommitOutcome.InProgress, RequestId: string rid } || !await SavedAsync(rmsId).ConfigureAwait(false)) return res;
        return await ReadAsync(() => _vehicles.TryGetValue(rmsId, out var v) ? HeldResult(v, rid) ?? res : res, "SubmitResult").ConfigureAwait(false);
    }

    /// <summary>在循环外面等到现在为止的改动写库有结果（等哪些见 StoreQueue.WhenSaved）；返回写成没有</summary>
    private async Task<bool> SavedAsync(int? rmsId, bool all = false) =>
        await (await ReadAsync(() => _saves.WhenSaved(rmsId, all), "WhenSaved").ConfigureAwait(false)).ConfigureAwait(false);

    private async Task<MoveResult> SubmitAsync(SubmitMoveRequest args) {
        var (stage, p1) = await EnqueueAsync(KernelMessageKind.Write, "SubmitMove", args, () => SubmitEnterAsync(args)).ConfigureAwait(false);
        Publish(p1);
        if (stage.Final is MoveResult done) return done;
        var draft = stage.Draft!;
        var planned = await Task.Run(() => PlanDetached(draft)).ConfigureAwait(false);
        var (res, p2) = await EnqueueAsync(KernelMessageKind.PlanCommit, "PlanResult", planned, () => SubmitCommitAsync(draft, planned))
                              .ConfigureAwait(false);
        Publish(p2);
        return res;
    }

    // 三段式链路的中间结果：Final = 第①段就有结论（拒绝 / 幂等 / 排队）；Draft = 待规划的草稿
    private sealed record SubmitStage(MoveResult? Final, SubmitDraft? Draft) {
        public static implicit operator SubmitStage(MoveResult r) => new(r, null);   // 第①段里 return MoveResult 直接成为结论
    }
    // 草稿只带不可变输入（车型适配器、时长倍率、规划依据快照、路线号），线程池规划不读任何可变内核状态
    private sealed record SubmitDraft(SubmitMoveRequest Args, VehicleRuntime V, JobContext Job, string? ReqId, PlanBasis Basis, string RouteId,
                                      IVehicleAdapter Model, double TimingMultiplier);
    // 规划结果（"规划结果提交"消息的载荷，回放时按它重放即可，不必重新算路）；PlannerError = 规划器自检失败 / 异常的说明
    private sealed record PlannedRoute(Route Route, string? PlannerError);

    /// <summary>
    /// 第①段入口（循环线程，与登记同一条消息）：账本去重 → 首次准入校验 → 入口校验（SubmitBegin）→ 结论 / 规划在途记入账本
    /// </summary>
    private async Task<SubmitStage> SubmitEnterAsync(SubmitMoveRequest a) {
        if (!a.DryRun) {
            if (_requests.LedgerDedup(a, out var rec) is MoveResult known) return known;
            _vehicles.TryGetValue(a.RmsId, out var v0);
            if (rec != null) {
                // 已准入、当前不在规划途中的同号重发（下发未知对账 / 重启后重发）：不重复准入校验——不因自身已造成的依据变化重新拒绝；
                // 已撤销、且已不被任何槽位持有 → 按已取消结束、拒绝，不再重新执行；仍被持有 → 由 SubmitBegin 的同号幂等接住
                bool held = v0 != null && RequestTracker.HeldRequestGoal(v0, rec.RequestId).Held;
                if (!held && _requests.Revoked(rec.RequestId, null) is string why) {
                    _requests.LedgerEnd(rec.RequestId, RequestOutcome.Cancelled, null, why);
                    return MoveResult.Refuse(why, requestId: rec.RequestId);
                }
            } else if (v0 != null && !KernelKnows(v0, a.RequestId) && _requests.AdmissionReject(a, VehicleBasis.Of(ViewOf(v0))) is string reject) {
                // 账本没有这行、但内核已认识该请求（槽位持有 / 已完成 / 墓碑，如账本行异步写丢失后重启）：同号去重先于准入，交给 SubmitBegin 的幂等
                var rejected = MoveResult.Refuse(reject, requestId: a.RequestId);
                _requests.LedgerSettle(a, a.RequestId, rejected);   // 确定拒绝入账本：同号重发回同一结论
                return rejected;
            }
        }
        var st = await SubmitBeginAsync(a, null).ConfigureAwait(false);
        if (!a.DryRun && _vehicles.TryGetValue(a.RmsId, out var sv) && st.Final is null or { Accepted: true } or { Queued: true })
            sv!.ServiceClaim = a.Admission?.Service == true && a.JobId is string jobId && a.ClaimVersion is long cv ? (jobId, cv) : null;
        if (st.Final is MoveResult done) _requests.LedgerSettle(a, done.RequestId ?? a.RequestId, done);
        else if (!a.DryRun && st.Draft!.ReqId is string rid) _requests.LedgerAdmit(st.Draft.Args, rid, planning: true);
        return st;
    }

    /// <summary>内核是否已认识该请求号（任一槽位持有 / 已完成 / 最近结束的墓碑）</summary>
    private static bool KernelKnows(VehicleRuntime v, string? rid) =>
        rid != null && (RequestTracker.HeldRequestGoal(v, rid).Held || v.LastCompletedRequestId == rid || v.LastEndedRequestId == rid);

    /// <summary>第③段入口（循环线程）：解除账本里的规划在途 → 提交 → 结论记入账本</summary>
    private async Task<MoveResult> SubmitCommitAsync(SubmitDraft d, PlannedRoute planned) {
        _requests.PlanningDone(d.ReqId);
        var res = await SubmitFinishAsync(d, planned, allowRetry: true).ConfigureAwait(false);
        _requests.LedgerSettle(d.Args, d.ReqId, res);
        return res;
    }

    /// <summary>第①段（循环线程）：入口校验与排队，末尾产出规划草稿。fixedJob = 重走时沿用原定序键</summary>
    private async Task<SubmitStage> SubmitBeginAsync(SubmitMoveRequest a, JobContext? fixedJob) {
        int rmsId = a.RmsId, goalCellIdx = a.GoalCellIdx;
        bool dryRun = a.DryRun;
        string? requestId = a.RequestId;
        if (!_vehicles.TryGetValue(rmsId, out var v)) return MoveResult.Refuse("车辆未注册");
        // 同号重复提交幂等——不重新规划、不刷新提交时间；同号改目标拒绝（业务改段必须用新请求号）
        if (requestId != null && !dryRun) {
            if (requestId == v.LastCompletedRequestId)
                return new MoveResult(true, null, RouteFailReason.None, $"请求 {requestId} 已完成（重复提交，幂等）", RequestId: requestId, Outcome: CommitOutcome.Committed);
            // 墓碑：已结束（非完成）的请求同号再提交 → 确定拒绝、无副作用
            if (requestId == v.LastEndedRequestId && v.LastEndedOutcome is RequestOutcome ended && ended != RequestOutcome.Completed)
                return MoveResult.Refuse($"请求 {requestId} 已结束（{ended}），重新派车请用新请求号", requestId: requestId);
            // 任一槽位持有该请求号就算（活跃路线是请求 A、排队的是请求 B 时，B 重复提交也要幂等）；原目标、是否排队都按匹配到的那个槽位取
            if (HeldResult(v, requestId) is { } held)
                return RequestTracker.HeldRequestGoal(v, requestId).Goal is int g && g != goalCellIdx
                    ? MoveResult.Refuse($"请求 {requestId} 的原目标是 Cell{g}，同一请求号不能改目标", requestId: requestId) : held;
        }
        if (MoveStateRejection(v, a) is string stateError)
            return MoveResult.Refuse(stateError);
        if (v.CancelRequested)
            return MoveResult.Refuse("正在取消当前路线");
        // 临时退让续程中，业务再次提交不覆盖也不撤销续程请求；要改派须先显式取消原作业（CancelRoute）
        if (v.Continuation is { } cont && !dryRun)
            return MoveResult.Refuse($"车{rmsId} 在临时退让续程中（原终点 Cell{cont.GoalCell}），不接受新提交；如需改派请先取消原作业");
        // 车在提升机口里不许让，接了会和别的车互相等死的目标就不接
        if (RingReject(v, goalCellIdx) is { } ring) return ring with { RequestId = requestId };
        // 请求身份在这里定下（业务没给就由内核从持久序列取号），之后排队 / 重规划 / 临时退让 / 续程 / 重启都沿用
        string? reqId = requestId;
        if (!dryRun && reqId == null && (reqId = _requests.NewRequestId(v)) == null)
            return MoveResult.Refuse("请求号还没从库里取到，本次先不受理，请稍后再试", outcome: CommitOutcome.InProgress);
        var job = fixedJob ?? new JobContext(a.JobId, new OrderKey(a.Priority, a.JobCreatedUtc ?? _clock.UtcNow, rmsId), RequestId: reqId, ClaimVersion: a.ClaimVersion, Loaded: a.Admission?.Segment >= 2);   // 重走时沿用原定序键
        if (!dryRun && job.Loaded && v.Load != LoadState.Loaded) { v.Load = LoadState.Loaded; v.Generation++; _saves.Mark(v); }
        // 场地恢复中不规划（软预约还没重建，别的车的计划不可见），请求排队，恢复完成后按统一优先序重试
        if (_state.RunState == SiteRunState.Recovering) {
            return dryRun ? MoveResult.Refuse("场地恢复中，暂不试算") : Queue("场地恢复中，已排队，恢复完成后自动重试");
        }
        // 新增许可冻结（下发结果未知 / 写库没写成）、收尾中（等停稳证据）、上一条还在写库或不能换路线时不能提交，请求排队，
        // 冻结解除 / 路线结束后（场地变化版本号加一）按统一优先序自动重试
        if (RouteDispatcher.CommitBlockedReason(v) is string blocked)
            return dryRun ? MoveResult.Refuse(blocked) : Queue(blocked + "，已排队，解除后自动重试");
        if (!_dispatch.CanReplace(v))
            return dryRun ? MoveResult.Refuse(CannotReplace) : Queue(CannotReplace + "，已排队，走完后自动重试");
        // 构造规划依据（不可变快照）与路线号；非试算时该车进入"规划在途"——规划结果提交（或失败）之前不给它签发新许可，
        // 其许可请求进待重评估（Defer 条件 1），第③段处理完即解除
        var basis = _dispatch.MakePlanBasis(v, null, null, goalCellIdx);
        if (_dispatch.NewRouteId(v) is not string routeId)
            return dryRun ? MoveResult.Refuse(RouteDispatcher.NoIdYet) : Queue(RouteDispatcher.NoIdYet + "，已排队");   // 不能回拒绝：派车会当成走不了，把单放回
        if (!dryRun) v.PlanningInFlightCount++;   // 规划在途计数加一（与 SubmitFinish 成对）
        return new SubmitStage(null, new SubmitDraft(a with { RequestId = reqId }, v, job, reqId, basis, routeId, v.Model, v.TimingMultiplier));

        MoveResult Queue(string why) {
            _requests.SetPending(v, _requests.NewPending(goalCellIdx, job, RouteFailReason.None));
            return IfSaved(v, MoveResult.Refuse(why, requestId: reqId, queued: true));
        }
    }

    /// <summary>这台车身上已经有的请求现在怎样：路线已发、在排队，或者还在写库；没有这个请求返回 null</summary>
    private static MoveResult? HeldResult(VehicleRuntime v, string requestId) {
        if (!RequestTracker.HeldRequestGoal(v, requestId).Held) return null;
        bool queued = v.Pending?.Job.RequestId == requestId;
        var res = new MoveResult(!queued, queued ? null : v.Route?.RouteId, RouteFailReason.None, $"请求 {requestId} 已在处理中（重复提交，幂等）", Queued: queued, Outcome: CommitOutcome.Committed, RequestId: requestId);
        return v.RequestSaved(requestId) ? res : Saving(res);
    }

    /// <summary>对外报的结果要等写进库：当场写成的原样返回，没有的回"还在写"</summary>
    private MoveResult IfSaved(VehicleRuntime v, MoveResult res) => _saves.Save(v) ? res : Saving(res);
    private static MoveResult Saving(MoveResult res) => res with { Outcome = CommitOutcome.InProgress, Message = res.Message + "；正在写库，写成后生效" };

    /// <summary>第②段（线程池）：只读草稿里的不可变输入算路；任何异常都折成失败结果，保证第③段消息一定会发</summary>
    private PlannedRoute PlanDetached(SubmitDraft d) {
        var b = d.Basis;
        try {
            return new PlannedRoute(_planner.Plan(_map, d.Model, d.TimingMultiplier, b.Start, b.StartTick, b.Height, b.Load,
                                                  d.Args.GoalCellIdx, b.View, _cfg, _dist, d.RouteId), null);
        } catch (Exception ex) {
            return new PlannedRoute(RouteDispatcher.FailedRoute(d.RouteId), ex.Message);
        }
    }

    /// <summary>
    /// 第③段（循环线程，"规划结果提交"消息）：解除规划在途 → 校验 → 提交 / 排队。
    /// 提交校验不符（规划依据过期 / 当前投影冲突）或两段之间入口前提已变 → 丢弃草稿，从现状同步重走一遍（allowRetry=false，最多一次）
    /// </summary>
    private async Task<MoveResult> SubmitFinishAsync(SubmitDraft d, PlannedRoute planned, bool allowRetry) {
        var a = d.Args; var v = d.V;
        if (!a.DryRun) v.PlanningInFlightCount = Math.Max(0, v.PlanningInFlightCount - 1);   // 规划在途计数减一，不会清掉同车另一次在途
        // 两段之间车被重置 / 重新注册（已不是同一个运行时对象）→ 规划结果作废
        if (!_vehicles.TryGetValue(a.RmsId, out var cur) || !ReferenceEquals(cur, v))
            return MoveResult.Refuse("车辆在规划期间已重置或重新注册，丢弃规划结果", requestId: d.ReqId);
        // 规划途中认领被关闭 / 请求被撤销：丢弃规划结果，请求按已取消结束
        if (!a.DryRun && _requests.Revoked(d.ReqId, d.Job) is string revoked) {
            if (v.Route != null) _permits.Reevaluate();   // 同下方防抖②：规划在途冻结的新增许可立即重评估
            if (d.ReqId != null) _requests.LedgerEnd(d.ReqId, RequestOutcome.Cancelled, null, revoked);
            return MoveResult.Refuse(revoked, requestId: d.ReqId);
        }
        // 规划器自检失败是程序缺陷——告警并按"搜索截断"处理（可重试，不当作可证不可达）
        if (planned.PlannerError is string err)
            Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 规划器自检失败，丢弃本次规划结果：{err}");
        var route = planned.Route with { Job = d.Job };
        MoveResult res;
        // 算路这一会儿别的车可能刚接了目标：会互相等死的在这里再查一次
        if (!a.DryRun && RingReject(v, a.GoalCellIdx) is { } ring) res = ring;
        else if (!route.Success) res = new MoveResult(false, null, route.FailReason, $"规划失败：{route.FailReason}");
        else if (a.DryRun)
            return new MoveResult(true, null, RouteFailReason.None, $"试算成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s（未提交）", RequestId: d.ReqId);
        else if (SubmitPreconditionBroken(v, a) is string broken) {
            if (allowRetry) return await SubmitSyncAsync(a, d.Job).ConfigureAwait(false);
            res = MoveResult.Refuse(broken);
        } else {
            // 新请求覆盖该车之前排队的请求（Pending = null）
            res = await _dispatch.CommitAndDispatchAsync(v, route, d.Basis, new CommitIntent(RoutePurpose.BusinessMove, v.Continuation, null, "派车")).ConfigureAwait(false);
            if (res.Outcome == CommitOutcome.ConflictNoSideEffect && allowRetry) return await SubmitSyncAsync(a, d.Job).ConfigureAwait(false);   // 提交校验不符 → 从现状重算
        }
        // 防抖②：作业车规划失败 / 提交被拒后立即重评估许可（规划在途冻结的是新增许可，不能让它等到下一拍）
        if (!res.Accepted && v.Route != null) _permits.Reevaluate();
        res = res with { RequestId = d.ReqId };
        // 规划失败按排队：只排"条件会变化"的失败（终点暂时被占、搜索 / 时域截断、被冻结车或停着的车挡住）；
        // 可证不可达（NoPath）重试也没用，直接返回
        // 两次提交复查都没过（算路这一会儿别的车又动了）也是走不了，一样排队
        if (!a.DryRun && !res.Accepted && (res.Outcome == CommitOutcome.ConflictNoSideEffect || res.FailReason is not (RouteFailReason.NoPath or RouteFailReason.None))) {
            _requests.SetPending(v, _requests.NewPending(a.GoalCellIdx, d.Job, res.FailReason));
            return IfSaved(v, res with { Queued = true, Message = res.Message + "，已排队，条件变化后自动重试" });
        }
        return res;
    }

    /// <summary>从现状同步重走一遍（循环内：入口校验 → 规划 → 提交），依据必然是最新的；沿用原请求号与定序键</summary>
    private async Task<MoveResult> SubmitSyncAsync(SubmitMoveRequest a, JobContext job) {
        var st = await SubmitBeginAsync(a, job).ConfigureAwait(false);
        if (st.Final is MoveResult done) return done;
        return await SubmitFinishAsync(st.Draft!, PlanDetached(st.Draft!), allowRetry: false).ConfigureAwait(false);
    }

    /// <summary>车在提升机口里，接了这个目标会和别的车互相等死：拒绝；不会为 null</summary>
    private MoveResult? RingReject(VehicleRuntime v, int goal) => _lifts.Ring(v, goal) is not int by ? null
        : MoveResult.Refuse($"车{v.RmsId} 在提升机口，要去的地方被车{by} 占着，车{by} 又要从车{v.RmsId} 这里过，两台会互相堵死，先不接") with { BlockedBy = by };

    private const string CannotReplace = "车进了层间线或轿厢还没出来，或上一次换的路线还没走完旧的已放行段";

    // 以实际准入或提交复查时的车态为准，人工移车提示操作者何时可重新提交。
    private static string? MoveStateRejection(VehicleRuntime v, SubmitMoveRequest request) => v.State switch {
        VehicleState.Idle or VehicleState.Working => null,
        VehicleState.Offline when request.Admission?.Authority == MoveAuthority.Manual =>
            $"车辆 {v.RmsId} 已离线，请检查车辆或模拟器连接，待上线并完成定位后重试",
        VehicleState.Locating when request.Admission?.Authority == MoveAuthority.Manual =>
            $"车辆 {v.RmsId} 正在定位，请等待定位完成后重试",
        _ => $"车处于 {v.State}，不能派任务"
    };

    /// <summary>第①段放行之后、第③段提交之前可能被其他消息改掉的入口前提（null = 仍成立）</summary>
    private string? SubmitPreconditionBroken(VehicleRuntime v, SubmitMoveRequest request) {
        if (MoveStateRejection(v, request) is string stateError) return stateError;
        if (v.CancelRequested) return "正在取消当前路线";
        if (v.Continuation != null) return "车在临时退让续程中";
        if (_state.RunState == SiteRunState.Recovering) return "场地恢复中";
        if (RouteDispatcher.CommitBlockedReason(v) is string blocked) return blocked;
        if (!_dispatch.CanReplace(v)) return CannotReplace;
        return null;
    }

    /// <summary>人工处置（投递进单写者收件箱，不阻塞调用线程）；在循环外面等写库有结果，没写成的在说明里讲清楚</summary>
    public async Task<ManualResult> ManualAsync(ManualCommand cmd) => await ManualSavedAsync(cmd, await StartManualAsync(cmd).ConfigureAwait(false)).ConfigureAwait(false);

    public Task<ManualResult> StartManualAsync(ManualCommand cmd) => RunAsync(() => ManualCoreAsync(cmd), cmd, "Manual");

    public async Task<ManualResult> ManualSavedAsync(ManualCommand cmd, ManualResult res) =>
        !res.Accepted || await SavedAsync(RmsOf(cmd), cmd is ManualCommand.RegisterAllPositions).ConfigureAwait(false) ? res
            : res with { Message = res.Message + "；没写进库，后台接着重写，写成后自动执行，不要重复点" };

    private static int? RmsOf(ManualCommand cmd) => cmd switch {
        ManualCommand.RegisterPosition c => c.RmsId,
        ManualCommand.ExitMaintenance c => c.RmsId,
        ManualCommand.EnterMaintenance c => c.RmsId,
        ManualCommand.CancelRoute c => c.RmsId,
        ManualCommand.ResumeRequest c => c.RmsId,
        _ => null,
    };

    private async Task<ManualResult> ManualCoreAsync(ManualCommand cmd) {
        _state.ChangeVersion++;   // 人工处置可能改变阻塞条件（如解除隔离），排队请求随之重试
        var res = ManualResult.Ok("已执行");
        switch (cmd) {
            case ManualCommand.QuarantineCell q: {
                _saves.SaveLease(_ledger.Quarantine(Resource.Cell(_map.LayerOf(q.CellIdx), q.CellIdx), _clock.UtcNow, q.Reason));
                Raise(AlarmLevel.Warning, AlarmKind.ManualAction, null, $"人工隔离 Cell{q.CellIdx}：{q.Reason}");
                // 已经放行的收不回来，车照样会开进这一格
                var coming = _vehicles.Values.Where(v => v.LastConfirmed.CellIdx != q.CellIdx && LiftZone.Under(v).Contains(q.CellIdx)).Select(v => v.RmsId).ToList();
                if (coming.Count > 0) res = ManualResult.Ok($"已执行；车 {string.Join("、", coming)} 已放行进这一格，请现场注意");
                break;
            }
            case ManualCommand.ReleaseQuarantine rq: {
                if (!_ledger.IsQuarantined(rq.CellIdx)) { res = ManualResult.No("该格没有隔离"); break; }
                // 解除前校验该格不在任何车的占用内
                var holder = _vehicles.Values.FirstOrDefault(v => v.OccupiedCells().Contains(rq.CellIdx));
                if (holder != null) {
                    Raise(AlarmLevel.Warning, AlarmKind.ManualAction, holder.RmsId, $"Cell{rq.CellIdx} 仍在车{holder.RmsId} 的占用内，拒绝解除隔离");
                    res = ManualResult.No($"Cell{rq.CellIdx} 仍在车{holder.RmsId} 的占用内，拒绝解除隔离");
                    break;
                }
                foreach (var l in _ledger.ReleaseQuarantine(Resource.Cell(_map.LayerOf(rq.CellIdx), rq.CellIdx))) _saves.SaveLease(l);
                Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, $"解除隔离 Cell{rq.CellIdx}");
                _permits.Reevaluate();
                break;
            }
            case ManualCommand.QuarantineResource qr: {
                _leases.ManualQuarantineFacility(qr.Resource, qr.Reason);   // 设施停用（坏桩、提升机检修）
                break;
            }
            case ManualCommand.ReleaseResourceQuarantine rr: {
                if (_leases.ManualReleaseFacility(rr.Resource)) _permits.Reevaluate();   // 设施恢复
                break;
            }
            case ManualCommand.RegisterPosition rp when _vehicles.TryGetValue(rp.RmsId, out var v): {
                // 人工登记位置（原子操作：校验 / 取消确认 / 清占用来源 / 按新位置释放资源 / 一次迁移到定位中）
                // 人工登记是唯一不需要停稳证据的结束方式（有附加冻结格、收尾中时也只认它）
                // 两段式——异步确认的车型返回"待确认"，确认事件到达后才提交
                res = await _life.ManualRegisterPositionAsync(v, rp.CellIdx, rp.Operator).ConfigureAwait(false);
                break;
            }
            case ManualCommand.RegisterAllPositions ra:
                res = await RegisterAllAsync(ra).ConfigureAwait(false);
                break;
            case ManualCommand.ExitMaintenance em when _vehicles.TryGetValue(em.RmsId, out var v): {
                res = _life.ManualExit(v, em.Operator);   // 只接受故障 / 维护车，带附加冻结格拒绝
                break;
            }
            case ManualCommand.EnterMaintenance enm when _vehicles.TryGetValue(enm.RmsId, out var v): {
                // 任何生命周期都可人工转维护（离线车转维护后仍保持不在线标志）；出待重评估清单由迁移入口统一做
                res = _life.ManualEnterMaintenance(v, enm.Reason, enm.Operator);
                break;
            }
            case ManualCommand.CancelRoute cr when _vehicles.TryGetValue(cr.RmsId, out var v):
                res = await CancelByHandAsync(v).ConfigureAwait(false);
                break;
            case ManualCommand.ResumeRequest rr when _vehicles.TryGetValue(rr.RmsId, out var v): {
                _requests.ResumeRequest(v);
                break;
            }
            default:
                res = ManualResult.No("车辆未注册或指令不支持");
                break;
        }
        return res;
    }

    /// <summary>
    /// 一键登记：每台车按自己最近上报的格走人工登记（同一条路径：校验 / 作废命令 / 结束路线 / 占用收成一格 / 释放资源）。
    /// 只处理需要登记的车：人工维护、离线、正常作业、正在动或处于手动、有排队请求的车跳过（见 BulkRegisterSkipReason）。
    /// 车 A 报的格可能还压在车 B 的旧占用里，B 登记后才腾出来：被拒的车在有进展时再试，直到一轮没有新成功
    /// </summary>
    private async Task<ManualResult> RegisterAllAsync(ManualCommand.RegisterAllPositions ra) {
        var todo = new List<VehicleRuntime>();
        var lines = new List<string>();
        int ok = 0, pending = 0, skip = 0;
        foreach (var v in _vehicles.Values.OrderBy(x => x.RmsId)) {
            if ((BulkRegisterSkipReason(v) ?? (ra.Moving?.Contains(v.RmsId) == true ? "车正在动或处于手动，停稳并切回自动后再登记" : null)) is { } reason) { lines.Add($"车{v.RmsId}：{reason}，跳过"); skip++; }
            else todo.Add(v);
        }
        var why = new Dictionary<int, string>();
        for (bool progress = true; progress && todo.Count > 0;) {
            progress = false;
            foreach (var v in todo.ToList()) {
                var r = await _life.ManualRegisterPositionAsync(v, v.LastReportedCell, ra.Operator, fromReport: true).ConfigureAwait(false);
                if (r.Accepted) { lines.Add($"车{v.RmsId}：{r.Message}"); if (r.Outcome == ManualOutcome.Pending) pending++; else ok++; todo.Remove(v); progress = true; }
                else why[v.RmsId] = r.Message;
            }
        }
        foreach (var v in todo) lines.Add($"车{v.RmsId}：{why[v.RmsId]}");
        string summary = $"一键登记：成功 {ok} 台，等待停稳确认 {pending} 台，失败 {todo.Count} 台，跳过 {skip} 台。" + string.Join("；", lines);
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, summary);
        return ok + pending > 0 ? ManualResult.Ok(summary) : ManualResult.No(summary);
    }

    /// <summary>人工取消这台车的路线、排队和续程；车在层间线、轿厢里的先记下，开出来以后再取消</summary>
    private async Task<ManualResult> CancelByHandAsync(VehicleRuntime v) {
        if (_lifts.CancelWaits(v)) {
            // 先记下，开出来以后由 RunHeldCancelsAsync 执行；内核自己叫它让路的那段没有业务可取消
            return RequestTracker.SlotRequestIds(v).ToList().Count(rid => _requests.MarkCancel(rid, "人工取消")) > 0
                ? ManualResult.Ok("车在层间线或轿厢里，等它开出来后自动取消") : ManualResult.No("车在层间线或轿厢里，请等它开出来再取消");
        }
        // 显式取消 = 取消原作业，续程、排队一并撤销
        RequestTracker.DeclareEndAll(v, RequestOutcome.Cancelled, "人工取消");   // 排队 / 续程里的请求立即结束；路线上的请求等路线终态（仍在槽里的声明随操作收尾丢弃）
        _requests.ClearContinuation(v, "显式取消原作业");
        _requests.SetPending(v, null);
        if (v.ReqProgress != null) _requests.SetReqProgress(v, null);   // 显式取消原作业，进展记账一并结束
        if (v.Route == null) return ManualResult.Ok("已执行");
        // 取消：停止签发新许可，等适配层回报 Cancelled + 停稳步后收回占用
        // 经取消属性的唯一入口——写进库（重启后不续跑、重发取消）再对外发取消；调用抛错只告警不中断
        const CancelMode mode = CancelMode.FinishCurrentSegment;
        await _routes.RequestRouteCancelAsync(v, mode, RouteStateCause.ManualCancel, $"人工取消（{mode}）", notifyAdapter: true).ConfigureAwait(false);
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"取消车{v.RmsId} 的路线（{mode}）");
        return ManualResult.Ok("已执行");
    }

    // ResetAll 只清内存、不清库；生产配置（AllowResetAll=false）下直接拒绝，防止内存与库变成两份、重启后复活旧占用
    public Task ResetAllAsync() {
        if (!_cfg.AllowResetAll)
            throw new InvalidOperationException("KernelConfig.AllowResetAll=false：生产模式禁止 ResetAll（它只清内存不清库）");
        return RunAsync(() => {
            _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _dist.Clear(); _journal.ClearAlarms(); _jams.Clear(); _guard.Clear();
            _requests.RestoreLedger(new KernelStoreSnapshot(Array.Empty<VehicleSnapshot>(), Array.Empty<Lease>()));   // 请求账本与 fence 随场地重置清空（只清内存，同 ResetAll 其它状态）
            _goods.Reset();
            _journal.ClearAudit();   // 审计事件随场地重置清空
            _ticks.ResetOrigin(); _state.RunState = SiteRunState.Running; _recovery.RecoveryStartTick = null; _state.ChangeVersion = 0; _liveness.RetriedVersion = -1;
            return Task.CompletedTask;
        }, name: "ResetAll");
    }

    // ==================== 快照 ====================

    /// <summary>构造只读快照（只在循环线程上、或实例关闭后不再有写者时调用；公开入口 Query 见 SiteRuntime.Loop.cs）</summary>
    private SiteSnapshot BuildSnapshot() {
        var vehicles = _vehicles.Values.OrderBy(v => v.RmsId).Select(ViewOf).ToList();
        var routes = _vehicles.Values.Where(v => v.Route != null)
            .Select(v => new RouteView(v.RmsId, v.Route!, v.RouteStatus, v.RouteState?.Cause, v.RouteState?.Intent, v.CancelPending)).ToList();
        return new SiteSnapshot(Now, _state.RunState, vehicles, routes, _ledger.All.ToList(), _jams.Edges, _journal.Alarms.ToList(),
                                _journal.AuditEvents.ToList(),   // 结构化审计事件
                                Interlocked.Increment(ref _snapshotVersion), _goods.Loaded());   // 快照版本号单调加一；关闭后多个线程可能同时直接构造，用原子加保证不重号
    }

    private bool IdleConfirmed(VehicleRuntime v) => v.State == VehicleState.Idle && Now - v.IdleAtTick <= 3;

    /// <summary>单车只读视图（快照与准入的车辆依据共用同一构造，保证策略侧与内核侧算出的依据指纹一致）</summary>
    private VehicleView ViewOf(VehicleRuntime v) => new VehicleView(
                v.RmsId, v.ModelId, v.State, v.LastConfirmed, v.Route?.RouteId, v.ConfirmedStep, v.GrantedStep,
                v.OccupiedCells().OrderBy(c => c).ToList(), v.HoldBlocker, v.DelayTicks, v.ReplanCount, v.Pending?.GoalCell,
                v.PendingReeval ? (DeferCause?)v.PendingCause : null,   // 待重评估细分原因对外可查
                v.Continuation?.GoalCell,                               // 临时退让续程的原终点（非空 = 对派车策略不算空闲）
                v.Freeze, v.CompletedReported && v.Route != null, v.IsClosing,   // 冻结原因 / 待终点确认 / 收尾中
                // 请求身份 / 业务完成证据 / 路线用途 / 待人工 / 无进展恢复次数 / 高度载货
                RequestTracker.CurrentRequestId(v), v.LastCompletedRequestId, v.Route?.Purpose, RequestTracker.IsManualRequired(v),
                v.Height, v.Load,
                v.Online, v.StateCause, v.StateSinceTick,   // 在线性与最近迁移原因 / 进入拍对外可查
                v.StateDetail, v.StateSinceUtc, v.OnlineSinceUtc, v.PendingRegistration?.Cell,   // 说明 / 进入 UTC / 失联时长 / 待确认登记
                // 取消中、最近一条已结束路线的结果、两种冻结独立可查
                v.CancelPending, v.Route == null ? v.RouteState?.RouteId : null, v.Route == null ? v.RouteState?.Status : null, v.DispatchUnknown,
                v.LastEndedRequestId, v.LastEndedOutcome,
                IdleConfirmed(v), v.IdleCarrying,
                // 只看货位：通道、站台口不记有货状态，货放在那里等车是正常的
                IdleConfirmed(v) && v.IdleCarrying == false && v.IdleGoodsAbove && _map.Cells[v.LastConfirmed.CellIdx].Type == CellType.Cell && !_goods.GetCell(v.LastConfirmed.CellIdx), v.IsStalled, _lifts.Inside(v),
                v.PositionUnsure ? v.LastReportedCell : null, v.LastReportedCell < 0 ? null : v.LastReportedCell,
                RequestTracker.SlotRequestIds(v).FirstOrDefault(id => id != RequestTracker.CurrentRequestId(v)));
}
