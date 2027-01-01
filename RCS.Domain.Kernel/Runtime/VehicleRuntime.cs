using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// 覆盖式重发后旧 Route 的残余占用（"覆盖时序"）：
/// 新 Route 第 0 步 = 旧 Route 的 GrantedStep 格；车要先把旧 Route 已许可的部分走完，
/// 这段 [Confirmed, Granted] 在车确认走到旧 Granted 之前一直算占用，不能因为换了 Route 就消失。
/// </summary>
internal sealed record ResidualRoute(Route Route, int Confirmed, int Granted);

/// <summary>
/// ②′ 两段式人工登记的待确认项：请求号（与适配层确认事件对应）、登记格、超时拍、操作人。
/// 待确认期间车已置"已请求取消"（不再签发、规划视图永久投影、对后车算阻塞方异常），占用与状态都不变
/// </summary>
/// <param name="MustMatchStopCell">登记格取自车的上报（不是人到现场填的）：确认时车已停到别的格就作罢，不按旧格登记</param>
internal sealed record PendingRegistration(string RequestId, int Cell, int DeadlineTick, string? Operator, bool MustMatchStopCell = false);

/// <summary>
/// 单车运行态。执行期占用 = Route 上第 ConfirmedStep ~ GrantedStep 步的格（步序水位）；只有单写者循环（SiteRuntime）能修改这里的字段。
/// 路线和水位、收尾、冻结三组外面只能读，要改就调本类对应的方法，相关的字段一起改，不会漏。
/// </summary>
internal sealed class VehicleRuntime {
    public required int RmsId;
    public required string ModelId;
    public required IVehicleAdapter Model;
    public double TimingMultiplier = 1.0;

    // 两维模型：生命周期 Life × 在线性 Online，两者正交分开存；只能经 VehicleLifecycle.Transit / SetOnline 写
    // （private set 由迁移入口通过 ApplyLife / ApplyOnline 改，其它代码只读）
    public VehicleLife Life { get; private set; } = VehicleLife.Locating;
    public bool Online { get; private set; }
    public VehicleStateCause StateCause { get; private set; } = VehicleStateCause.Registered;
    public int StateSinceTick { get; private set; }
    public DateTime StateSinceUtc { get; private set; }   // 进入时刻的 UTC（落库用：拍号原点跨重启会变）
    // 当前生命周期的进入说明（如"设备故障 E42"，自环 / 在线性变化不改）与在线性最近变化时刻（离线超时、失联时长）
    public string StateDetail { get; private set; } = "";
    public DateTime OnlineSinceUtc { get; private set; }
    internal void ApplyLife(VehicleLife life, VehicleStateCause cause, int tick, DateTime utc, string detail) {
        Life = life; StateCause = cause; StateSinceTick = tick; StateSinceUtc = utc; StateDetail = detail;
    }
    internal void ApplyOnline(bool online, DateTime sinceUtc) { Online = online; OnlineSinceUtc = sinceUtc; }

    // ==================== 写库（见 StoreQueue）====================
    public StoreSlot? Store;
    /// <summary>最近写成的那份快照。对外发的指令、放行、报的成功都看它：里面有了才发</summary>
    public VehicleSnapshot? Saved;
    // 上次写成以后变过的租约、请求账本行，随下一次写一起写
    public readonly Dictionary<Guid, Lease> UnsavedLeases = new();
    public readonly Dictionary<string, MoveRequestRecord> UnsavedMoves = new(StringComparer.Ordinal);

    /// <summary>写进库的放行步；路线还没写进去时是 0，没有路线是 -1</summary>
    public int SavedGrant => Route is not { } r ? -1 : Saved?.Granted is { } g && g.RouteId == r.RouteId ? g.Step : 0;
    /// <summary>有放行还没写进库：没告诉车，写成前不换路线、不放新的</summary>
    public bool GrantUnsaved => GrantedStep > SavedGrant;
    /// <summary>已经告诉车的放行步</summary>
    public int ToldGrant { get; private set; } = -1;
    /// <summary>把写进库的放行告诉车了：停滞从这一拍算起</summary>
    public void TellGrant(int tick) { ToldGrant = SavedGrant; LastGrantTick = tick; }

