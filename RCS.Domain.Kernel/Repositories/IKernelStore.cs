// shk：迁自 kernel-demo Scheduling.Contracts/Ports.cs（第 81-332 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Repositories，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// yzc: 持久化最小集（方案 §8.5A，T12）："扩大或保持占用"的写入必须同步成功后才生效；
/// yzc: 只会缩小占用的写入（ConfirmedStep 推进、残余推进 / 清除、附加冻结格清空、资源释放）可异步，丢了只会让占用偏大。
/// yzc: v0.7A 补齐重启重建需要的全部输入：车辆登记、无 Route 时的最后确认位姿、残余占用、附加冻结格，以及一次性加载（§8.9）。
/// yzc: demo 用内存实现，调用点就是最终位置。
/// shk：生产实现（数据库 Store，线 B）必须满足：
/// shk：① 每个方法自带命令超时，绝不无限等待；内核另按 KernelConfig.StoreTimeoutMs 兜底限时，超时按写失败处理（PersistFault 冻结对账）；
/// shk：② 同一辆车的写入按调用顺序串行落库（内核会"发出异步写后接着发同步写"），旧版本不得覆盖新版本（位置组带单调 Version）；
/// shk：③ 原子写组（CommitRouteGroupAsync / CommitGrantAsync / SaveVehicleAsync，线 B 起三者都带整行快照）必须单事务，事务内校验场地写权 fencing_token；
/// shk：④ 不得在实现里回调内核【迁移方案§3.1 / §5-C-2】
/// </summary>
// shk：线 B 整行单车快照改造：原 12 个按字段分组的车辆写方法（SaveVehicleAsync(登记) / SaveVehicleStateAsync / SaveProgressAsync / SaveExtraCellsAsync /
// shk：SaveLoadStateAsync / SaveContinuationAsync / SavePendingAsync / SaveRequestProgressAsync / SaveDispatchCommandAsync / SaveGrantedStepAsync /
// shk：SaveRouteAsync·DeleteRouteAsync / SaveRequestEndedAsync）合并为唯一车辆写入口 SaveVehicleAsync(VehicleWrite)：每次写都带本车持久状态的
// shk：完整新值（整行快照）与单一版本，库里版本不小于快照版本则整组忽略——晚到的旧写不会把别的字段盖回去；路线提交 / 签发两个写组同样携带整行快照。
// shk：原各方法的同步 / 异步、"先落库后改内存"次序在调用点一律不变【迁移方案§2.3.8 / v0.4 §10.2 / v0.5 §0.3】
public interface IKernelStore {
    /// <summary>
    /// shk：唯一的车辆写入口：write.Snapshot 是本车持久状态的完整新值（vehicle_runtime 一整行 + 当前排队 / 续程意图 + 当前与残余路线引用），
    /// shk：write.Kind 是写入种类（审计、操作回执、验收故障注入按它区分），write.Op 非空时同事务写操作回执，write.DeleteRouteIds 是本次要删的路线
    /// shk：（只删没有被当前路线 / 残余引用的）。版本规则：快照版本 ≤ 库里版本 → 整组忽略（同版比对内容，不同则拒绝）【迁移方案§2.3.8】
    /// </summary>
    Task SaveVehicleAsync(VehicleWrite write);

    Task SaveLeaseAsync(Lease lease);                                     // 资源账本隔离 / 解除：同步；释放墓碑（Released）：可异步、可丢（重启释放规则重扫补齐）
    // yzc: 【章节8.2-Shk-两层占用】签发写组（§8.2、§8.6）：已许可步 + 本次签发新登记的租约，一次原子写，同步、先落库后生效。
    // yzc: 【章节8.2-Shk-两层占用】不支持事务的后端在实现内部必须"先写租约、后写已许可步"（崩在中间只多占）；抛异常 = 结果未知，内核回退内存并进落库对账
    // shk：签发写组改为携带整行快照（快照里的 Granted = 新已许可步）+ 本次新登记租约【迁移方案§2.3.8】
    Task CommitGrantAsync(GrantCommitGroup group);

    Task<KernelStoreSnapshot> LoadAsync();                                     // 重启重建：一次性加载全部持久化输入

