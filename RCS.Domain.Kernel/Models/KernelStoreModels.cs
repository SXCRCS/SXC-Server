namespace Kean.Domain.Kernel.Models;

/// <summary>
/// shk：车辆写入种类：与改造前的分组写方法一一对应（Reconcile = 原 PersistVehicleAll 整车对账重写；RecoveryFix = 重建时"补完删除"；
/// shk：RouteEnd = 原结束写组里的"删路线 + 清待发命令"并入位置组同一次写）。审计、kernel_operation.operation_kind、验收故障注入都按它区分【迁移方案§2.3.8】
/// </summary>
public enum VehicleWriteKind
{
    Register, State, Progress, ExtraCells, LoadState, Continuation, Pending, RequestProgress, DispatchCommand, RequestEnded,
    RouteEnd, Reconcile, RecoveryFix,
}

/// <summary>
/// shk：一次车辆写：整行快照 + 写入种类 + 操作身份（可空）+ 本次要删的路线号（只删没有被快照当前路线 / 残余引用的；不可变路线行按引用保留）【迁移方案§2.3.8】
/// </summary>
public sealed record VehicleWrite(VehicleSnapshot Snapshot, VehicleWriteKind Kind, KernelOperation? Op = null, IReadOnlyList<string>? DeleteRouteIds = null)
{
    public int RmsId => Snapshot.RmsId;
}

/// <summary>shk：写权授予结果：场地写权令牌（单调递增）、写权实例、取得时刻【v0.4 §3.1 site_runtime】</summary>
public sealed record WriterGrant(long FencingToken, string WriterInstanceId, DateTime AcquiredUtc);

/// <summary>
/// shk：一次安全写操作的身份（v0.4 kernel_operation）：操作号（同号重试幂等，确定性生成）、操作种类、车号、关联请求号、发起 UTC。
/// shk：挂在写组上一起提交，存储在同一事务里写回执；同号异内容应拒绝【v0.4 §3.7】
/// </summary>
public sealed record KernelOperation(Guid OperationId, string Kind, int RmsId, string? RequestId, DateTime Utc);

/// <summary>shk：操作回执：操作号、种类、车号、本次提交的版本（路线提交 = 提交版本；签发 = 已许可步；其余为 0）、提交 UTC【v0.4 §3.7】</summary>
public sealed record KernelOperationReceipt(Guid OperationId, string Kind, int RmsId, long CommittedVersion, DateTime Utc);

/// <summary>
/// shk：写权已被新实例接管：存储发现库里的 fencing_token 不再是本实例的，拒绝本次写入。
/// shk：内核收到后立即 fail-closed（拒绝全部写入与许可、发 Critical），不再重试——由持有新令牌的实例接管场地【v0.4 §1.3】
/// </summary>
public sealed class KernelWriterFencedException(string message) : Exception(message);

/// <summary>
/// yzc: 避让规格 §16.4：一次路线提交的原子写组。字段是提交后该车持久状态的完整新值（不是增量）：
/// yzc: Continuation / Pending / RequestProgress 为 null 表示清除；DeleteRouteId 是被覆盖、要从主表删掉的旧路线（残余随 Progress 自带格序列）
/// </summary>
public record RouteCommitGroup(
    VehicleSnapshot Snapshot,
    string? DeleteRouteId,
    KernelOperation? Op = null)
{
    public int RmsId => Snapshot.RmsId;
    public long CommitVersion => Snapshot.CommitVersion;
    public Route Route => Snapshot.Route!;
}

/// <summary>
/// yzc: 【章节8.2-Shk-两层占用】签发写组（§8.2）：路线号 + 新已许可步 + 本次签发新登记的租约（可为空：本次签发不需要新资源）。
/// </summary>
public record GrantCommitGroup(VehicleSnapshot Snapshot, IReadOnlyList<Lease> Acquired, KernelOperation? Op = null)
{
    public int RmsId => Snapshot.RmsId;
    public string RouteId => Snapshot.Granted!.RouteId;
    public int GrantedStep => Snapshot.Granted!.Step;
}

