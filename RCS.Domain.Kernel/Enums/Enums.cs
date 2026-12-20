// shk：迁自 kernel-demo Scheduling.Contracts/Enums.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Enums，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Enums;

// yzc: v0.7 契约定稿（修复方案 T11）。枚举一次给全，demo 只实现其中一部分，
// yzc: 以后加多层、取放货、提升机时不再改契约。删除了 SuspendReason（由 VehicleState 取代，T4）。

/// <summary>格子类型（简化版）</summary>
// yzc: Charger = 充电位（可当终点、可停，不是禁停格；可通行方向由 AllowedOut 决定）
public enum CellType { Wall, Road, Cell, Inbound, Outbound, Charger }

/// <summary>有向出边掩码（4 位，与旧版 MapEdgeDirect / WCS_CELL.GroupDirection 位值一致）</summary>
[Flags]
public enum EdgeMask : byte
{
    None = 0,
    R = 1,
    L = 2,
    U = 4,
    D = 8,
    Horizontal = R | L,
    Vertical = U | D,
    All = R | L | U | D,
}

/// <summary>行走轴：Main（主轨道方向）/ Cross（与主轨道正交）</summary>
public enum TravelAxis { Main, Cross }

// yzc: v0.7 动作全集（方案 §3）：demo 实际只用到 MoveStraight / Turn90 / Wait，其余预留
public enum MoveKind { MoveStraight, Turn90, Turn180, PickUp, DropOff, ChangeLayer, Wait }

// yzc: 顶升高度与载货状态（方案 §3、§5.2），进入 MotionContext 参与耗时计算
public enum HeightState { Low, Mid, High }
public enum LoadState { Empty, Loaded }
public enum HeightProfileMode { None, TwoHeight, ThreeHeight }

// yzc: 车型种类；适配器按车型注册、无状态（方案 §5.1）
public enum VehicleKind { FourWay, Agv }

// yzc: 路由形态（方案 §5.2），互斥
public enum RoutingMode { FollowsPrescribedRoute = 0, AutonomousRouting = 1 }

// yzc: 设备能力位（方案 §5.2），数值只增不改
// yzc: UpdateKUn 硬件硬约束：车一次只能接收一段任务，上一段完成才收下一段 → SegmentQueue 必须为 0（不能预收下一段）。
// yzc: SegmentQueue = 1 表示"能预收下一段（流水线）"；本硬件不支持，置 0。
// yzc: 【章节8.3-Shk-车辆状态机】E-10：AsyncInvalidateAck = 适配层的"作废全部命令"异步生效——InvalidateCommandsAsync 返回只代表已发出，
// yzc: 以 CommandsInvalidated 确认事件为准（§8.13 ②′）。不声明 = 调用返回即已作废（只适用于作废在本地完成的适配层）
[Flags]
public enum DeviceCapabilities { None = 0, SegmentQueue = 1, InstantStop = 2, ReverseTravel = 4, AsyncInvalidateAck = 8 }

// yzc: 位置上报形态（方案 §5.3）
public enum PositionReportingKind { CellArrivalOnly, PeriodicCell, ContinuousPose }
public enum PositionSource { CellArrival, Periodic, Continuous }

/// <summary>Route 失败原因</summary>
public enum RouteFailReason {
    None,
    NoPath,               // 拓扑上不可达
    SearchLimitExceeded,  // yzc: 超出规划时域或节点上限（SiteMap 配置，方案附录 A #21）
    GoalOccupied,         // 终点格被长期占用，停不进去
    BlockedByParked,      // yzc: 被停着的空闲车挡住；移车由业务层决定（方案 §11.2C），内核只告警不自行移车
    BlockedByFrozen,      // yzc: v0.7 由 BlockedBySuspect 改名——被离线/故障/维护车的冻结占用挡住
    BlockedByQuarantine,  // 被人工隔离格挡住
}

// yzc: 【章节8.1-Shk-资源类型】资源种类（方案 §8.1）：Cell 只用于人工隔离（不存在格级持有）；Lift / ChargingPoint = 设施（独占）；Lane = 流向（方向锁）。
// yzc: 【章节8.1-Shk-资源类型】区域限额是执行期占用上的派生约束，不是账本资源（§8.15），故删 Zone；ChangeLayerPort 原本就不用，删除。
// yzc: 【章节8.1-Shk-资源类型】数值显式给定：落库存数值，删成员不得让其它成员改号（2 / 5 永久保留不复用）
public enum ResourceKind { Cell = 0, Lift = 1, ChargingPoint = 3, Lane = 4 }