    // yzc: 编排层 #17：路线号全历史唯一。由存储提供持久单调序列（数据库 SEQUENCE），进程重启、记录删净后也不回到 1；
    // yzc: 路线号格式仍是 "R{序号}-V{车号}"，RouteSeqOf 解析不变
    Task<long> NextRouteSeqAsync();

    // yzc: 避让规格 §16.4：路线提交原子写组——新 Route（含用途 / 请求 / 续程身份 / 提交版本）、G=0、旧路线删除、续程 / 排队 / 请求进展的新值、
    // yzc: 位置组（新路线第 0 步 + 车尾 + 残余）、车辆状态、待发命令，要么全写成、要么全不写。写成后内核才发布内存状态并允许外部发送
    // shk：写组改为携带整行快照（快照的 CommitVersion 必须大于库里的）+ 被覆盖旧路线的删除 + 操作身份【迁移方案§2.3.8】
    Task CommitRouteGroupAsync(RouteCommitGroup group);

    // yzc: 避让规格 §16.4：写组抛异常后（提交结果不明）按车查询库里最新的提交版本，核对这一组到底写没写成
    Task<long> GetCommitVersionAsync(int rmsId);

    // ==================== shk：写组接口补齐（迁移方案 §2.1-阶段0 遗留；v0.4 §1.3 / §3.1 / §3.7 / §10.2 / §10.4） ====================

    /// <summary>
    /// shk：取得场地写权：在 site_runtime 行锁 / CAS 下把 fencing_token 原子加一并记下写权实例，返回新令牌。
    /// shk：内核在重启重建（Recover）第一步调用；之后本实现的全部写事务都必须校验库里的令牌仍是自己的，不是就抛 KernelWriterFencedException
    /// shk：（旧实例、包括迟到的异步写一律拒绝）。默认实现返回令牌 0 = 不支持写权（demo 内存库以外的旧实现保持原行为）【v0.4 §1.3 / §3.1 / §10.4-1】
    /// </summary>
    Task<WriterGrant> AcquireWriterAsync(string writerInstanceId) => Task.FromResult(new WriterGrant(0, writerInstanceId, DateTime.UtcNow));

    /// <summary>
    /// shk：按操作号查安全写操作回执（kernel_operation）：写组带操作号提交，回执与事实同事务写；提交超时 / 结果不明时内核凭它确认"到底写没写成"。
    /// shk：返回 null = 没有这条回执（或实现不支持回执）。默认实现返回 null【v0.4 §3.7 / §10.2-5】
    /// </summary>
    Task<KernelOperationReceipt?> GetOperationAsync(Guid operationId) => Task.FromResult<KernelOperationReceipt?>(null);
    // shk：原 SaveRequestEndedAsync（请求墓碑）并入整行快照的 LastEndedRequestId / LastEndedOutcome / LastCompletedRequestId，经 SaveVehicleAsync(Kind=RequestEnded) 写【迁移方案§2.3.8】
}

/// <summary>
/// shk：车辆写入种类：与改造前的分组写方法一一对应（Reconcile = 原 PersistVehicleAll 整车对账重写；RecoveryFix = 重建时"补完删除"；
/// shk：RouteEnd = 原结束写组里的"删路线 + 清待发命令"并入位置组同一次写）。审计、kernel_operation.operation_kind、验收故障注入都按它区分【迁移方案§2.3.8】
/// </summary>
public enum VehicleWriteKind {
    Register, State, Progress, ExtraCells, LoadState, Continuation, Pending, RequestProgress, DispatchCommand, RequestEnded,
    RouteEnd, Reconcile, RecoveryFix,
}

