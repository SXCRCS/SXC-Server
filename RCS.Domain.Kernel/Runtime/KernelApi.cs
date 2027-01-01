using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;


// 内核对外 API。界面 / WCS 只依赖这里的类型，
// 预约表、水位、资源账本都不对外暴露，只通过只读快照 SiteSnapshot 查看。

/// <summary>提交移动请求的结果</summary>
// Queued=true 表示本次规划没成功，但请求已由内核排队，条件变化后按统一优先序自动重试
// Outcome 区分"确定无副作用"与"有副作用 / 结果不明"，调用方据此决定能否换候选；RequestId = 本次请求的身份
public record MoveResult(bool Accepted, string? RouteId, RouteFailReason FailReason, string Message, bool Queued = false,
                         CommitOutcome Outcome = CommitOutcome.NotCommitted, string? RequestId = null,
                         int? BlockedBy = null)   // 因为会和这台车在提升机口互相堵死而拒绝
{
    /// <summary>不受理或没提交成（不是规划失败）</summary>
    internal static MoveResult Refuse(string message, string? requestId = null, CommitOutcome outcome = CommitOutcome.NotCommitted, bool queued = false) =>
        new(false, null, RouteFailReason.None, message, queued, outcome, requestId);
}

/// <summary>
/// 一次提交的结果分型（不能只看 Accepted=false）：
/// NotCommitted = 没走到提交（规划失败 / 试算 / 被冻结挡住），无副作用；ConflictNoSideEffect = 提交复查或最终停靠检查拒绝，确定无副作用，可换候选；
/// Committed = 已写进库且发送调用正常返回；DispatchUnknown = 已写进库但发送抛异常（可能已送达），本轮停止，同号重发对账
/// </summary>
// InProgress = 还没有结论：同号请求正在规划途中；内存里已经定了、还在写库（写成后自动生效）；路线号还没取到。不是拒绝，调用方按请求号再问
public enum CommitOutcome { NotCommitted, ConflictNoSideEffect, Committed, DispatchUnknown, InProgress }

/// <summary>
/// 移动请求的准入信息（随提交消息进循环，与登记、接收同一时刻核对）。
/// PayloadHash = 请求内容摘要（同号不同内容 → IdempotencyConflict；null 不比较）；三项依据为 null 表示不校验（人工移车）。
/// ExpectedVehicleBasis = 下决策时该车的依据指纹（VehicleBasis.Of），内核按当前车辆视图重算比对
/// Service = 到位后要取放货：认领关闭前车所在的通道一直归它
/// </summary>
public sealed record MoveAdmission(MoveAuthority Authority, string? PayloadHash = null, int Segment = 0,
                                   long? ExpectedBuildId = null, long? ExpectedConfigVersion = null, long? ExpectedVehicleBasis = null,
                                   bool Service = false) {
    /// <summary>人工移车：不要求认领、不校验依据</summary>
    public static MoveAdmission Manual { get; } = new(MoveAuthority.Manual);
}

/// <summary>
/// 按请求号查询的结果（只给事实，不做 RequestState 分类——分类由策略层 RequestProgressRules 做，依赖方向保持 策略 → 内核）。
/// Known = 账本里有这条请求；Planning = 正在线程池规划、结果未提交；Vehicle = 该请求所属车的当前视图（判是否仍被槽位持有、收尾中等）；
/// Saving = 现在这个样子还没写进库，先不要当真
/// </summary>
public sealed record KernelRequestStatus(string RequestId, bool Known, MoveRequestState State, string? Reason, RequestOutcome? Outcome,
                                         string? RouteId, string? Detail, bool CancelRequested, bool Planning, VehicleView? Vehicle, bool Saving = false);

/// <summary>
/// 车辆依据指纹：决策所依据的本车状态（位姿 / 路线 / 水位 / 可派状态 / 请求 / 冻结 / 收尾 / 高度载货）的稳定 64 位摘要。
/// 策略快照把它作为车辆代次，内核在提交准入时按当前视图重算比对，不一致 = 依据过期。
/// 用 FNV-1a 而不是 string.GetHashCode（后者每个进程随机化，不能落库、不能回放）
/// </summary>
public static class VehicleBasis {
    public static long Of(VehicleView v) {
        // 按不变文化格式化，指纹不随服务器区域设置变化
        string fp = string.Join("|", new object?[] { v.State, v.LastConfirmed, v.RouteId, v.ConfirmedStep, v.GrantedStep, v.PendingGoal, v.ContinuationGoal,
                                                     v.RequestId, v.Freeze, v.Closing, v.ManualRequired, v.Height, v.Load }
                                     .Select(o => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture)));
        ulong h = 14695981039346656037UL;
        foreach (char c in fp) { h ^= c; h *= 1099511628211UL; }
        return (long)(h & 0x7FFF_FFFF_FFFF_FFFFUL);   // 取非负，0 留给"没有依据"
    }
}