// yzc: 资源账本状态（方案 §8.2）。删除了 Active/Suspect：执行期占用由水位表达，Suspect 由车辆状态表达
public enum LeaseStatus { Held, Quarantined, Released }

/// <summary>行进方向位域（巷道方向锁用）</summary>
[Flags]
public enum DirectionMask { None = 0, Positive = 1, Negative = 2, Both = 3 }

// yzc: v0.7 车辆状态机（方案 §8.3），取代 v0.6 的 SuspendReason 四种原因
public enum VehicleState {
    Unregistered,
    Offline,      // 失联：占用冻结
    Locating,     // 定位中：上线/重启/退出维护后，等第一条 Confirmed 判自洽
    Idle,         // 空闲：无活跃 Route，规划期投影 [当前拍, Forever)
    Working,      // 作业中：有活跃 Route，占用 = 已确认步 ~ 已许可步
    Fault,        // 故障：停滞超时 / 越界 / 设备故障，占用冻结，人工处置
    Maintenance,  // 维护：位置不自洽或人工接管，人工登记位置
}

// yzc: 【章节8.3-Shk-车辆状态机】§8.3 两维模型的"生命周期"维（内核内部存储；对外 VehicleState 由 生命周期 × 在线性 × 有无路线 投影得出）。
// yzc: 空闲 / 作业中不是存储的状态：Schedulable 的车有活跃路线即作业中，否则空闲（§1.3 单一真源）
public enum VehicleLife {
    Locating,      // 定位中（不在线时对外 = 离线）
    Schedulable,   // 可调度（对外 = 空闲 / 作业中，由路线派生）；不变量：可调度 ⇒ 在线
    Fault,         // 故障：人工处置态
    Maintenance,   // 维护：人工处置态
}

// yzc: 【章节8.3-Shk-车辆状态机】§8.3.2 状态迁移原因（迁移总表按 (来源, 目标) 限定允许的原因；处置界面 §8.13 按它分流）
public enum VehicleStateCause {
    Registered,            // 注册（初始化：定位中、不在线）
    Rebuilt,               // 重启重建（初始化：故障 / 维护保持，其余定位中）
    SelfConsistent,        // 定位自洽（§8.3.4）
    PositionInconsistent,  // 位置不自洽 / 空闲车报窗外（§6.3.4）
    WentOffline,           // 适配层离线事件
    CameOnline,            // 上线事件 / 有效确认（隐式上线）——只改在线性
    RecoveryTimeout,       // 恢复超时（§8.11 ⑤）——只改在线性
    Stalled,               // 停滞（§9.4）
    OutOfRange,            // 越界（§6.3.4 窗外）
    StopStepOutOfRange,    // 停稳步越界（§8.4）
    ClosingTimeout,        // 收尾滞留超时（§9.4）
    DeviceFault,           // 适配层故障事件
    ManualRegister,        // 人工登记位置（§8.13）
    ManualExit,            // 人工退出维护 / 故障
    ManualEnterMaintenance,// 人工转维护
    FinishTimeout,         // yzc: 【章节9.4-Shk-死锁与活性】完成滞留超时（§9.4，已到末步迟迟无终态）——只追加，不改已有成员数值
    OfflineTimeout,        // yzc: 【章节8.3-Shk-车辆状态机】E-10：定位中且不在线超过附录 A #38 → 转维护（§8.13"超时可转维护"）
}

// yzc: 场地运行状态（方案 §8.9、§1.3.5）：恢复中不签发许可；不变量被破坏时暂停
public enum SiteRunState { Recovering, Running, Paused }

// yzc: UpdateKUn D-1 车尾格计算方式（方案 §8.4、附录 A #28）：
// yzc:   AlwaysOn             = #28 为"否"（doc 默认）：确认到达即算车尾格（Footprint − 本步格）
// yzc:   AlwaysOff            = #28 为"是"（整车到位）：车尾格恒空
// yzc:   CrossAxisMovingOnly  = 仅"目标格轴 = Cross（货位轴）且车仍在行进（有后续许可）"时算车尾格；母轨道直行/停在段尾不算
public enum TailCellMode { AlwaysOn, AlwaysOff, CrossAxisMovingOnly }