/// <summary>
/// shk：一次车辆写：整行快照 + 写入种类 + 操作身份（可空）+ 本次要删的路线号（只删没有被快照当前路线 / 残余引用的；不可变路线行按引用保留）【迁移方案§2.3.8】
/// </summary>
public sealed record VehicleWrite(VehicleSnapshot Snapshot, VehicleWriteKind Kind, KernelOperation? Op = null, IReadOnlyList<string>? DeleteRouteIds = null) {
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
// shk：线 B 改为携带整行快照：快照即提交后的完整新值（新 Route、C=G=0、残余、续程 / 排队 / 进展、待发命令、提交版本都在快照里），
// shk：原来逐项列出的 CommitVersion / Route / Progress / Continuation / Pending / RequestProgress / Command 改为从快照派生的只读属性【迁移方案§2.3.8】
public record RouteCommitGroup(
    VehicleSnapshot Snapshot,
    string? DeleteRouteId,
    KernelOperation? Op = null) {   // shk：本次路线提交的操作身份（存储同事务写 kernel_operation 回执；结果不明时按操作号核对）【v0.4 §3.7 / §10.1】
    public int RmsId => Snapshot.RmsId;
    public long CommitVersion => Snapshot.CommitVersion;
    public Route Route => Snapshot.Route!;
}

/// <summary>
/// yzc: 【章节8.2-Shk-两层占用】签发写组（§8.2）：路线号 + 新已许可步 + 本次签发新登记的租约（可为空：本次签发不需要新资源）。
/// yzc: 【章节8.2-Shk-两层占用】资源账本的申请永远伴随已许可步扩大、写在同一个事务里，不会出现"有许可没资源"
/// </summary>
// shk：Op = 本次签发的操作身份（同事务写回执）【v0.4 §3.7 / §10.1 签发 G】
// shk：线 B 改为携带整行快照（快照的 Granted = 本次签发后的已许可步），路线号 / 已许可步从快照派生【迁移方案§2.3.8 / v0.4 §10.2-3】
public record GrantCommitGroup(VehicleSnapshot Snapshot, IReadOnlyList<Lease> Acquired, KernelOperation? Op = null) {
    public int RmsId => Snapshot.RmsId;
    public string RouteId => Snapshot.Granted!.RouteId;
    public int GrantedStep => Snapshot.Granted!.Step;
}

/// <summary>
/// yzc: 【章节8.3-Shk-车辆状态机】车辆状态写组（§8.3.2、§8.6）：一次原子写的完整新值。
/// yzc: State 是对外投影（兼容只读它的旧消费者）；Life / Online 是两维真值；Cause / SinceUtc 只在生命周期变化时更新（自环与在线性变化沿用）；
/// yzc: DroppedReservationRouteIds = 本次冻结删除的软预约所属路线号（当前路线与残余旧路线）——软预约若将来落库，按它在同一事务删除
/// yzc: 【章节8.3-Shk-车辆状态机】E-10：OnlineSinceUtc = 在线性最近一次变化的时刻（离线超时转维护按它计，跨重启连续）；Operator = 人工迁移的操作人（自动迁移为空）。
/// yzc: 移植建议：当前表覆盖 + 历史表追加，同一事务（历史表即 §8.13 处置界面的状态时间线）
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
    KernelOperation? Op = null);   // shk：本次车辆状态写组的操作身份（同事务写回执）【v0.4 §3.7 / §10.1】

// yzc: 避让规格 §16.5：待发命令。CommandId 是幂等键（同一意图重发用同一个 ID），关联路线号与提交版本
public record DispatchCommandRecord(string CommandId, string RouteId, long CommitVersion, DispatchStatus Status);

/// <summary>
/// yzc: 避让规格 §16.2：原请求的进展记账，按 RequestId 绑定，跨临时退让 / 续程 / 重启不变。
/// yzc: BestDistance = 确认位置到原目标的车型静态距离的历史最小值，只有确认位置使它创新低才算进展；
/// yzc: NoProgressRecoveries = 自上次进展以来的自动恢复次数（绕行 + 退让一轮计一次，续程成功提交计一次）；
/// yzc: RecoverySinceUtc = 自上次进展以来第一次进入自动恢复的时刻（无进展时限从它起算，没进入恢复为 null）；
/// yzc: Exhausted = 预算或时限已到，停止新的自动恢复（已有许可照常执行），有进展后自动恢复
/// </summary>
public record RequestProgressRecord(
    string RequestId,
    int GoalCell,
    int BestDistance,
    int NoProgressRecoveries,
    DateTime? RecoverySinceUtc,
    bool Exhausted);