/// <summary>
/// yzc: 【章节8.3-Shk-车辆状态机】车辆状态写组（§8.3.2、§8.6）：一次原子写的完整新值。
/// </summary>
public record VehicleStateRecord(
    VehicleState State,
    VehicleLife Life,
    bool Online,
    VehicleStateCause Cause,
    DateTime SinceUtc,
    string Reason,
    IReadOnlyList<string> DroppedReservationRouteIds,
    DateTime? OnlineSinceUtc = null,
    string? Operator = null,
    KernelOperation? Op = null);

// yzc: 避让规格 §16.5：待发命令。CommandId 是幂等键（同一意图重发用同一个 ID），关联路线号与提交版本
public record DispatchCommandRecord(string CommandId, string RouteId, long CommitVersion, DispatchStatus Status);

/// <summary>
/// yzc: 避让规格 §16.2：原请求的进展记账，按 RequestId 绑定，跨临时退让 / 续程 / 重启不变。
/// </summary>
public record RequestProgressRecord(
    string RequestId,
    int GoalCell,
    int BestDistance,
    int NoProgressRecoveries,
    DateTime? RecoverySinceUtc,
    bool Exhausted);

/// <summary>
/// yzc: 【章节10-Shk-指令与任务状态机】E-11 路线状态记录
/// </summary>
public record RouteStateRecord(string RouteId, RouteStatus Status, RouteStateCause Cause, RouteStatus? Intent, CancelMode? CancelMode,
                               DateTime SinceUtc, string Detail);

// yzc: 覆盖式重发后旧 Route 的残余占用（方案 §8.4）
public record ResidualRecord(Route Route, int ConfirmedStep, int GrantedStep);

// yzc: 步序水位的落库记录
public record StepMark(string RouteId, int Step);

// yzc: 一台车的全部持久化输入（方案 §8.9）
public sealed record VehicleSnapshot(
    int RmsId,
    string ModelId,
    double TimingMultiplier,
    VehicleState State,
    Pose LastConfirmed,
    Route? Route,
    StepMark? Granted,
    StepMark? Confirmed,
    ResidualRecord? Residual,
    IReadOnlyList<int> ExtraCells,
    IReadOnlyList<int> TailCells,
    ContinuationRecord? Continuation = null,
    long Version = 0,
    PendingRecord? Pending = null,
    RequestProgressRecord? RequestProgress = null,
    DispatchCommandRecord? Command = null,
    long CommitVersion = 0,
    HeightState Height = HeightState.Low,
    LoadState Load = LoadState.Empty,
    VehicleStateRecord? StateRecord = null,
    string? ClosingRouteId = null,
    PositionOrderKey? OrderBasis = null,
    RouteStateRecord? RouteState = null,
    string? LastEndedRequestId = null,
    RequestOutcome? LastEndedOutcome = null,
    string? LastCompletedRequestId = null,
    long ModelVersion = 1,
    VehicleState StateBeforeFreeze = VehicleState.Unregistered,
    bool CompletionSeen = false,
    DateTime LastConfirmedAtUtc = default,
    Guid LastOperationId = default,
    long Generation = 0);

public record ContinuationRecord(int GoalCell, JobContext Job, string TempRouteId,
                                 string? ContinuationId = null,
                                 DateTime? TripDeadlineUtc = null,
                                 DateTime? EligibleSinceUtc = null,
                                 bool ManualRequired = false);

public record PendingRecord(int GoalCell, JobContext Job, RouteFailReason LastReason,
                            DateTime? AcceptedUtc = null,
                            int TimerRetries = 0,
                            bool ManualRequired = false,
                            RoutePurpose Purpose = RoutePurpose.BusinessMove);

public record KernelStoreSnapshot(IReadOnlyList<VehicleSnapshot> Vehicles, IReadOnlyList<Lease> Leases);