// yzc: 段许可挂起原因 = 等待图的边类型（方案 §9.1）
public enum WaitReason {
    Occupied,       // 判据①：目标格在他车占用内
    YieldOrder,     // 判据②：顺序让行
    LaneDirection,  // 判据③：巷道对向 / 尽头巷道独占
    ResourceBusy,   // 判据④：提升机等资源被占
    Quarantined,    // 目标格被人工隔离（无对端车，不参与成环）
    ZoneFull,       // 判据④：区域限额已满（方案 §8.15）
    // yzc: 段许可更新 §8.9 开发规格 20261201：以下三种都没有对端车（BlockedByRmsId = null），不记挂起、不进等待图
    Positional,     // yzc: 段许可更新 判据⑤ 位置型截断（禁停块太远，先不批进去）；进待重评估
    NotReady,       // yzc: 段许可更新 现在判不了：场地非运行 / 车非作业 / 收尾中，或 Defer（规划在途 / 下发未确认 / 无软预约窗口）
    RouteExpired,   // yzc: 段许可更新 车不存在 / 路线号与当前路线不符（旧路线）
}

// yzc: 段许可更新 §8.9 开发规格：待重评估（Defer）的细分原因。对外契约仍只用 WaitReason（NotReady / Positional），
// yzc: 细分原因只在内核记账、快照（VehicleView.PendingCause）和"无阻塞方滞留"告警里体现，便于排查是哪一条判不了
public enum DeferCause {
    None,                 // yzc: 段许可更新 不在待重评估清单
    PlanningInFlight,     // yzc: 段许可更新 规划在途（新路线还没定）→ 对外 NotReady
    DispatchUnconfirmed,  // yzc: 段许可更新 下发未确认（车还没回 Accepted / Executing / 位置）→ 对外 NotReady
    NoReservation,        // yzc: 段许可更新 预约表里没有该路线的窗口（如重启后待重规划）→ 对外 NotReady
    Positional,           // yzc: 段许可更新 判据⑤ 位置型截断（Defer 或 GrantTruncated）→ 对外 Positional
}

// yzc: 适配层归一后的任务状态（方案 §2.4）；v0.7 增加 Cancelled，用于取消后回报停稳步
public enum KernelTaskStatus { Accepted, Executing, Completed, Failed, Rejected, Cancelled, Unknown }

// yzc: 内核侧 Route 状态（方案 §10）
// yzc: 【章节10-Shk-指令与任务状态机】E-11：八态——末尾追加 Closing（收尾中：已失败 / 拒绝 / 取消但无有效停稳证据，占用保持）与 Rejected（拒绝），
// yzc: 已有成员数值不变。终态 = Completed / Failed / Cancelled / Rejected；"已请求取消"是活跃路线的属性（RouteStateRecord.CancelMode），不是状态
public enum RouteStatus { Planned, Dispatched, Executing, Completed, Failed, Cancelled, Closing, Rejected }
// yzc: 【章节10-Shk-指令与任务状态机】E-11：路线状态迁移原因（§10 合法边表按 (来源, 目标) 限定允许的原因；审计 / 指令进度回写按它分流）。只追加，不改已有成员数值
public enum RouteStateCause {
    Committed,            // yzc: 路线提交写组成功（新路线初始化为已规划）
    DispatchReturned,     // yzc: 下发调用返回（或带接收证据的异常）→ 已下发
    ExecutionEvidence,    // yzc: Executing 进度 / 本路线的位置确认 → 执行中
    DeviceCompleted,      // yzc: 完成判据成立（§8.4 收回规则③）→ 完成
    DeviceFailed,         // yzc: 适配层报失败：带有效停稳步 → 失败；否则 → 收尾中（意图 = 失败）
    DeviceRejected,       // yzc: 适配层报拒绝：带有效停稳步 / 从未执行 → 拒绝；否则 → 收尾中（意图 = 拒绝）
    DeviceCancelled,      // yzc: 适配层报已取消：带有效停稳步 → 已取消；否则 → 收尾中（意图 = 已取消）
    OutOfRange,           // yzc: 位置越界（§6.3.4 窗外）→ 收尾中，车转故障
    StopStepOutOfRange,   // yzc: 停稳步越界（§8.4）→ 收尾中，车转故障
    DispatchTimeout,      // yzc: 下发结果未知超时（§13）→ 收尾中
    SupersededStop,       // yzc: 采信残余 / 已替换旧路线的停稳步（§8.4）→ 当前路线直接结束（失败，取消中则已取消），不经收尾
    Superseded,           // yzc: 覆盖式重发：旧路线 → 失败（只发审计，旧路线已许可未走完的部分另成残余占用）
    ManualCancel,         // yzc: 人工取消请求（只改取消属性，状态不变）
    ManualRegister,       // yzc: 人工登记位置（§8.13）→ 已取消；两段式待确认期间先置取消属性
}