// shk：原"位置组"记录 VehicleProgressRecord（版本 / 已确认步 / 车尾 / 残余 / 最后确认位姿 / 收尾标记 / 排序基准 / 路线状态）整体并入整行快照
// shk：VehicleSnapshot（同名字段保留），不再单独存在；位置组的原子性与单调版本由整行快照的单一版本承担【迁移方案§2.3.8】

/// <summary>
/// yzc: 【章节10-Shk-指令与任务状态机】E-11 路线状态记录：RouteId = 所属路线；Status = 八态之一；Cause = 进入原因；
/// yzc: Intent = 收尾中将以哪个终态结束（失败 / 拒绝 / 已取消，其它状态为 null）；CancelMode = 已请求取消的方式（null = 未请求取消，只对活跃路线有意义）；
/// yzc: SinceUtc = 进入时刻（UTC，跨重启可比）；Detail = 说明（告警 / 审计用）
/// </summary>
public record RouteStateRecord(string RouteId, RouteStatus Status, RouteStateCause Cause, RouteStatus? Intent, CancelMode? CancelMode,
                               DateTime SinceUtc, string Detail);

// yzc: 覆盖式重发后旧 Route 的残余占用（方案 §8.4）：旧 Route 本身 + 残余段的已确认步 / 已许可步。
// yzc: 旧 Route 在主表里已被新 Route 覆盖，所以残余记录必须自带格序列，否则重启后无法解释残余段。
public record ResidualRecord(Route Route, int ConfirmedStep, int GrantedStep);

// yzc: 步序水位的落库记录：带 RouteId，重启时只采用与当前 Route 匹配的记录（不匹配按第 0 步处理，偏保守）
public record StepMark(string RouteId, int Step);

// yzc: 一台车的全部持久化输入（方案 §8.9）。执行期占用 = Route[Confirmed..Granted] ∪ 残余 ∪ 附加冻结格；无 Route 时为最后确认格
// shk：线 B：原 StoredVehicle（只读加载结果）改名为 VehicleSnapshot 并升级为"整行单车快照"——写入与加载用同一个类型（vehicle_runtime 一整行 +
// shk：当前排队 / 续程意图 + 当前与残余路线引用）；原字段名不变，原位置组版本 ProgressVersion 改名为整行唯一版本 Version，并补 v0.4 要求、内核原来没有的
// shk：ModelVersion / StateBeforeFreeze / CompletionSeen / LastConfirmedAtUtc / LastOperationId / Generation【迁移方案§2.3.8 / v0.5 §3.2】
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
    // yzc: UpdateKUn D-1：车尾格随车加载（车辆记录字段，与路线无关）
    IReadOnlyList<int> TailCells,
    // yzc: 避让模块：临时退让的续程请求（没有为 null），重启后退让走完照常续原终点（回放基准 B-32）
    ContinuationRecord? Continuation = null,
    // yzc: 编排层 #16：位置组的最新版本，重启后内核从它往上编，保证重启后的写入版本仍然单调
    // shk：线 B：改名 Version = 整行唯一快照版本（每次组装快照加一）；存储只接受比库里更大的版本【迁移方案§2.3.8 / v0.4 §10.2-2】
    long Version = 0,
    // yzc: 编排层 #7：普通排队请求（没有为 null）
    PendingRecord? Pending = null,
    // yzc: 避让规格 §16.2 / §16.4 / §16.5：原请求进展、待发命令、最新提交版本，重启后据此核对与续用
    RequestProgressRecord? RequestProgress = null,
    DispatchCommandRecord? Command = null,
    long CommitVersion = 0,
    // yzc: 载货补全：顶升高度 / 载货随车加载（没写过 = 空车低位）
    HeightState Height = HeightState.Low,
    LoadState Load = LoadState.Empty,
    // yzc: 【章节8.3-Shk-车辆状态机】最近一次车辆状态写组（旧数据没有时为 null，按 State 兜底）：重建时故障 / 维护连同原因与进入时刻原样还原
    VehicleStateRecord? StateRecord = null,
    // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中的路线号（来自位置组），重建时与当前路线号匹配即还原为收尾中
    string? ClosingRouteId = null,
    // yzc: 【章节6.3-Shk-位置事件】E-9：排序基准（来自位置组），重建时原样恢复为该车的排序基准
    PositionOrderKey? OrderBasis = null,
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：路线状态记录（来自位置组），重建判定见 RouteStateRules.Rebuild
    RouteStateRecord? RouteState = null,
    // shk：请求墓碑随车加载：最近一个已结束请求的号与结局、最近一个已完成请求号；重启后同号再提交照常拒绝 / 幂等（缺口 G-4）【v0.4 §4.3】
    string? LastEndedRequestId = null,
    RequestOutcome? LastEndedOutcome = null,
    string? LastCompletedRequestId = null,
    // shk：以下为线 B 按 v0.4 补齐、内核原来没有的数据【迁移方案§2.3.8 / v0.5 §0.3-4】
    long ModelVersion = 1,                                    // shk：车型安全几何解释版本（IVehicleAdapter.ModelVersion）
    VehicleState StateBeforeFreeze = VehicleState.Unregistered, // shk：最近一次由可调度且在线转冻结时的对外状态（只供展示，不参与重建判定，D-1）
    bool CompletionSeen = false,                              // shk：当前路线的 Completed 已先到、等终点确认（原 CompletedReported 只在内存，重建还原，D-3）
    DateTime LastConfirmedAtUtc = default,                    // shk：最后确认位姿的 UTC（由确认拍换算，拍号原点跨重启会变所以落 UTC）
    Guid LastOperationId = default,                           // shk：最近一次带操作身份的安全写的操作号；Guid.Empty = 尚无（注册写组之后立即由状态写组补上）
    long Generation = 0);                                     // shk：规划依据代次（落库展示；重建还原，只用于同进程内提交复查）