/// <summary>场地运行态领域模型（映射 site_runtime）</summary>
public sealed class SiteRuntimeModel
{
    public string SiteId { get; set; } = "";
    public string WriterInstanceId { get; set; } = "";
    public long FencingToken { get; set; }
    public DateTime WriterHeartbeatUtc { get; set; }
    public bool Paused { get; set; }
    public string? PauseReason { get; set; }
    public Guid? PauseOpId { get; set; }
    public string RunState { get; set; } = "";
    public long BuildId { get; set; }
    public long ConfigVersion { get; set; }
    public long ActiveEpochId { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>启动纪元领域模型（映射 tick_epoch）</summary>
public sealed class TickEpochModel
{
    public long EpochId { get; set; }
    public string SiteId { get; set; } = "";
    public string WriterInstanceId { get; set; } = "";
    public long FencingToken { get; set; }
    public DateTime StartupUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public decimal TickMs { get; set; }
    public long BuildId { get; set; }
    public long ConfigVersion { get; set; }
    public string? Note { get; set; }
}

/// <summary>单车运行态持久化行模型（映射 vehicle_runtime）</summary>
public sealed class VehicleRuntimeRowModel
{
    public string SiteId { get; set; } = "";
    public int RmsId { get; set; }
    public string ModelId { get; set; } = "";
    public long ModelVersion { get; set; }
    public double TimingMultiplier { get; set; }
    public string VehicleState { get; set; } = "";
    public string StateBeforeFreeze { get; set; } = "";
    public string? VehicleLife { get; set; }
    public string? StateCause { get; set; }
    public DateTime? StateSinceUtc { get; set; }
    public string? StateDetail { get; set; }
    public string? StateOperator { get; set; }
    public DateTime? OnlineSinceUtc { get; set; }
    public bool Online { get; set; }
    public byte HeightState { get; set; }
    public byte LoadState { get; set; }
    public int LastLayer { get; set; }
    public int LastCellIdx { get; set; }
    public byte LastAxis { get; set; }
    public DateTime LastConfirmedAtUtc { get; set; }
    public string? CurrentRouteId { get; set; }
    public string? ConfirmedRouteId { get; set; }
    public string? GrantedRouteId { get; set; }
    public int ConfirmedStep { get; set; }
    public int GrantedStep { get; set; }
    public string? RouteStatus { get; set; }
    public string? RouteStateRouteId { get; set; }
    public string? RouteStateCause { get; set; }
    public string? RouteStateIntent { get; set; }
    public string? RouteCancelMode { get; set; }
    public DateTime? RouteStateSinceUtc { get; set; }
    public string? RouteStateDetail { get; set; }
    public bool Draining { get; set; }
    public bool CancelRequested { get; set; }
    public bool CompletionSeen { get; set; }
    public string DispatchState { get; set; } = "None";
    public long CommitVersion { get; set; }
    public string? DispatchCommandId { get; set; }
    public string? DispatchRouteId { get; set; }
    public long? DispatchCommitVersion { get; set; }
    public string? ResidualRouteId { get; set; }
    public int? ResidualConfirmed { get; set; }
    public int? ResidualGranted { get; set; }
    public string TailCellsJson { get; set; } = "[]";
    public string ExtraCellsJson { get; set; } = "[]";
    public int Priority { get; set; }
    public DateTime? OrderTimeUtc { get; set; }
    public string? JobId { get; set; }
    public string? ActiveRequestId { get; set; }
    public long? ClaimVersion { get; set; }
    public string? ReqRequestId { get; set; }
    public int? ReqGoalLayer { get; set; }
    public int? ReqGoalCellIdx { get; set; }
    public int? ReqBestDistance { get; set; }
    public int? ReqNoProgress { get; set; }
    public DateTime? ReqRecoverySinceUtc { get; set; }
    public bool? ReqExhausted { get; set; }
    public string? LastEndedRequestId { get; set; }
    public string? LastEndedOutcome { get; set; }
    public string? LastCompletedRequestId { get; set; }
    public string? DeviceSessionId { get; set; }
    public long? LastSeq { get; set; }
    public DateTime? LastDeviceUtc { get; set; }
    public long Generation { get; set; }
    public long Version { get; set; }
    public Guid LastOperationId { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>路线行模型（映射 route）</summary>
public sealed class RouteRowModel
{
    public string SiteId { get; set; } = "";
    public string RouteId { get; set; } = "";
    public int RmsId { get; set; }
    public long BuildId { get; set; }
    public long ConfigVersion { get; set; }
    public string ModelId { get; set; } = "";
    public long ModelVersion { get; set; }
    public string? RequestId { get; set; }
    public string? JobId { get; set; }
    public long? ClaimVersion { get; set; }
    public long? JobKeyVersion { get; set; }
    public string Purpose { get; set; } = "";
    public bool Abortable { get; set; }
    public int Priority { get; set; }
    public DateTime OrderTimeUtc { get; set; }
    public DateTime FirstSubmittedAtUtc { get; set; }
    public int LastStep { get; set; }
    public double TotalDurationSeconds { get; set; }
    public double TotalCost { get; set; }
    public int OriginalGoalLayer { get; set; }
    public int OriginalGoalCellIdx { get; set; }
    public long CommitVersion { get; set; }
    public string? ContinuationId { get; set; }
    public byte[] PayloadHash { get; set; } = Array.Empty<byte>();
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>路线步序行模型（映射 route_step）</summary>
public sealed class RouteStepRowModel
{
    public string SiteId { get; set; } = "";
    public string RouteId { get; set; } = "";
    public int Step { get; set; }
    public int Layer { get; set; }
    public int CellIdx { get; set; }
    public byte Axis { get; set; }
    public byte? MoveKind { get; set; }
    public byte? FromAxis { get; set; }
    public byte? ToAxis { get; set; }
    public byte? FromHeight { get; set; }
    public byte? ToHeight { get; set; }
    public byte? FromLoad { get; set; }
    public byte? ToLoad { get; set; }
    public bool StopAtEnd { get; set; }
    public bool LegalStop { get; set; }
    public string FootprintJson { get; set; } = "[]";
    public string ResourceNeedsJson { get; set; } = "[]";
    public double? FixedSec { get; set; }
}

/// <summary>车辆排队与续程意图行模型（映射 vehicle_intent）</summary>
public sealed class VehicleIntentRowModel
{
    public Guid IntentId { get; set; }
    public string SiteId { get; set; } = "";
    public int RmsId { get; set; }
    public string IntentKind { get; set; } = "";
    public string State { get; set; } = "";
    public int GoalLayer { get; set; }
    public int GoalCellIdx { get; set; }
    public byte? GoalAxis { get; set; }
    public int Priority { get; set; }
    public DateTime OrderTimeUtc { get; set; }
    public string? JobId { get; set; }
    public string? RequestId { get; set; }
    public long? ClaimVersion { get; set; }
    public long JobKeyVersion { get; set; }
    public string? TempRouteId { get; set; }
    public string? Reason { get; set; }
    public string? Purpose { get; set; }
    public int TimerRetries { get; set; }
    public bool ManualRequired { get; set; }
    public string? ContinuationId { get; set; }
    public DateTime? EligibleSinceUtc { get; set; }
    public DateTime? AcceptedAtUtc { get; set; }
    public DateTime SubmittedAtUtc { get; set; }
    public DateTime? QueueDeadlineUtc { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>资源租约行模型（映射 lease）</summary>
public sealed class LeaseRowModel
{
    public Guid LeaseId { get; set; }
    public string SiteId { get; set; } = "";
    public long BuildId { get; set; }
    public int Layer { get; set; }
    public byte ResourceKind { get; set; }
    public int ResourceId { get; set; }
    public int OwnerRms { get; set; }
    public byte DirectionMask { get; set; }
    public byte Status { get; set; }
    public DateTime AcquiredAtUtc { get; set; }
    public DateTime? ReleasedAtUtc { get; set; }
    public string? Reason { get; set; }
    public string? ReleaseReason { get; set; }
    public Guid? ReleaseOpId { get; set; }
    public string? RouteId { get; set; }
    public int Step { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>安全写操作回执行模型（映射 kernel_operation）</summary>
public sealed class KernelOperationRowModel
{
    public string SiteId { get; set; } = "";
    public Guid OperationId { get; set; }
    public string OperationKind { get; set; } = "";
    public int? RmsId { get; set; }
    public string? RequestId { get; set; }
    public byte[] PayloadHash { get; set; } = Array.Empty<byte>();
    public string? ResultJson { get; set; }
    public long? CommittedVersion { get; set; }
    public DateTime AtUtc { get; set; }
}

/// <summary>重启一致读返回的原始表行聚合</summary>
public sealed record KernelRawSnapshotData(
    IReadOnlyList<VehicleRuntimeRowModel> Vehicles,
    IReadOnlyList<RouteRowModel> Routes,
    IReadOnlyList<RouteStepRowModel> Steps,
    IReadOnlyList<VehicleIntentRowModel> Intents,
    IReadOnlyList<LeaseRowModel> Leases);
