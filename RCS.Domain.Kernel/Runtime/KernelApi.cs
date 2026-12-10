using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/KernelApi.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: v0.7 内核对外 API（方案 §13，修复方案 T9）。界面 / WCS 只依赖这里的类型，
// yzc: 预约表、水位、资源账本都不对外暴露，只通过只读快照 SiteSnapshot 查看。

/// <summary>yzc: 提交移动请求的结果</summary>
// yzc: Queued=true 表示本次规划没成功，但请求已由内核排队，条件变化后按统一优先序自动重试（方案 §13）
// yzc: 避让规格 §16.5 / §14.2：Outcome 区分"确定无副作用"与"有副作用 / 结果不明"，调用方据此决定能否换候选；RequestId = 本次请求的身份
public record MoveResult(bool Accepted, string? RouteId, RouteFailReason FailReason, string Message, bool Queued = false,
                         CommitOutcome Outcome = CommitOutcome.NotCommitted, string? RequestId = null);

/// <summary>
/// yzc: 避让规格 §16.5：一次提交的结果分型（不能只看 Accepted=false）：
/// yzc: NotCommitted = 没走到提交（规划失败 / 试算 / 被冻结挡住），无副作用；ConflictNoSideEffect = 提交复查或最终停靠检查拒绝，确定无副作用，可换候选；
/// yzc: PersistFailed = 写组失败（已核对未写成并回滚，或核对不了转 PersistFault），本轮必须停止；
/// yzc: Committed = 写组成功且发送调用正常返回；DispatchUnknown = 写组成功但发送抛异常（可能已送达），本轮停止，同号重发对账
/// </summary>
public enum CommitOutcome { NotCommitted, ConflictNoSideEffect, PersistFailed, Committed, DispatchUnknown }

/// <summary>yzc: 单车只读视图：车辆状态、水位、当前占用、挂起原因</summary>
public record VehicleView(
    int RmsId,
    string ModelId,
    VehicleState State,
    Pose LastConfirmed,
    string? RouteId,
    int ConfirmedStep,          // 无活跃 Route 时为 -1
    int GrantedStep,            // 无活跃 Route 时为 -1
    IReadOnlyList<int> OccupiedCells,   // 执行期占用 = 已确认步 ~ 已许可步的格（方案 §8.4）
    PermitBlocker? HoldBlocker,         // 当前挂起原因（没有挂起为 null）
    int DelayTicks,                     // 投影顺延量（方案 §7.3）
    int ReplanCount,
    int? PendingGoal = null,            // yzc: 排队待重试的目标格（规划失败后内核自动重试，§13）
    DeferCause? PendingCause = null,    // yzc: 段许可更新 §8.9 开发规格：在待重评估清单里时的细分原因（不在清单为 null）；
                                        // yzc: HoldBlocker 与 PendingCause 都为 null 却拿不到许可 = 场地非运行 / 车非作业 / 收尾中
    int? ContinuationGoal = null,       // yzc: 避让模块（方案 §9.2）：临时退让续程的原终点；非空时即使状态为空闲也不算空闲（派车策略不得派它），
                                        // yzc: 临时路线结束不代表作业完成，内核会自动续程到这里
    // yzc: 编排层 ADR-04（13-编排层 §6.3）：独立冻结原因与"待终点确认"对外可查
    StoreFreeze? Freeze = null,         // yzc: 编排层 #3/#15：新增许可被冻结的原因（null = 未冻结）；已获许可不撤销
    bool AwaitingFinalConfirm = false,  // yzc: 编排层 #14c：Completed 已到、还没确认到末步（或残余未走完 / 有附加冻结格），先记账等重查
    bool Closing = false,               // yzc: 编排层 #14a：收尾中——路线已失败 / 拒绝 / 取消，但还没有有效停稳证据，占用保持不释放
    // yzc: 避让规格批次 A（§14.2、§16.2、§16.3、§16.6）
    string? RequestId = null,           // yzc: 当前未结束的业务请求身份（活跃路线 / 排队 / 续程里的那一个；临时退让期间仍是原请求）
    string? LastCompletedRequestId = null,   // yzc: 最近一次"业务移动在原目标完成"的请求身份——业务判移动段完成看它，不看临时路线的 Completed
    RoutePurpose? RoutePurpose = null,  // yzc: 当前路线用途（临时退让 / 业务移动 / 授权移位）
    bool ManualRequired = false,        // yzc: 排队 / 续程 / 临时退让全程期限已到，或无进展预算耗尽：停止自动处理，等人工（请求与占用都保留）
    int NoProgressRecoveries = 0,       // yzc: 自上次真实进展以来的自动恢复次数
    HeightState Height = HeightState.Low,    // yzc: 本车当前顶升高度 / 载货（规划与避让候选的固定输入）
    LoadState Load = LoadState.Empty,
    // yzc: 【章节8.3-Shk-车辆状态机】§8.3 两维模型对外可查：在线性（故障 / 维护车也带）、最近一次生命周期迁移的原因与进入拍（§8.13 处置界面用）
    bool Online = true,
    VehicleStateCause? StateCause = null,
    int StateSinceTick = 0,
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 §8.13 处置界面：迁移说明（如"设备故障 E42"）、进入时刻 UTC（持续时长跨重启连续）、
    // yzc: 在线性最近变化时刻（离线车的失联时长）、待适配层确认的人工登记格（null = 无）
    string? StateDetail = null,
    DateTime? StateSinceUtc = null,
    DateTime? OnlineSinceUtc = null,
    int? PendingRegisterCell = null,
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：已请求取消（活跃路线的取消属性，跨重启保持）；最近一条已结束路线的路线号与终态（无活跃路线时有值）；
    // yzc: 下发结果未知（与 Freeze 独立：落库待对账同时成立时 Freeze 显示 PersistFault，这里仍为 true）
    bool CancelPending = false,
    string? LastRouteId = null,
    RouteStatus? LastRouteStatus = null,
    bool DispatchUnknown = false,
    // yzc: 【章节12-Shk-策略模块】E-13：最近一个已结束请求的号与结局（墓碑，同号再提交据此确定拒绝；不落库，同 LastCompletedRequestId）
    string? LastEndedRequestId = null,
    RequestOutcome? LastEndedOutcome = null);

/// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10：人工处置指令的结果（§8.13 处置界面据此提示操作员）</summary>
public enum ManualOutcome {
    Done,       // yzc: 已执行
    Rejected,   // yzc: 已拒绝（状态与占用不变，Message 说明原因，并记 VehicleStateRejected 审计）
    Pending,    // yzc: 待确认：人工登记已向适配层发出"作废全部命令"，等确认事件（RequestId）后才提交；超时 / 失败即拒绝
}

/// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10：人工处置结果。RequestId 只在 Pending 时有值（与确认事件对应）</summary>
public sealed record ManualResult(ManualOutcome Outcome, string Message, string? RequestId = null) {
    public bool Accepted => Outcome != ManualOutcome.Rejected;
    public static ManualResult Ok(string msg) => new(ManualOutcome.Done, msg);
    public static ManualResult No(string msg) => new(ManualOutcome.Rejected, msg);
}

/// <summary>yzc: 编排层：冻结新增许可的独立原因（不复用 DispatchUnconfirmed）</summary>
public enum StoreFreeze {
    DispatchUnknown,    // yzc: #3 下发抛异常，结果未知：保留新路线，同号重发直到成功或超时转收尾
    PersistFault,       // yzc: #15 落库失败后的补偿也失败：内存已回到旧状态，库里状态未知，每拍重写对账，成功才解冻
}

/// <summary>yzc: 活跃 Route 视图（甘特图、路径绘制用）</summary>
// yzc: 【章节10-Shk-指令与任务状态机】E-11：增进入原因、收尾意图（收尾中将以哪个终态结束）、是否已请求取消
public record RouteView(int RmsId, Route Route, RouteStatus Status, RouteStateCause? Cause = null, RouteStatus? Intent = null, bool CancelPending = false);

/// <summary>yzc: 等待图的一条边（方案 §9.1）</summary>
public record WaitEdgeView(int FromRmsId, int ToRmsId, int Step, WaitReason Reason);