    /// <summary>已经换上、还没发给车的路线（等写进库）</summary>
    public string? UnsentRouteId;
    public bool RouteUnsent => UnsentRouteId is not null && Route?.RouteId == UnsentRouteId;
    /// <summary>已经要取消、还没发给车的路线（等写进库）</summary>
    public string? UnsentCancelId;
    /// <summary>人工取消时还没叫过梯、以后也不叫的路线：放行到了提升机口也能直接取消，见 LiftZone.CancelWaits</summary>
    public string? LiftNotCalledId;
    public bool CancelUnsent => UnsentCancelId is not null && Route?.RouteId == UnsentCancelId;

    /// <summary>这个请求有没有写进库（排队、续程，或路线上的）</summary>
    public bool RequestSaved(string requestId) => Saved is { } s
        && (s.Route?.Job?.RequestId == requestId || s.Pending?.Job.RequestId == requestId || s.Continuation?.Job.RequestId == requestId);

    // 待适配层确认的人工登记（②′ 两段式）；不落库：崩溃后需重新登记，占用保持
    public PendingRegistration? PendingRegistration;
    // 重建时库里写组为"不在线"的离线起点；恢复超时置离线时沿用它，离线超时跨重启连续计
    public DateTime? RestoredOfflineSinceUtc;
    // 执行器已报"换层结束"（写过出车完成 6）的提升机编号：提升机租约要等它报了才释放（不落库：重启后由人工删除 / 完成换层指令组或人工登记兜底）
    public readonly HashSet<int> LiftsReleased = new();
    /// <summary>最近一条请求是去取放货的：它的认领。认领没关、车还在通道里，通道就一直归它（取放货时车没有路线）。不落库，重启时按请求账本补</summary>
    public (string JobId, long ClaimVersion)? ServiceClaim;

    /// <summary>
    /// 对外状态投影：定位中 + 不在线 = 离线；可调度 + 有路线 = 作业中、无路线 = 空闲（由路线派生，单一真源）；
    /// 故障 / 维护不论在线性。全内核按它读
    /// </summary>
    public VehicleState State => VehicleStateRules.Project(Life, Online, Route != null);   // 投影规则只在 VehicleStateRules 一处

    // ==================== 路线和水位 ====================
    // 最后确认位姿（"最后确认"不是"实时"）
    public Pose LastConfirmed { get; private set; } = null!;
    public int ConfirmedAtTick { get; private set; }
    // 最近一次告诉车新放行的拍：停滞计时从"有许可且该走"那一刻算起，避免长时间挂起后一拿到许可就被误判停滞
    public int LastGrantTick { get; private set; }
    // 活跃 Route 与步序水位；无活跃 Route 时两者为 -1
    public Route? Route { get; private set; }
    public int ConfirmedStep { get; private set; } = -1;
    public int GrantedStep { get; private set; } = -1;
    public ResidualRoute? Residual { get; private set; }