/// <summary>单车只读视图：车辆状态、水位、当前占用、挂起原因</summary>
public record VehicleView(
    int RmsId,
    string ModelId,
    VehicleState State,
    Pose LastConfirmed,
    string? RouteId,
    int ConfirmedStep,          // 无活跃 Route 时为 -1
    int GrantedStep,            // 无活跃 Route 时为 -1
    IReadOnlyList<int> OccupiedCells,   // 执行期占用 = 已确认步 ~ 已许可步的格
    PermitBlocker? HoldBlocker,         // 当前挂起原因（没有挂起为 null）
    int DelayTicks,                     // 投影顺延量
    int ReplanCount,
    int? PendingGoal = null,            // 排队待重试的目标格（规划失败后内核自动重试）
    DeferCause? PendingCause = null,    // 在待重评估清单里时的细分原因（不在清单为 null）；
                                        // HoldBlocker 与 PendingCause 都为 null 却拿不到许可 = 场地非运行 / 车非作业 / 收尾中
    int? ContinuationGoal = null,       // 临时退让续程的原终点；非空时即使状态为空闲也不算空闲（派车策略不得派它），
                                        // 临时路线结束不代表作业完成，内核会自动续程到这里
    StoreFreeze? Freeze = null,         // 新增许可被冻结的原因（null = 未冻结）；已获许可不撤销
    bool AwaitingFinalConfirm = false,  // Completed 已到、还没确认到末步（或残余未走完 / 有附加冻结格），先记账等重查
    bool Closing = false,               // 收尾中——路线已失败 / 拒绝 / 取消，但还没有有效停稳证据，占用保持不释放
    string? RequestId = null,           // 当前未结束的业务请求身份（活跃路线 / 排队 / 续程里的那一个；临时退让期间仍是原请求）
    string? LastCompletedRequestId = null,   // 最近一次"业务移动在原目标完成"的请求身份——业务判移动段完成看它，不看临时路线的 Completed
    RoutePurpose? RoutePurpose = null,  // 当前路线用途（临时退让 / 业务移动 / 授权移位）
    bool ManualRequired = false,        // 重启核对对不上：停止自动处理，等车报空闲或人工恢复（请求与占用都保留）
    HeightState Height = HeightState.Low,    // 本车当前顶升高度 / 载货（规划与避让候选的固定输入）
    LoadState Load = LoadState.Empty,
    // 两维模型对外可查：在线性（故障 / 维护车也带）、最近一次生命周期迁移的原因与进入拍（处置界面用）
    bool Online = true,
    VehicleStateCause? StateCause = null,
    int StateSinceTick = 0,
    // 处置界面：迁移说明（如"设备故障 E42"）、进入时刻 UTC（持续时长跨重启连续）、
    // 在线性最近变化时刻（离线车的失联时长）、待适配层确认的人工登记格（null = 无）
    string? StateDetail = null,
    DateTime? StateSinceUtc = null,
    DateTime? OnlineSinceUtc = null,
    int? PendingRegisterCell = null,
    // 已请求取消（活跃路线的取消属性，跨重启保持）；最近一条已结束路线的路线号与终态（无活跃路线时有值）；
    // 下发结果未知（与 Freeze 独立：落库待对账同时成立时 Freeze 显示 PersistFault，这里仍为 true）
    bool CancelPending = false,
    string? LastRouteId = null,
    RouteStatus? LastRouteStatus = null,
    bool DispatchUnknown = false,
    // 最近一个已结束请求的号与结局（墓碑，同号再提交据此确定拒绝；随车写库，重启读回来，同 LastCompletedRequestId）
    string? LastEndedRequestId = null,
    RequestOutcome? LastEndedOutcome = null,
    // 近几拍内有空闲证据且内核侧已无路线；Carrying = 当时车上是否带货（null = 说不清）
    bool IdleConfirmed = false,
    bool? Carrying = null,
    // 空闲、托板在低位、上方有货，但所在货位账上没货：货来历不明，等人核对前不派新任务
    bool UnknownGoods = false,
    // 有路可走却没往前走（停滞）：任务上提示，接着走就没了
    bool Stalled = false,
    // 进了层间线或轿厢还没出来：不换路、不取消、不叫它让
    bool InLift = false,
    // 车报的格不在放行范围内、还没对上：车报的那一格（全局格号）；对上了为 null
    int? OffRouteCell = null,
    // 车最近一次报的格；故障、停用时 LastConfirmed 不更新，看车实际在哪用它。本次运行还没报过为 null
    int? ReportedCell = null,
    // 排在 RequestId 后面的另一个请求（旧路线走完才轮到它，或让完路再回去）；没有为 null
    string? NextRequestId = null,
    // 和哪台车占了同一格、是哪一格：分开以前两台都停住，不派单；没有为 null
    (int RmsId, int Cell)? Overlap = null);