// yzc: 避让规格 §14.2：路线用途。不新增避让业务作业：临时退让 / 授权移位只是同一请求下的不同执行路线
public enum RoutePurpose { BusinessMove, TemporaryEvasion, AuthorizedRelocation }

// shk：【P0-A】移动请求的来源（准入依据）。策略层 DispatchPurpose 由网关映射过来，内核不反向依赖策略层：
// shk：Business = 作业取 / 送货、移位、层均衡（必须带认领）；Charging = 充电（必须带认领，唯一可以充电位为终点的自动用途）；
// shk：Manual = 人工移车（不要求认领，可去充电位）；Evasion = 退让（不要求认领）
public enum MoveAuthority { Business, Charging, Manual, Evasion }

// shk：【P0-A】请求账本里一条移动请求的状态：Admitted = 已通过准入（规划中 / 排队 / 执行中 / 结果未知）；
// shk：Rejected = 确定拒绝（准入或内核同步拒绝，同号重发回同一结论）；Ended = 已经由请求唯一出口结束（结局见 Outcome）
public enum MoveRequestState { Admitted, Rejected, Ended }

// yzc: 避让规格 §16.5：待发命令（outbox）状态。Prepared = 已随原子写组落库、尚未发送；Sent = 发送调用已返回；
// yzc: Accepted = 收到本路线的接受 / 执行证据；Unknown = 发送抛异常，可能已送达（不能当没发过），同号重发并对账
public enum DispatchStatus { Prepared, Sent, Accepted, Unknown }

// yzc: 取消方式（方案 §2.4）：不支持 InstantStop 的车一律按 FinishCurrentSegment 执行
public enum CancelMode { Immediate, FinishCurrentSegment }

// yzc: 避让模块：Debug 加在末尾（不改已有数值），只用于完整级别的避让决策日志（方案 §11.1"完整 = 调试"）
public enum AlarmLevel { Info, Warning, Critical, Debug }

// yzc: v0.7 告警种类，与车辆状态机、活性规则对应
public enum AlarmKind {
    OutOfRange,             // 越界上报（方案 §6.2 判据⑦）
    VehicleOffline,         // 失联
    VehicleOnline,          // 重新上线
    PositionInconsistent,   // 重连 / 重启后位置不自洽 → 维护
    VehicleStalled,         // 停滞超时 → 故障
    PermitHoldTimeout,      // 段许可挂起超时
    BlockedByParked,        // yzc: 作业车被停着的空闲车挡住，供业务层决定是否移车（方案 §11.2C，内核不自行移车）
    DeadlockDetected,       // 等待图成环
    ReplanFailed,           // 重规划失败（绕不开）
    ReplanBudgetExhausted,  // 重规划预算耗尽 → 人工
    StaleEvent,             // 迟到的旧位置事件（计数）
    InvariantViolated,      // 在线不变量被破坏 → 场地暂停
    ManualAction,           // 人工处置记录
    KernelRecovery,         // yzc: 重启重建（方案 §8.9）：开始恢复、恢复超时转离线、恢复完成
    NoBlockerLinger,        // yzc: 段许可更新 §8.9 开发规格：无阻塞方滞留——在待重评估清单里、停在许可末端超过 PendingReevalTimeoutTicks 拍
    // yzc: 避让模块（方案 v0.7E §11）
    EvasionDecision,        // yzc: 避让决策日志（摘要 = Info；完整 = Debug），等级由 EvasionConfig.LogDetail 控制
    EvasionFailed,          // yzc: 无候选 / 降级链走完 / 无法避让（任何日志等级都输出）
    JobResequenceRequested, // yzc: 降级链"请求作业重排"：内核不自行取消作业，请业务层取消低优先级作业腾出路线（§9.2 级别 3）
    EvasionContinuation,    // yzc: 临时退让结束后续程到原终点（成功 / 撤销）
    // yzc: 避让规格批次 A
    RequestDeadlineExceeded, // yzc: §15.4 / §16.3：排队 / 续程 / 临时退让全程期限到，请求置待人工（保留请求与占用）
    ManualCheckRequired,     // 任务停在某一步、或车上方的货来历不明，等人到现场核对
    RecoveryInconsistent,    // yzc: §16.4：重启时路线用途 / 续程 / 待发命令关联对不上，保守保持占用，待人工
    AdapterContractViolation, // yzc: 【章节6.3-Shk-位置事件】E-9：适配层违约（缺声明的排序字段、序号与设备时间矛盾、排序键持续回退、已完成步校验不过）
}