    /// <summary>把车放到这个位姿（注册、重建、人工登记），路线和计时不动</summary>
    public void PlaceAt(Pose pose) => LastConfirmed = pose;
    /// <summary>车报了位置但没往前走：只刷新确认时刻</summary>
    public void TouchConfirmed(int tick) => ConfirmedAtTick = tick;
    /// <summary>停滞从这一拍重新计时</summary>
    public void RestartStallTimer(int tick) => ConfirmedAtTick = LastGrantTick = tick;
    /// <summary>确认走到当前路线第 step 步</summary>
    public void ConfirmStep(int step, int tick) {
        ConfirmedStep = step; LastConfirmed = Route!.Poses[step]; ConfirmedAtTick = tick;
        LastGrantTick = Math.Max(LastGrantTick, tick);
    }
    /// <summary>确认走到旧路线残余段第 step 步</summary>
    public void ConfirmResidual(int step, Pose pose, int tick) {
        Residual = Residual! with { Confirmed = step }; LastConfirmed = pose; ConfirmedAtTick = tick;
    }
    /// <summary>许可放到第 step 步；写进库以后才告诉车（TellGrant）</summary>
    public void Grant(int step) => GrantedStep = step;
    /// <summary>换上新路线，从第 0 步开始，重新等 Completed。keepOld = 旧路线已许可的部分还没走完，转成残余</summary>
    public void StartRoute(Route route, bool keepOld, int tick) {
        if (keepOld) Residual = new ResidualRoute(Route!, ConfirmedStep, GrantedStep);
        Route = route; ConfirmedStep = GrantedStep = ToldGrant = 0; LastGrantTick = tick; CompletedReported = false;
    }
    public void DropResidual() => Residual = null;
    /// <summary>路线结束，车停在 stopPose（残余由 DropResidual 单独清）</summary>
    public void EndRoute(Pose stopPose) {
        LastConfirmed = stopPose; Route = null; ConfirmedStep = GrantedStep = ToldGrant = -1; CompletedReported = false;
    }
    /// <summary>重启重建：接回库里的路线和水位</summary>
    public void ResumeRoute(Route route, int confirmed, int granted) {
        Route = route; ConfirmedStep = confirmed; GrantedStep = ToldGrant = granted; LastConfirmed = route.Poses[confirmed];
    }
    /// <summary>重启重建：接回库里的残余；残余没走完，车还在残余上</summary>
    public void ResumeResidual(ResidualRoute residual) { Residual = residual; LastConfirmed = residual.Route.Poses[residual.Confirmed]; }

    // 排序基准：所有通过 F1 的事件都把它推到自己的排序键（含未确认事件、任何车辆状态）；随位置组落库，重启随位置组恢复；
    // 兼容口径（未声明会话号）上线只清序号维；人工登记位置整体重置。只在 ExecutionTracker.Position.cs 改
    public PositionOrderKey OrderBasis = PositionOrderKey.Empty;
    // 连续回退计数（F1 丢弃 +1，通过 F1 清零）与"本轮已告警"标志，不落库
    public int OrderRegressionStreak;
    public bool OrderRegressionAlarmed;
    // 违约告警限流：本轮已告警过的违约原因（收到合格事件后清空 = 新一轮）；不落库
    public readonly HashSet<string> ViolationAlarmed = new();
    // 各类非常规结果的累计次数（审计 Count 字段），不落库
    public readonly Dictionary<PositionEventOutcome, long> PositionOutcomeCounts = new();

    // 路线状态记录（八态 + 原因 + 收尾意图 + 取消属性 + 进入时刻），只能经 RouteLifecycle.cs 的唯一入口写（ApplyRouteState）。
    // 有活跃路线时 = 该路线的当前状态；路线结束后保留其终态记录（"最近一条路线结果"，快照 / 重启去重用）；从未有过路线为 null
    public RouteStateRecord? RouteState { get; private set; }
    public int RouteStateSinceTick { get; private set; }
    internal void ApplyRouteState(RouteStateRecord? s, int tick) { RouteState = s; RouteStateSinceTick = tick; }
    // 只读投影；无路线时为最近终态，从未有路线为 Planned
    public RouteStatus RouteStatus => RouteState?.Status ?? RouteStatus.Planned;

    // 当前活跃作业的上下文就是当前路线带的 Job（随路线落库），不在车上另存一份。新请求排队不改它（排队请求带自己的键），让行与牺牲车选择用它，普通重试 / 续程用各自请求的键
    public JobContext? ActiveJob => Route?.Job;