/// <summary>人工处置指令的结果（处置界面据此提示操作员）</summary>
public enum ManualOutcome {
    Done,       // 已执行
    Rejected,   // 已拒绝（状态与占用不变，Message 说明原因，并记 VehicleStateRejected 审计）
    Pending,    // 待确认：人工登记已向适配层发出"作废全部命令"，等确认事件（RequestId）后才提交；超时 / 失败即拒绝
}

/// <summary>人工处置结果。RequestId 只在 Pending 时有值（与确认事件对应）</summary>
public sealed record ManualResult(ManualOutcome Outcome, string Message, string? RequestId = null) {
    public bool Accepted => Outcome != ManualOutcome.Rejected;
    public static ManualResult Ok(string msg) => new(ManualOutcome.Done, msg);
    public static ManualResult No(string msg) => new(ManualOutcome.Rejected, msg);
}

/// <summary>冻结新增许可的独立原因（不复用 DispatchUnconfirmed）</summary>
public enum StoreFreeze {
    DispatchUnknown,    // 下发抛异常，结果未知：保留新路线，同号重发直到成功或超时转收尾
    PersistFault,       // 写库没写成（或一直没有结果）：一直重写最新的，写成前不放行、不下发
}

/// <summary>活跃 Route 视图（甘特图、路径绘制用）</summary>
// 增进入原因、收尾意图（收尾中将以哪个终态结束）、是否已请求取消
public record RouteView(int RmsId, Route Route, RouteStatus Status, RouteStateCause? Cause = null, RouteStatus? Intent = null, bool CancelPending = false);

/// <summary>等待图的一条边</summary>
public record WaitEdgeView(int FromRmsId, int ToRmsId, int Step, WaitReason Reason);

/// <summary>内核自己让不开的堵车，交给派车层放回一单。Cars = 堵着的车；Blockers = 挡它们的车（互相堵着时就是它们自己，没有车挡为空）；Swap = 两台都没取货，换过来做对方的单更快；Way = 各车还要走的格</summary>
public sealed record JamReport(IReadOnlyList<int> Cars, IReadOnlyList<int> Blockers, bool Swap, IReadOnlyDictionary<int, IReadOnlySet<int>>? Way = null);

/// <summary>整个场地的只读快照，界面每次刷新取一次</summary>
public record SiteSnapshot(
    int NowTick,
    SiteRunState RunState,
    IReadOnlyList<VehicleView> Vehicles,
    IReadOnlyList<RouteView> Routes,
    IReadOnlyList<Lease> Leases,
    IReadOnlyList<WaitEdgeView> WaitEdges,
    IReadOnlyList<Alarm> Alarms,
    // 结构化审计事件（RouteReplaced / StopEvidenceHandled / ClosingStalled），最近 1000 条，按 Seq 递增
    IReadOnlyList<KernelAuditEvent>? Audit = null,
    // 快照版本号——循环线程每构造一次快照加一，严格单调，反映内核状态的先后；策略层据此识别"拿着旧快照晚到"的组合，
    // 避免两个线程用新旧快照交替刷新车辆代次（代次抖动导致网关误判依据过期）。0 = 来源不提供版本（测试替身）
    long Version = 0,
    // 有货的货位（全局格号）；没变化时一直是同一个对象
    IReadOnlySet<int>? LoadedCells = null) {
    /// <summary>这台车现在的路线从脚下起还要走的格；没有在走的路线为空</summary>
    public IEnumerable<int> CellsAhead(VehicleView v) =>
        v.RouteId is null || Routes.FirstOrDefault(r => r.Route.RouteId == v.RouteId) is not { } rv || !RouteStateRules.IsActive(rv.Status) ? [] : rv.Route.Poses.Skip(Math.Max(0, v.ConfirmedStep)).Select(p => p.CellIdx);

    /// <summary>该格的充电位是否已人工停用（充电位设施按格号编码，停用状态在资源账本里，随租约落库、重启保留）</summary>
    public bool IsChargerDisabled(int cellIdx) =>
        Leases.Any(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.ChargingPoint && l.Resource.Id == cellIdx);
}