/// <summary>yzc: 整个场地的只读快照，界面每次刷新取一次</summary>
public record SiteSnapshot(
    int NowTick,
    SiteRunState RunState,
    IReadOnlyList<VehicleView> Vehicles,
    IReadOnlyList<RouteView> Routes,
    IReadOnlyList<Lease> Leases,
    IReadOnlyList<WaitEdgeView> WaitEdges,
    IReadOnlyList<Alarm> Alarms,
    // yzc: 【章节8.4-Shk-执行期占用】结构化审计事件（RouteReplaced / StopEvidenceHandled / ClosingStalled），最近 1000 条，按 Seq 递增
    IReadOnlyList<KernelAuditEvent>? Audit = null,
    // shk：快照版本号——循环线程每构造一次快照加一，严格单调，反映内核状态的先后；策略层据此识别"拿着旧快照晚到"的组合，
    // shk：避免两个线程用新旧快照交替刷新车辆代次（代次抖动导致网关误判依据过期）。0 = 来源不提供版本（测试替身）【迁移方案§5-C-8】
    long Version = 0);

/// <summary>yzc: 人工处置指令（方案 §8.11）</summary>
public abstract record ManualCommand {
    /// <summary>隔离一格（长期障碍）</summary>
    public sealed record QuarantineCell(int CellIdx, string Reason) : ManualCommand;
    /// <summary>解除隔离（解除前内核校验该格不在任何车的占用内）</summary>
    public sealed record ReleaseQuarantine(int CellIdx) : ManualCommand;
    /// <summary>yzc: 【章节8.1-Shk-资源类型】停用设施（提升机 / 充电位：坏桩、检修）：之后不再签发需要它的步；已持有的车不收回，已压着成员格的车可以离开</summary>
    public sealed record QuarantineResource(Resource Resource, string Reason) : ManualCommand;
    /// <summary>yzc: 【章节8.1-Shk-资源类型】恢复已停用的设施</summary>
    public sealed record ReleaseResourceQuarantine(Resource Resource) : ManualCommand;
    /// <summary>人工登记车的位置（车被搬走后），车转"定位中"</summary>
    // yzc: 【章节8.3-Shk-车辆状态机】E-10：状态类人工命令增可选操作人（进状态写组与审计，§8.13 追责）
    public sealed record RegisterPosition(int RmsId, int CellIdx, string? Operator = null) : ManualCommand;
    /// <summary>故障 / 维护车退出处置，车转"定位中"，等第一条 Confirmed</summary>
    public sealed record ExitMaintenance(int RmsId, string? Operator = null) : ManualCommand;
    /// <summary>人工把车转为维护（接管）</summary>
    public sealed record EnterMaintenance(int RmsId, string Reason, string? Operator = null) : ManualCommand;
    /// <summary>取消车当前 Route</summary>
    public sealed record CancelRoute(int RmsId, CancelMode Mode) : ManualCommand;
    /// <summary>yzc: 避让规格 §16.3：人工明确授权恢复自动处理——清除该车请求的"待人工"标记，重置期限起点与重试 / 无进展计数（请求身份与原目标不变）</summary>
    public sealed record ResumeRequest(int RmsId) : ManualCommand;
}

/// <summary>yzc: 【章节13-编排层】一次业务移动提交的参数（单写者收件箱里"业务移动请求"消息的载荷，回放日志按它重放）</summary>
// shk：线 B 补 ClaimVersion（业务认领版本，落 route / vehicle_intent / vehicle_runtime.claim_version）【迁移方案§2.3.8】
public sealed record SubmitMoveRequest(int RmsId, int GoalCellIdx, int Priority, string? JobId, bool DryRun, DateTime? JobCreatedUtc, string? RequestId,
                                       long? ClaimVersion = null);

/// <summary>
/// yzc: 内核唯一入口（方案 §13）。实现类 SiteRuntime：每场地一个，所有入口作为消息进同一个收件箱，由单写者循环依次执行。
/// yzc: demo 由界面定时器在同一线程上依次驱动"仿真适配器 Step → Pump"，同步入口 = 投递并等待处理完，因此结果可复现。
/// yzc: 【章节13-编排层】异步入口（*Async）投递后不阻塞调用线程；默认实现退化为同步调用，供只包装同步入口的装饰类使用
/// </summary>
public interface ISiteRuntime {
    /// <summary>第三个端口：适配层每段下发前问询</summary>
    ISegmentPermitPort PermitPort { get; }