    // 本车当前的高度 / 载货状态，规划时作为本次搜索的固定输入；变化时规划代次加一，在途的旧规划结果不得提交。
    // 来源 = 适配层遥测 VehicleTelemetry.Load / Height（回放在取放货完成时上报），同步落库，重启随车重建（载货补全）
    public HeightState Height = HeightState.Low;
    public LoadState Load = LoadState.Empty;

    /// <summary>送货途中（路线、排队或续程是送货的）：一律按载货，不看车报的有货信号</summary>
    public bool Delivering => (Route?.Job ?? Pending?.Job ?? Continuation?.Job)?.Loaded == true;

    // 规划代次：车辆状态、路线、已许可步、高度载货任一变化时加一；提交时与规划依据不符即丢弃重算
    public long Generation;

    // 牺牲车环内可见性豁免——只绑定这条新路线：规划 / 提交时已排除这些环内车的失真软窗，判据② 与计划等待点保护
    // 也暂不对它们让行；本车在这条路线上的有效确认水位从第 0 步前推后解除，换路线 / 结束时清除
    public (string RouteId, IReadOnlySet<int> RmsIds)? YieldExempt;

    // 越界上报格等附加冻结格（判据⑦：上报格与原范围都封）
    public readonly HashSet<int> ExtraCells = new();

    // 车尾格：车头确认到达第 s 步时，车尾可能还压着进入该步动作占过的格。
    // 它是车辆记录上的字段，与路线无关；确认换格时替换，同格步保持不变，停稳/完成/人工登记清空。
    public readonly HashSet<int> TailCells = new();

    // 当前挂起：被谁挡（等待图由它派生）
    public PermitBlocker? HoldBlocker;

    // 待重评估（Defer / 位置型截断）。与 HoldBlocker 互斥：没有"谁挡我"，不进等待图、不设挂起计时；
    // 每拍重算，停在许可末端超过 PendingReevalTimeoutTicks 拍告警一次。PendingAlarmTick 用于告警限流
    public bool PendingReeval;
    public int PendingSinceTick;
    public DeferCause PendingCause;   // 细分原因（规划在途 / 下发未确认 / 无软预约窗口 / 位置型截断）
    public int PendingAlarmTick;

    // Defer 条件 1/2：规划在途（规划请求已发出、结果未出）、下发未确认（已下发、适配层还没回 Accepted/Executing/位置）
    // 规划在途用计数：同一辆车可能有两次提交同时在线程池规划，归零才算没有在途
    public int PlanningInFlightCount;
    public bool PlanningInFlight => PlanningInFlightCount > 0;
    public bool DispatchUnconfirmed;

    // 投影顺延量，每拍更新
    public int DelayTicks;