/// <summary>人工处置指令</summary>
public abstract record ManualCommand {
    /// <summary>隔离一格（长期障碍）</summary>
    public sealed record QuarantineCell(int CellIdx, string Reason) : ManualCommand;
    /// <summary>解除隔离；格上停着车也可以，有车占着别的车本来就进不来</summary>
    public sealed record ReleaseQuarantine(int CellIdx) : ManualCommand;
    /// <summary>停用设施（提升机 / 充电位：坏桩、检修）：之后不再签发需要它的步；已持有的车不收回，已压着成员格的车可以离开</summary>
    public sealed record QuarantineResource(Resource Resource, string Reason) : ManualCommand;
    /// <summary>恢复已停用的设施</summary>
    public sealed record ReleaseResourceQuarantine(Resource Resource) : ManualCommand;
    /// <summary>人工登记车的位置（车被搬走后），车转"定位中"</summary>
    // 状态类人工命令增可选操作人（进状态写组与审计，追责）
    public sealed record RegisterPosition(int RmsId, int CellIdx, string? Operator = null) : ManualCommand;
    /// <summary>一键登记：需要登记的车按各自最近上报的格人工登记；人工维护、离线、没收到过上报、正常作业或有排队请求的车跳过</summary>
    public sealed record RegisterAllPositions(string? Operator = null, IReadOnlyCollection<int>? Moving = null) : ManualCommand;   // Moving = 正在动或处于手动的车，跳过
    /// <summary>故障 / 维护车退出处置，车转"定位中"，等第一条 Confirmed</summary>
    public sealed record ExitMaintenance(int RmsId, string? Operator = null) : ManualCommand;
    /// <summary>人工把车转为维护（接管）</summary>
    public sealed record EnterMaintenance(int RmsId, string Reason, string? Operator = null) : ManualCommand;
    /// <summary>取消车当前 Route</summary>
    public sealed record CancelRoute(int RmsId) : ManualCommand;
    /// <summary>人工明确授权恢复自动处理——清除该车请求的"待人工"标记，重试次数清零（请求身份与原目标不变）</summary>
    public sealed record ResumeRequest(int RmsId) : ManualCommand;
}

/// <summary>一次业务移动提交的参数（单写者收件箱里"业务移动请求"消息的载荷，回放日志按它重放）</summary>
// ClaimVersion = 业务认领版本；Admission = 准入信息，随消息记入回放日志
public sealed record SubmitMoveRequest(int RmsId, int GoalCellIdx, int Priority, string? JobId, DateTime? JobCreatedUtc, string? RequestId,
                                       long? ClaimVersion = null, MoveAdmission? Admission = null);

/// <summary>
/// 内核唯一入口。实现类 SiteRuntime：每场地一个，所有入口作为消息进同一个收件箱，由单写者循环依次执行。
/// 异步入口（*Async）投递后不阻塞调用线程；默认实现退化为同步调用，供只包装同步入口的装饰类使用
/// </summary>
public interface ISiteRuntime {
    /// <summary>第三个端口：适配层每段下发前问询</summary>
    ISegmentPermitPort PermitPort { get; }

    /// <summary>注册车辆（异步）：车型 ModelId 必须已在构造时提供对应适配器；车进入"定位中"，等第一条 Confirmed</summary>
    Task RegisterVehicleAsync(int rmsId, string modelId, Pose start, double timingMultiplier = 1.0);

    /// <summary>提交移动（异步）：规划 → 提交软预约 → 落库 → 下发；规划在线程池对不可变快照执行，结果作为"规划结果提交"消息进收件箱</summary>
    // admission 必填：每个调用方都要声明来源，准入（授权 / 充电位用途 / 认领 fence / 依据 / 账本去重）在循环内与登记同一时刻完成，没有绕过入口
    Task<MoveResult> SubmitMoveAsync(MoveAdmission admission, int rmsId, int goalCellIdx, int priority = 0, string? jobId = null,
                                     DateTime? jobCreatedUtc = null, string? requestId = null, long? claimVersion = null);