// yzc: 避让模块（方案 §9.2）：临时退让的续程请求——原终点、原作业上下文（作业号 + 完整定序键）、发起退让时的路线号（临时路线）。
// yzc: 编排层 #12：原来存提交拍 SubmittedTick，拍号原点跨重启会变；改存完整定序键（含首次提交 UTC）
// yzc: 避让规格 §6.1 / §15.4 / §16.4：补续程链身份 ContinuationId（嵌套退让共用）、临时退让全程期限、首次具备续程资格的时刻（续程等待期限从它起算）、
// yzc: 是否已置待人工（期限到 / 停止自动续程，只有人工 ResumeRequest 才重新启用）。时间都存 UTC，重启换拍号原点不会延长期限
public record ContinuationRecord(int GoalCell, JobContext Job, string TempRouteId,
                                 string? ContinuationId = null,
                                 DateTime? TripDeadlineUtc = null,
                                 DateTime? EligibleSinceUtc = null,
                                 bool ManualRequired = false);

// yzc: 编排层 #7：普通排队请求（每车只留最新一条）：目标格、原作业上下文（原优先级 + 首次提交 UTC）、上次失败原因。
// yzc: 业务收到 Queued=true 就当请求已被接受，所以排队请求要落库，重启后照常按原键重试
// yzc: 避让规格 §16.3：补请求被接受的 UTC（排队期限从它起算，重试 / 重复提交不刷新）、场地没变化的定时重试次数、是否已置待人工
// yzc: Purpose = 重试成功后提交的路线用途（重启后续跑临时退让路线、残余停稳后接续时沿用原路线用途，不能变成业务移动）
public record PendingRecord(int GoalCell, JobContext Job, RouteFailReason LastReason,
                            DateTime? AcceptedUtc = null,
                            int TimerRetries = 0,
                            bool ManualRequired = false,
                            RoutePurpose Purpose = RoutePurpose.BusinessMove);

// yzc: 重启加载结果：全部车辆 + 资源账本中未释放的记录（巷道方向锁、提升机等、人工隔离格）
public record KernelStoreSnapshot(IReadOnlyList<VehicleSnapshot> Vehicles, IReadOnlyList<Lease> Leases);   // shk：车辆改为整行快照【迁移方案§2.3.8】