    /// <summary>注册车辆：车型 ModelId 必须已在构造时提供对应适配器；车进入"定位中"，等第一条 Confirmed</summary>
    void RegisterVehicle(int rmsId, string modelId, Pose start, double timingMultiplier = 1.0);

    /// <summary>提交移动请求：规划 → 提交软预约 → 落库 → 下发；作业中的车从 GrantedStep 起重规划</summary>
    // yzc: dryRun=true 只规划不提交（WCS 试算，方案 §13）
    // yzc: 编排层 #7/#12：jobCreatedUtc = 作业创建时间（有就用它排序），不传则取首次提交的 UTC；同一请求的重试 / 续程 / 重启都沿用
    // yzc: 避让规格 §14.2：requestId = 业务提供的请求身份（null 时内核生成）；同号同目标重复提交幂等（返回当前状态、不刷新时间），同号改目标拒绝
    // shk：claimVersion = 业务认领版本（可空：内部 / 人工移动），随作业上下文落库【迁移方案§2.3.8】
    MoveResult SubmitMove(int rmsId, int goalCellIdx, int priority = 0, string? jobId = null, bool dryRun = false, DateTime? jobCreatedUtc = null,
                          string? requestId = null, long? claimVersion = null);

    /// <summary>人工处置</summary>
    ManualResult Manual(ManualCommand cmd);   // yzc: 【章节8.3-Shk-车辆状态机】E-10：返回执行结果（已执行 / 已拒绝 / 待确认），处置界面据此提示

    /// <summary>定时拍：推进拍号、更新 Delay、扫停滞与挂起超时、判环、预放行。由宿主按 TickMs 周期调用</summary>
    void Pump();

    /// <summary>只读快照</summary>
    SiteSnapshot Query();

    /// <summary>重置（界面"重置"按钮用）</summary>
    void ResetAll();

    /// <summary>
    /// yzc: v0.7A 重启重建（方案 §8.9）：进程重启后、注册任何车之前调用一次。从 IKernelStore 载入车辆、Route、水位、
    /// yzc: 残余占用、附加冻结格与资源账本，场地转 Recovering；各车首条 Confirmed 判自洽，全部有结论或超时后自动转 Running。
    /// </summary>
    void Recover();

    // ==================== yzc: 【章节13-编排层】对外接口的异步形式与快照订阅 ====================

    /// <summary>yzc: 注册车辆（异步）</summary>
    Task RegisterVehicleAsync(int rmsId, string modelId, Pose start, double timingMultiplier = 1.0) {
        RegisterVehicle(rmsId, modelId, start, timingMultiplier);
        return Task.CompletedTask;
    }

    /// <summary>yzc: 提交移动（异步）：规划 → 提交 → 落库 → 下发；规划在线程池对不可变快照执行，结果作为"规划结果提交"消息进收件箱</summary>
    Task<MoveResult> SubmitMoveAsync(int rmsId, int goalCellIdx, int priority = 0, string? jobId = null, bool dryRun = false,
                                     DateTime? jobCreatedUtc = null, string? requestId = null, long? claimVersion = null) =>   // shk：线 B 补 claimVersion【迁移方案§2.3.8】
        Task.FromResult(SubmitMove(rmsId, goalCellIdx, priority, jobId, dryRun, jobCreatedUtc, requestId, claimVersion));

    /// <summary>yzc: 人工处置（异步）</summary>
    Task<ManualResult> ManualAsync(ManualCommand cmd) => Task.FromResult(Manual(cmd));

    /// <summary>yzc: 重启重建（异步），注册任何车之前调用一次</summary>
    Task RecoverAsync() {
        Recover();
        return Task.CompletedTask;
    }

    /// <summary>
    /// yzc: 快照订阅 = Query() 的推送形式：单写者循环每处理完一批消息、场地有可见变化时发布一次（带变化车辆号）。
    /// yzc: 在独立发布任务上按序回调，订阅者只读，不能回写内核状态；默认实现不推送
    /// </summary>
    event Action<SiteSnapshotPush>? SnapshotPublished { add { } remove { } }
}