    /// <summary>提交时回 InProgress（还在写库）的，等写库有结果再看这个请求；没写成的原样返回，后台接着重写</summary>
    Task<MoveResult> MoveSavedAsync(int rmsId, MoveResult result);

    /// <summary>撤销单个请求（规划途中 → 规划结果作废；在排队 / 续程 / 路线上 → 只取消持有它的槽位）；账本里没有返回 false。终态以请求唯一出口为准</summary>
    Task<bool> CancelRequestAsync(string requestId);

    /// <summary>关闭一次认领：先记认领 fence（拦截该版本尚未登记的段），再取消持有该认领的路线 / 排队 / 续程；fence 写进库、全部收尾返回 true，否则 false（稍后重调）</summary>
    Task<bool> CloseClaimAsync(string jobId, long claimVersion);

    /// <summary>同上，关闭记录还在写库的，等写完再看一次；返回关完了没有</summary>
    Task<bool> CloseClaimSavedAsync(string jobId, long claimVersion);

    /// <summary>补关没人用的认领：账本里还没收尾、不在 active（没结束的作业现在用的认领）里、也没有车拿着的；返回补关了几个</summary>
    Task<int> CloseStaleClaimsAsync(IReadOnlyCollection<(string JobId, long ClaimVersion)> active);

    /// <summary>按请求号批量查询（一次查询消息、同一时刻的一致视图）</summary>
    Task<IReadOnlyDictionary<string, KernelRequestStatus>> QueryRequestsAsync(IReadOnlyCollection<string> requestIds);

    /// <summary>人工处置（异步），等写库有结果才返回</summary>
    Task<ManualResult> ManualAsync(ManualCommand cmd);

    /// <summary>人工处置分两步：先执行、马上返回，再等写库有结果。拿着别的锁时用，放开锁再等第二步</summary>
    Task<ManualResult> StartManualAsync(ManualCommand cmd);
    Task<ManualResult> ManualSavedAsync(ManualCommand cmd, ManualResult result);

    /// <summary>定时拍（异步）：推进拍号、更新 Delay、扫停滞、处理堵车、预放行。由宿主按 TickMs 周期调用</summary>
    Task PumpAsync();

    /// <summary>只读快照（异步）</summary>
    Task<SiteSnapshot> QueryAsync();

    /// <summary>派车层更新任务占用（选停点用）</summary>
    Task SetTrafficPlanAsync(TrafficPlan plan);

    /// <summary>派车层更新站台口：open = 站台现在能取 / 能放的作业，不在里面的不许从外面开进它的站台口（已经在口里的不管）。没调用过 = 不检测站台，不限制</summary>
    Task SetPortsAsync(IReadOnlySet<string> open);

    /// <summary>取走内核让不开的堵车（场上已经变了的不给）</summary>
    Task<IReadOnlyList<JamReport>> TakeJamsAsync();

    /// <summary>给停着的车选一个久停的点。goal = 之后要去的终点；avoid = 另外不能停的格；clearWay = 都去不了时，按能让开的车都让开了再选。选不出返回 null</summary>
    Task<int?> PickParkingAsync(int rmsId, int? goal, IReadOnlySet<int>? avoid, bool clearWay = false);

    /// <summary>取走攒下的避让统计（按路段）</summary>
    Task<IReadOnlyList<SegmentStat>> DrainEvasionStatsAsync();

    /// <summary>启用的软单向路段：路段编号 → 是不是格号变大的方向；替换原来的</summary>
    Task SetOneWayAsync(IReadOnlyDictionary<int, bool> segments);

    /// <summary>重置（界面"重置"按钮用）</summary>
    Task ResetAllAsync();

    /// <summary>
    /// 重启重建：进程重启后、注册任何车之前调用一次。从 IKernelStore 载入车辆、Route、水位、
    /// 残余占用、附加冻结格与资源账本，场地转 Recovering；各车首条 Confirmed 判自洽，全部有结论或超时后自动转 Running。
    /// </summary>
    Task RecoverAsync();

    /// <summary>
    /// 快照订阅 = QueryAsync() 的推送形式：单写者循环每处理完一批消息、场地有可见变化时发布一次（带变化车辆号）。
    /// 在独立发布任务上按序回调，订阅者只读，不能回写内核状态；默认实现不推送
    /// </summary>
    event Action<SiteSnapshotPush>? SnapshotPublished { add { } remove { } }
}
