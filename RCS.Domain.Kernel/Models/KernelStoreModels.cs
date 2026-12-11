using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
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

// shk：【P0-A】MoveRequests = 尚需在内存里保留的请求账本行（认领未关闭，或仍处于 Admitted）；ClaimFences = 全部认领关闭 fence（历史 fence 不清）
public record KernelStoreSnapshot(IReadOnlyList<VehicleSnapshot> Vehicles, IReadOnlyList<Lease> Leases,
                                  IReadOnlyList<MoveRequestRecord>? MoveRequests = null, IReadOnlyList<ClaimFenceRecord>? ClaimFences = null);

/// <summary>
/// shk：【P0-A】请求账本的一行（落 move_request 表，主键 site_id + request_id）。内存里由 RequestTracker 持有，整行替换（with）后异步落库。
/// shk：Version 每次改动加一（库里按版本单调覆盖，迟到的旧写不能盖掉新写）
/// </summary>
public sealed record MoveRequestRecord(string RequestId, int RmsId, string? JobId, long? ClaimVersion, MoveAdmission Admission,
                                       int GoalCell, int Priority, DateTime? OrderTimeUtc, MoveRequestState State,
                                       string? Reason = null, RequestOutcome? Outcome = null, bool CancelRequested = false,
                                       string? RouteId = null, string? Detail = null,
                                       DateTime SubmittedUtc = default, DateTime UpdatedUtc = default, long Version = 1);

/// <summary>shk：【P0-A】认领关闭 fence（落 claim_fence 表，主键 site_id + job_id + claim_version）：该认领版本之后到达的任何段一律拒绝</summary>
public sealed record ClaimFenceRecord(string JobId, long ClaimVersion, DateTime ClosedUtc);