    // 重规划计数（只做统计）
    public int ReplanCount;
    /// <summary>最近几次临时退让的拍（算退让负担用，只在内存）</summary>
    public readonly List<int> EvadedAtTicks = new();
    /// <summary>正在退让：堵在哪个路段、从哪一拍开始（避让统计用，只在内存）</summary>
    public (int Segment, int Tick)? EvadeSince;
    // 当前业务请求的进展记账（按 RequestId 绑定，随临时退让 / 续程 / 重启不变；null = 没有未结束的请求）
    public RequestProgressRecord? ReqProgress;
    // 最近一次"业务移动在原目标完成"的请求身份，供业务判移动段完成
    public string? LastCompletedRequestId;
    // 请求生命周期唯一出口：上次内核操作收尾时本车执行槽（路线 / 排队 / 续程）持有的请求号；
    // 本次操作里写入点声明的结局提示（请求号 → 结局、路线号、说明；操作收尾即清）；墓碑 = 最近一个已结束请求的号与结局（随车写库，重启读回来，同 LastCompletedRequestId）
    public HashSet<string> HeldRequests { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (RequestOutcome Outcome, string? RouteId, string Detail)> EndHints { get; } = new(StringComparer.Ordinal);
    public string? LastEndedRequestId;
    public RequestOutcome? LastEndedOutcome;
    // 车辆级提交版本（每次原子写组加一，重启从库里接着编）
    public long CommitVersion;
    // 当前待发命令（随写组落库；发送 / 未知 / 接受时更新）
    public DispatchCommandRecord? Command;
    // 排队 / 续程定时重试的下一拍（场地没变化时也按节拍重试），以及每拍"同一请求最多试一次"的去重
    public int NextRetryTick;
    public int LastTrialTick = int.MinValue / 2;
    /// <summary>上次重试没得出结论（这一拍已经试过、库出错、算的时候跨了拍）：场地没再变化也接着试，不受定时重试次数限制</summary>
    public bool RetryOwed;
    /// <summary>上次重试没算出路时的场地变化版本号；场地没再变，就是现在也没有路</summary>
    public long NoWayVersion = -1;

    public double BatteryPercent = 100;

    // 已请求取消：不再签发新许可，等适配层回报 Cancelled + 停稳步。
    // 派生量：活跃路线带取消属性（随位置组落库、跨重启保持），或有待适配层确认的人工登记。
    public bool CancelPending => Route != null && RouteState?.CancelMode != null;
    public bool CancelRequested => CancelPending || PendingRegistration != null;
    // 在等停稳证据（收尾中或取消中）——收尾滞留 / 取消滞留同一套计时（ClosingSinceTick）与处置
    public bool AwaitsStopEvidence => IsClosing || CancelPending;
    /// <summary>路线正常执行中（规则见 RouteStateRules.IsRunning）</summary>
    public bool RouteRunning => RouteStateRules.IsRunning(RouteStatus, RouteState?.CancelMode);

    // 排队待重试的移动请求（规划失败按统一优先序重新排队）；同一车只保留最新一条。
    // 带原作业上下文（完整定序键），经 RequestTracker.SetPending 同步落库
    public PendingRecord? Pending;

    // 临时退让的续程请求——单独一槽、优先于 Pending；
    // 临时路线结束后按排队规则重规划到原终点；业务再次提交不覆盖也不撤销，只有显式取消原作业 / 人工登记位置才撤销
    public ContinuationRecord? Continuation;

    // 整行单车快照的版本：每次开始写加一，重启从库里接着编
    public long SnapshotVersion;
    // 冻结前对外状态（只供展示）、最近一次状态变化的记录（原因、时刻、操作人）
    public VehicleState StateBeforeFreeze = VehicleState.Unregistered;
    public VehicleStateRecord? StateRecord;

    // ==================== 冻结 ====================
    // 新增许可冻结的独立原因——DispatchUnknown（下发结果未知，同号重发）/ PersistFault（写库没写成，一直在重写，状态在 StoreSlot 里）。
    // 冻结只挡新增许可与新提交，不撤销已获许可。两种可同时成立、各自解除；对外 Freeze 为投影：写库没写成优先
    public bool DispatchUnknown { get; private set; }
    public int DispatchUnknownSinceTick { get; private set; }
    public int DispatchRetryTick { get; private set; }
    public StoreFreeze? Freeze => Store?.Failing == true ? StoreFreeze.PersistFault : DispatchUnknown ? StoreFreeze.DispatchUnknown : null;

    /// <summary>下发结果未知：从 tick 起冻结，到 retryTick 按同一路线号重发</summary>
    public void FreezeDispatch(int tick, int retryTick) { DispatchUnknown = true; DispatchUnknownSinceTick = tick; DispatchRetryTick = retryTick; }
    public void RetryDispatchAt(int tick) => DispatchRetryTick = tick;
    public void UnfreezeDispatch() => DispatchUnknown = false;

    // ==================== 收尾 ====================
    // 已收到当前路线的 Completed，但完成判据（c*=G=末步、无残余、无附加冻结格）还没满足——"待终点确认"，每次确认后重查
    public bool CompletedReported { get; private set; }
    public void MarkCompleted() => CompletedReported = true;

    // 收尾中 = 路线已失败 / 拒绝 / 取消（或下发重发超时），还没有有效停稳证据；占用保持，只等停稳证据或人工登记
    public bool IsClosing => Route != null && RouteStatus == RouteStatus.Closing;

    // 收尾滞留计时：进入收尾中的拍（之后每次有效确认推进刷新——"一直不动"才计），
    // 以及是否已经发过"要求补报停稳步"告警（每次进入收尾只发一次）
    public int ClosingSinceTick { get; private set; }
    public bool ClosingEvidenceRequested { get; private set; }
    /// <summary>收尾 / 取消滞留从这一拍重新计时</summary>
    public void RestartStopTimer(int tick) { ClosingSinceTick = tick; ClosingEvidenceRequested = false; }
    public void MarkClosingEvidenceRequested() => ClosingEvidenceRequested = true;
    // 完成滞留：已向适配层要过终态的路线号，每条路线只要一次
    public string? FinishEvidenceRouteId { get; private set; }
    public void MarkFinishEvidenceRequested(string routeId) => FinishEvidenceRouteId = routeId;

    // 已被覆盖式重发替换的旧路线（最近几条）：路线号 + 替换瞬间的已许可步（= 新路线第 0 步）。
    // 旧路线的停稳步可能在残余已走完 / 根本没生成残余（G=C）之后才到——停稳步承诺覆盖该车全部后续命令（含已收下的新路线），
    // 不能因为"路线号对不上"就静默丢弃，要据此判断新路线是否已在适配层作废
    public readonly List<(string RouteId, int GrantedAtReplace)> SupersededRoutes = new();

    // 占用无法按计划预计释放的车——冻结车、收尾中、已请求取消（停在许可末端后不再走），规划视图里一律按 [当前拍, Forever) 投影
    // 停滞未动、重启后等空闲、和别的车占了同一格的车同样预计不了何时释放
    public bool HoldsIndefinitely => IsFrozen || IsClosing || CancelRequested || IsStalled || AwaitsIdle || Overlap is not null;

    /// <summary>和哪台车占了同一格、是哪一格（每拍查一次，见 LivenessMonitor.CheckInvariants）：分开以前不放行、不换路线、不派单</summary>
    public (int RmsId, int Cell)? Overlap;

    /// <summary>重启前带着路线的车：执行器里已没有这条路线，不续跑、不重规划，等空闲证据后按实际位置登记、作业重新派；路线结束即自动失效</summary>
    public bool AwaitIdleAfterRestart;
    public bool AwaitsIdle => AwaitIdleAfterRestart && (Route != null || Residual != null);

    /// <summary>停滞标记（路线号 + 当时的确认步 / 许可步）：车一推进、换路线或拿到新许可就自动失效</summary>
    public (string RouteId, int Confirmed, int Granted)? StallMark;
    public (string RouteId, int Confirmed, int Granted)? ProgressMark =>
        Residual is { } rs ? (rs.Route.RouteId, rs.Confirmed, rs.Granted) : Route is { } rt ? (rt.RouteId, ConfirmedStep, GrantedStep) : null;
    public bool IsStalled => StallMark is { } m && m == ProgressMark;

    /// <summary>车最近一次报“正在行驶”的拍</summary>
    public int MovingAtTick = int.MinValue / 2;
    /// <summary>读到过已放行范围以外的格（在 ExtraCells 里先占着）、还没又读到路线上的：不放行、不换路线，以车下次报的位置为准</summary>
    public bool PositionUnsure => Life == VehicleLife.Schedulable && ExtraCells.Count > 0;
    /// <summary>断线了、还没满 3 分钟，没报过警</summary>
    public bool OfflineUntold;

    /// <summary>最近一次空闲证据的拍与当时带货情况（null = 说不清）</summary>
    public int IdleAtTick = int.MinValue / 2;
    /// <summary>车最近一次上报的格（全局格号，迟到的旧事件不算）；-1 = 本次运行还没收到。只在内存，一键登记按它登记</summary>
    public int LastReportedCell = -1;
    public bool? IdleCarrying;
    /// <summary>最近一次空闲证据里车上方有没有货（不管托板高低）</summary>
    public bool IdleGoodsAbove;
    /// <summary>做作业时出问题、靠自动恢复解开的连续次数：到上限转人工；走完一段路线或人工处置后清零</summary>
    public int IdleRecoverCount;
    /// <summary>刚失败的路线所属作业（作业可能已先回池，车上看不到了）；自动恢复或走完一段后清掉</summary>
    public string? FailedJob;
    /// <summary>本次故障期间被人切过手动：切回自动后的恢复不计次数</summary>
    public bool SwitchedManual;


    /// <summary>停在路上等：有挂起原因，走到了许可末端，手里没有还能走的步。跟着走的车不算；收尾中、已请求取消的不算</summary>
    public bool IsHalted => State == VehicleState.Working && HoldBlocker != null && !IsClosing && !CancelRequested && !HasUnwalkedGrant && !HasUnwalkedResidual;

    /// <summary>停在站台口外，等站台能取 / 能放</summary>
    public bool WaitsPort => IsHalted && HoldBlocker!.Reason == WaitReason.PortClosed;

    // 冻结态：离线 / 定位中 / 故障 / 维护——占用不再变化，规划期投影为 [当前拍, Forever)
    // 冻结 = 非（可调度且在线）
    public bool IsFrozen => !(Life == VehicleLife.Schedulable && Online);

    /// <summary>执行期占用 =
    /// 水位占用（第 ConfirmedStep 步的格 ∪ ⋃ Footprint(s), s∈(ConfirmedStep,GrantedStep]）
    /// ∪ 车尾格 ∪ 残余占用 ∪ 附加冻结格；无 Route 时为最后确认格 ∪ 车尾格 ∪ 残余 ∪ 冻结格。</summary>
    public HashSet<int> OccupiedCells() {
        var set = new HashSet<int>();
        if (Route != null && ConfirmedStep >= 0) Add(Route, ConfirmedStep, GrantedStep);
        else set.Add(LastConfirmed.CellIdx);
        set.UnionWith(TailCells);
        if (Residual is { } old) Add(old.Route, old.Confirmed, old.Granted);
        set.UnionWith(ExtraCells);
        return set;

        void Add(Route r, int confirmed, int granted) {   // 已确认步的格 + 之后到已许可步各步动作的占格
            set.Add(r.Poses[confirmed].CellIdx);
            for (int s = confirmed + 1; s <= granted && s < r.Poses.Count; s++) set.UnionWith(FootprintOf(r, s));
        }
    }

    /// <summary>第 s 步动作的占格（直行/换向 = {上一步格, 本步格}，其余 = {本步格}）</summary>
    public List<int> FootprintOf(Route r, int s) {
        if (s <= 0 || s >= r.Poses.Count) return new List<int> { r.Poses[Math.Clamp(s, 0, r.Poses.Count - 1)].CellIdx };
        var action = r.Actions[s] ?? new MoveAction(MoveKind.MoveStraight);
        return Model.Footprint(r.Poses[s - 1], r.Poses[s], action).ToList();
    }

    /// <summary>确认到达第 s 步时更新车尾格。
    /// 模式：AlwaysOn/ AlwaysOff / CrossAxisMovingOnly（仅目标格轴=Cross 且仍在行进时算）。</summary>
    public void UpdateTailCells(Route r, int s, bool hasMoreGranted, TailCellMode mode) {
        // CrossAxisMovingOnly：停在段尾等许可、或在母轨道直行时车尾空
        if (mode == TailCellMode.AlwaysOff || s <= 0 || s >= r.Poses.Count
            || mode == TailCellMode.CrossAxisMovingOnly && (!hasMoreGranted || r.Poses[s].Axis == TravelAxis.Main)) { TailCells.Clear(); return; }
        int cur = r.Poses[s].CellIdx, prev = r.Poses[s - 1].CellIdx;
        if (cur == prev) return;                                            // 同格步（等待/原地）车尾格不变
        TailCells.Clear();
        foreach (var c in FootprintOf(r, s)) if (c != cur) TailCells.Add(c); // Footprint − {第 s 步的格}
    }

    /// <summary>
    /// 有效确认步 c*：从第 ConfirmedStep 步起，连续与它同格、且占格只有本格的步中，
    /// 不超过 GrantedStep 的最后一步。原地换向 / 等待这类不换格的步位置事件推不动，用 c* 判"走到许可末端"。无路线返回 -1
    /// </summary>
    public int EffectiveConfirmedStep() => Route is { } r && ConfirmedStep >= 0 ? EffectiveStep(r, ConfirmedStep, GrantedStep) : -1;

    /// <summary>c* 统一口径——从第 c 步起，连续与它同格、且占格只有本格的步中不超过 g 的最后一步（当前路线与残余路线共用）</summary>
    public int EffectiveStep(Route r, int c, int g) {
        int cell = r.Poses[c].CellIdx, s = c;
        while (s + 1 <= g && s + 1 < r.Poses.Count && r.Poses[s + 1].CellIdx == cell
               && FootprintOf(r, s + 1).All(x => x == cell)) s++;
        return s;
    }

    /// <summary>
    /// 已完成步校验：s ∈ (c, g] 且第 c 步到第 s 步全部同格（占格可含别的格，如伸叉取放——这正是 c* 不计、
    /// 要靠已完成步推进的那类步）。当前路线与残余共用；完成进度视同"已完成步 = 末步"
    /// </summary>
    public static bool IsValidCompletedStep(Route r, int c, int g, int s) {
        if (c < 0 || s <= c || s > g || s >= r.Poses.Count) return false;
        int cell = r.Poses[c].CellIdx;
        for (int i = c + 1; i <= s; i++) if (r.Poses[i].CellIdx != cell) return false;
        return true;
    }

    /// <summary>当前路线"走到第 s 步"（完成判据用）：c* ≥ s，或 s 作为已完成步能通过校验</summary>
    public bool ReachedStep(int s) => Route is { } r && ConfirmedStep >= 0
        && (EffectiveConfirmedStep() >= s || s == ConfirmedStep || IsValidCompletedStep(r, ConfirmedStep, GrantedStep, s));

    /// <summary>残余路线的有效确认步，无残余返回 -1</summary>
    public int EffectiveResidualStep() => Residual is { } rs ? EffectiveStep(rs.Route, rs.Confirmed, rs.Granted) : -1;

    /// <summary>当前路线还有未走完的许可（g &gt; c*）；停滞检测 / 收尾滞留 / 完成判据共用</summary>
    public bool HasUnwalkedGrant => Route != null && ConfirmedStep >= 0 && GrantedStep > EffectiveConfirmedStep();

    /// <summary>残余路线还有未走完的许可（残余 g &gt; 残余 c*）</summary>
    public bool HasUnwalkedResidual => Residual is { } r && r.Granted > EffectiveResidualStep();

    /// <summary>旧路线还没走完的那段（残余）预计还要走几拍；没有残余 = 0</summary>
    public int ResidualTicks => Residual is { } rs ? PlannedArrival(rs.Route, rs.Granted) - PlannedArrival(rs.Route, rs.Confirmed) : 0;

    /// <summary>计划到达第 i 步的拍：第 0 步取窗口起点，其余取上一步窗口的终点（上一步窗口到"到达本步"为止）</summary>
    public static int PlannedArrival(Route r, int i) => i <= 0 ? r.Reservations[0].FromTick : r.Reservations[i - 1].ToTick;
}
