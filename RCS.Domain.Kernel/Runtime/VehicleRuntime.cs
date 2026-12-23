using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/VehicleRuntime.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// yzc: 覆盖式重发后旧 Route 的残余占用（方案 §8.4、§8.7A"覆盖时序"）：
/// yzc: 新 Route 第 0 步 = 旧 Route 的 GrantedStep 格；车要先把旧 Route 已许可的部分走完，
/// yzc: 这段 [Confirmed, Granted] 在车确认走到旧 Granted 之前一直算占用，不能因为换了 Route 就消失。
/// </summary>
internal sealed class ResidualRoute {
    public required Route Route;
    public int Confirmed;
    public int Granted;
}

/// <summary>
/// yzc: 【章节8.3-Shk-车辆状态机】E-10 §8.13 ②′ 两段式人工登记的待确认项：请求号（与适配层确认事件对应）、登记格、超时拍、操作人。
/// yzc: 待确认期间车已置"已请求取消"（不再签发、规划视图永久投影、对后车算阻塞方异常），占用与状态都不变
/// </summary>
/// <param name="MustMatchStopCell">登记格取自车的上报（不是人到现场填的）：确认时车已停到别的格就作罢，不按旧格登记</param>
internal sealed record PendingRegistration(string RequestId, int Cell, int DeadlineTick, string? Operator, bool MustMatchStopCell = false);

/// <summary>
/// yzc: 单车运行态（方案 §8.3、§8.4，T3/T4）。v0.7 的核心：
/// yzc: ① 执行期占用 = Route 上第 ConfirmedStep ~ GrantedStep 步的格（步序水位），不再有硬锁、续期、TTL；
/// yzc: ② 车辆状态机取代 SuspendReason；③ 只有单写者循环（SiteRuntime）能修改这里的字段。
/// </summary>
internal sealed class VehicleRuntime {
    public required int RmsId;
    public required string ModelId;
    public required IVehicleAdapter Model;
    public double TimingMultiplier = 1.0;

    // yzc: 【章节8.3-Shk-车辆状态机】§8.3 两维模型：生命周期 Life × 在线性 Online，两者正交分开存；只能经 SiteRuntime.Transit / SetOnline 写
    // yzc: （private set 由迁移入口通过 ApplyLife / ApplyOnline 改，其它代码只读）。原 State 字段与写了不读的 StateBeforeFreeze 删除
    public VehicleLife Life { get; private set; } = VehicleLife.Locating;
    public bool Online { get; private set; }
    public VehicleStateCause StateCause { get; private set; } = VehicleStateCause.Registered;
    public int StateSinceTick { get; private set; }
    public DateTime StateSinceUtc { get; private set; }   // yzc: 【章节8.3-Shk-车辆状态机】进入时刻的 UTC（落库用：拍号原点跨重启会变）
    // yzc: 【章节8.3-Shk-车辆状态机】E-10：当前生命周期的进入说明（如"设备故障 E42"，自环 / 在线性变化不改）与在线性最近变化时刻（离线超时、失联时长）
    public string StateDetail { get; private set; } = "";
    public DateTime OnlineSinceUtc { get; private set; }
    internal void ApplyLife(VehicleLife life, VehicleStateCause cause, int tick, DateTime utc, string detail) {
        Life = life; StateCause = cause; StateSinceTick = tick; StateSinceUtc = utc; StateDetail = detail;
    }
    internal void ApplyOnline(bool online, DateTime sinceUtc) { Online = online; OnlineSinceUtc = sinceUtc; }

    // yzc: 【章节8.3-Shk-车辆状态机】E-10 R2：状态写组写失败时暂存的"被删软预约路线号"——对账重写写组时照带，成功才清（移植落库时同事务删窗口的义务不丢）
    public IReadOnlyList<string> UnpersistedDroppedRouteIds = Array.Empty<string>();
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 R5：待适配层确认的人工登记（§8.13 ②′ 两段式）；不落库：崩溃后需重新登记，占用保持
    public PendingRegistration? PendingRegistration;
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 R3：重建时库里写组为"不在线"的离线起点；恢复超时置离线时沿用它，离线超时跨重启连续计
    public DateTime? RestoredOfflineSinceUtc;
    // shk：执行器已报"换层结束"（写过出车完成 6）的提升机编号：提升机租约要等它报了才释放（不落库：重启后由人工删除 / 完成换层指令组或人工登记兜底）
    public readonly HashSet<int> LiftsReleased = new();
    /// <summary>最近一条请求是去取放货的：它的认领。认领没关、车还在通道里，通道就一直归它（取放货时车没有路线）。只在内存，重启后不补</summary>
    public (string JobId, long ClaimVersion)? ServiceClaim;

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.3.1 对外状态投影：定位中 + 不在线 = 离线；可调度 + 有路线 = 作业中、无路线 = 空闲（由路线派生，单一真源）；
    /// yzc: 故障 / 维护不论在线性。全内核按它读，不再有独立的"空闲 / 作业中"存储
    /// </summary>
    public VehicleState State => VehicleStateRules.Project(Life, Online, Route != null);   // yzc: 【章节8.3-Shk-车辆状态机】E-10：投影规则只在 VehicleStateRules 一处

    // yzc: 最后确认位姿（"最后确认"不是"实时"，方案 §6.1）
    public Pose LastConfirmed = null!;
    public int ConfirmedAtTick;

    // yzc: 【章节6.3-Shk-位置事件】E-9 排序基准（§6.3.2）：原 S（LastSeqEpoch, LastSeq）与 T（LastDeviceUtc）两套口径合成一个基准——
    // yzc: 所有通过 F1 的事件都把它推到自己的排序键（含未确认事件、任何车辆状态）；随位置组落库（§8.6），重启随位置组恢复；
    // yzc: 兼容口径（未声明会话号）上线只清序号维；人工登记位置整体重置。只能经 SiteRuntime.Position.cs 改
    public PositionOrderKey OrderBasis = PositionOrderKey.Empty;
    // yzc: 【章节6.3-Shk-位置事件】E-9 连续回退计数（F1 丢弃 +1，通过 F1 清零）与"本轮已告警"标志（附录 A #37），不落库
    public int OrderRegressionStreak;
    public bool OrderRegressionAlarmed;
    // yzc: 【章节6.3-Shk-位置事件】E-9 违约告警限流：本轮已告警过的违约原因（收到合格事件后清空 = 新一轮）；不落库
    public readonly HashSet<string> ViolationAlarmed = new();
    // yzc: 【章节6.3-Shk-位置事件】E-9 各类非常规结果的累计次数（审计 Count 字段），不落库
    public readonly Dictionary<PositionEventOutcome, long> PositionOutcomeCounts = new();

    // yzc: 活跃 Route 与步序水位；无活跃 Route 时两者为 -1
    public Route? Route;
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：路线状态记录（八态 + 原因 + 收尾意图 + 取消属性 + 进入时刻），只能经 SiteRuntime.RouteState.cs 的唯一入口写（ApplyRouteState）。
    // yzc: 有活跃路线时 = 该路线的当前状态；路线结束后保留其终态记录（"最近一条路线结果"，快照 / 重启去重用）；从未有过路线为 null
    public RouteStateRecord? RouteState { get; private set; }
    public int RouteStateSinceTick { get; private set; }
    internal void ApplyRouteState(RouteStateRecord? s, int tick) { RouteState = s; RouteStateSinceTick = tick; }
    // yzc: 【章节10-Shk-指令与任务状态机】只读投影（原可写字段 RouteStatus 删除，杜绝散落赋值）；无路线时为最近终态，从未有路线为 Planned（兼容旧默认值）
    public RouteStatus RouteStatus => RouteState?.Status ?? RouteStatus.Planned;
    public int ConfirmedStep = -1;
    public int GrantedStep = -1;
    public ResidualRoute? Residual;

    // yzc: 编排层 #8~#10（W2）：当前活跃作业的上下文就是当前路线带的 Job（随路线落库），不在车上另存一份缓存，
    // yzc: 少一个要保持同版的副本。新请求排队不改它（排队请求带自己的键），让行与牺牲车选择用它，普通重试 / 续程用各自请求的键
    public JobContext? ActiveJob => Route?.Job;

    // yzc: 编排层 #28：本车当前的高度 / 载货状态，规划时作为本次搜索的固定输入；变化时规划代次加一，在途的旧规划结果不得提交。
    // yzc: 来源 = 适配层遥测 VehicleTelemetry.Load / Height（回放在取放货完成时上报），同步落库，重启随车重建（载货补全）
    public HeightState Height = HeightState.Low;
    public LoadState Load = LoadState.Empty;

    /// <summary>送货途中（路线、排队或续程是送货的）：一律按载货，不看车报的有货信号</summary>
    public bool Delivering => (Route?.Job ?? Pending?.Job ?? Continuation?.Job)?.Loaded == true;

    // yzc: 编排层 #4（PlanBasis 代次）：车辆状态、路线、已许可步、高度载货任一变化时加一；提交时与规划依据不符即丢弃重算
    public long Generation;

    // yzc: 编排层 #25：牺牲车环内可见性豁免——只绑定这条新路线：规划 / 提交时已排除这些环内车的失真软窗，判据② 与计划等待点保护
    // yzc: 也暂不对它们让行；本车在这条路线上的有效确认水位从第 0 步前推后解除，换路线 / 结束时清除
    public (string RouteId, IReadOnlySet<int> RmsIds)? YieldExempt;

    // yzc: 编排层 #6：许可落库失败后内存已回退、库里待写成"已释放"的租约（对账时先写回水位，再写这些释放）
    public readonly List<Lease> PendingLeaseReleases = new();

    // yzc: 越界上报格等附加冻结格（方案 §6.2 判据⑦：上报格与原范围都封）
    public readonly HashSet<int> ExtraCells = new();

    // yzc: UpdateKUn D-1 车尾格（方案 §8.4）：车头确认到达第 s 步时，车尾可能还压着进入该步动作占过的格。
    // yzc: 它是车辆记录上的字段，与路线无关；确认换格时替换，同格步保持不变，停稳/完成/人工登记清空。
    public readonly HashSet<int> TailCells = new();

    // yzc: 当前挂起：被谁挡（方案 §9.1 等待图由它派生）
    public PermitBlocker? HoldBlocker;

    // yzc: 段许可更新 §8.9 开发规格 3.6：待重评估（Defer / 位置型截断）。与 HoldBlocker 互斥：没有"谁挡我"，不进等待图、不设挂起计时；
    // yzc: 每拍重算，停在许可末端超过 PendingReevalTimeoutTicks 拍告警一次。PendingAlarmTick 用于告警限流
    public bool PendingReeval;
    public int PendingSinceTick;
    public DeferCause PendingCause;   // yzc: 段许可更新 细分原因（规划在途 / 下发未确认 / 无软预约窗口 / 位置型截断）
    public int PendingAlarmTick;

    // yzc: 段许可更新 §8.9 开发规格 Defer 条件 1/2：规划在途（规划请求已发出、结果未出）、下发未确认（已下发、适配层还没回 Accepted/Executing/位置）
    // shk：规划在途改为计数：同一辆车可能有两次提交同时在线程池规划，原 bool 会被先完成的一次清掉，后一次在途期间许可不再推迟；
    // shk：计数归零才算"无规划在途"（PlanningInFlight 只读派生，原有读取点不变）【迁移方案§5-C-11】
    public int PlanningInFlightCount;
    public bool PlanningInFlight => PlanningInFlightCount > 0;
    public bool DispatchUnconfirmed;

    // yzc: 投影顺延量（方案 §7.3），每拍更新
    public int DelayTicks;

    // yzc: 重规划计数（方案 §9.2，只做统计）。避让规格 §16.2：预算不再按"确认步推进"清零，改由 ReqProgress 按原目标距离创新低记账
    public int ReplanCount;
    /// <summary>最近几次临时退让的拍（算退让负担用，只在内存）</summary>
    public readonly List<int> EvadedAtTicks = new();
    /// <summary>正在退让：堵在哪个路段、从哪一拍开始（避让统计用，只在内存）</summary>
    public (int Segment, int Tick)? EvadeSince;
    // yzc: 避让规格 §16.2：当前业务请求的进展记账（按 RequestId 绑定，随临时退让 / 续程 / 重启不变；null = 没有未结束的请求）
    public RequestProgressRecord? ReqProgress;
    // yzc: 避让规格 §16.6：最近一次"业务移动在原目标完成"的请求身份，供业务判移动段完成
    public string? LastCompletedRequestId;
    // yzc: 【章节12-Shk-策略模块】E-13 请求生命周期唯一出口：上次内核操作收尾时本车执行槽（路线 / 排队 / 续程）持有的请求号；
    // yzc: 本次操作里写入点声明的结局提示（请求号 → 结局、路线号、说明；操作收尾即清）；墓碑 = 最近一个已结束请求的号与结局（不落库，同 LastCompletedRequestId）
    public HashSet<string> HeldRequests { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (RequestOutcome Outcome, string? RouteId, string Detail)> EndHints { get; } = new(StringComparer.Ordinal);
    public string? LastEndedRequestId;
    public RequestOutcome? LastEndedOutcome;
    // yzc: 避让规格 §16.4：车辆级提交版本（每次原子写组加一，重启从库里接着编）
    public long CommitVersion;
    // yzc: 避让规格 §16.5：当前待发命令（随写组落库；发送 / 未知 / 接受时更新）
    public DispatchCommandRecord? Command;
    // yzc: 避让规格 §16.3：排队 / 续程定时重试的下一拍（场地没变化时也按节拍重试），以及每拍"同一请求最多试一次"的去重
    public int NextRetryTick;
    public int LastTrialTick = int.MinValue / 2;

    // yzc: 【章节8.2-Shk-两层占用】原 LaneLeases（巷道 → 租约号）删除：车持有哪些资源只从资源账本按持有车索引读（ResourceLedger.OwnedBy），
    // yzc: 不在车上另存一份要同步的副本；重启后也不用"挂回"

    public double BatteryPercent = 100;

    // yzc: 最近一次 GrantedStep 增大的拍：停滞计时从"有许可且该走"那一刻算起，避免长时间挂起后一拿到许可就被误判停滞
    public int LastGrantTick;

    // yzc: 已请求取消：不再签发新许可，等适配层回报 Cancelled + 停稳步。
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：改为派生量——活跃路线带取消属性（随位置组落库、跨重启保持），或有待适配层确认的人工登记（§8.13 ②′）。
    // yzc: 原来是车上的可写布尔量：不落库（重启后被取消的作业续跑复活）、EndRoute 一律清（待确认登记还在时也清）
    public bool CancelPending => Route != null && RouteState?.CancelMode != null;
    public bool CancelRequested => CancelPending || PendingRegistration != null;
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：在等停稳证据（收尾中或取消中）——收尾滞留 / 取消滞留同一套计时（ClosingSinceTick）与处置
    public bool AwaitsStopEvidence => IsClosing || CancelPending;

    // yzc: 排队待重试的移动请求（方案 §13：规划失败按统一优先序重新排队）；同一车只保留最新一条。
    // yzc: 编排层 #7：带原作业上下文（完整定序键），经 SiteRuntime.SetPending 同步落库
    public PendingRecord? Pending;

    // yzc: 避让模块（方案 §9.2 临时退让、§13）：临时退让的续程请求——单独一槽、优先于 Pending；
    // yzc: 临时路线结束后按排队规则重规划到原终点；业务再次提交不覆盖也不撤销，只有显式取消原作业 / 人工登记位置才撤销
    public ContinuationRecord? Continuation;

    // yzc: 编排层 #16：位置组（已确认步 + 车尾 + 残余 + 最后确认位姿）的车辆级单调版本，每次写位置组前加一；重启时从库里接着编
    // shk：线 B：改名 SnapshotVersion，扩大为整行单车快照的唯一版本——每次组装快照（任何车辆写）加一，重启从库里接着编【迁移方案§2.3.8】
    public long SnapshotVersion;
    // shk：线 B 补齐 v0.4 列：最近一次写成的带操作身份写的操作号（Guid.Empty = 尚无）、冻结前对外状态（D-1，只供展示）、
    // shk：最近一次写成的车辆状态写组（整行快照的状态列只取它：状态只由状态写组 / 对账写组改变，写失败未对账前库里保持旧写组，与改造前分组写语义一致）【迁移方案§2.3.8】
    public Guid LastOperationId;
    public VehicleState StateBeforeFreeze = VehicleState.Unregistered;
    public VehicleStateRecord? PersistedStateRecord;

    // yzc: 编排层 #3/#15（ADR-04）：新增许可冻结的独立原因——DispatchUnknown（下发结果未知，同号重发）/ PersistFault（落库待对账）。
    // yzc: 冻结只挡新增许可与新提交，不撤销已获许可；FreezeSinceTick 用于重发超时，FreezeRetryTick 是下一次重发 / 对账的拍
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：两种冻结拆成两组独立字段，可同时成立、各自计时、各自解除（原单值 Freeze 会被落库待对账覆盖，
    // yzc: 对账成功一并清空 → 同号重发义务丢失，"下发未确认"Defer 永远挂着）。对外 Freeze 为投影：落库待对账优先
    public bool DispatchUnknown;
    public int DispatchUnknownSinceTick;
    public int DispatchRetryTick;
    public bool PersistFaulted;
    public int PersistFaultSinceTick;
    public int PersistRetryTick;
    public StoreFreeze? Freeze => PersistFaulted ? StoreFreeze.PersistFault : DispatchUnknown ? StoreFreeze.DispatchUnknown : null;
    public string? PersistStaleRouteId;   // yzc: #15 对账时要从库里删掉的新路线号（内存已回到旧路线）

    // yzc: 编排层 #14c：已收到当前路线的 Completed，但完成判据（c*=G=末步、无残余、无附加冻结格）还没满足——"待终点确认"，每次确认后重查
    public bool CompletedReported;

    // yzc: 编排层 #14a：收尾中 = 路线已失败 / 拒绝 / 取消（或下发重发超时），还没有有效停稳证据；占用保持，只等停稳证据或人工登记
    // yzc: 【章节10-Shk-指令与任务状态机】E-11：收尾中是显式状态 Closing（原来用"有路线 ∧ 状态 = 失败"隐式表示，取消引起的收尾也显示成失败）
    public bool IsClosing => Route != null && RouteStatus == RouteStatus.Closing;

    // yzc: 【章节8.4-Shk-执行期占用】§9.4 收尾滞留计时：进入收尾中的拍（之后每次有效确认推进刷新——"一直不动"才计），
    // yzc: 以及是否已经发过"要求补报停稳步"告警（每次进入收尾只发一次）
    public int ClosingSinceTick;
    public bool ClosingEvidenceRequested;
    // yzc: 【章节9.4-Shk-死锁与活性】完成滞留（L5）：已向适配层要过终态的路线号，每条路线只要一次
    public string? FinishEvidenceRouteId;

    // yzc: 【章节8.4-Shk-执行期占用】已被覆盖式重发替换的旧路线（最近几条）：路线号 + 替换瞬间的已许可步（= 新路线第 0 步）。
    // yzc: 旧路线的停稳步可能在残余已走完 / 根本没生成残余（G=C）之后才到——停稳步承诺覆盖该车全部后续命令（含已收下的新路线），
    // yzc: 不能因为"路线号对不上"就静默丢弃（原实现的缺口），要据此判断新路线是否已在适配层作废
    public readonly List<(string RouteId, int GrantedAtReplace)> SupersededRoutes = new();

    // yzc: 编排层 #23：占用无法按计划预计释放的车——冻结车、收尾中、已请求取消（停在许可末端后不再走），规划视图里一律按 [当前拍, Forever) 投影
    // 停滞未动、重启后等空闲的车同样预计不了何时释放
    public bool HoldsIndefinitely => IsFrozen || IsClosing || CancelRequested || IsStalled || AwaitsIdle;

    /// <summary>重启前带着路线的车：执行器里已没有这条路线，不续跑、不重规划，等空闲证据后按实际位置登记、作业重新派；路线结束即自动失效</summary>
    public bool AwaitIdleAfterRestart;
    public bool AwaitsIdle => AwaitIdleAfterRestart && (Route != null || Residual != null);

    /// <summary>停滞标记（路线号 + 当时的确认步 / 许可步）：车一推进、换路线或拿到新许可就自动失效</summary>
    public (string RouteId, int Confirmed, int Granted)? StallMark;
    public (string RouteId, int Confirmed, int Granted)? ProgressMark =>
        Residual is { } rs ? (rs.Route.RouteId, rs.Confirmed, rs.Granted) : Route is { } rt ? (rt.RouteId, ConfirmedStep, GrantedStep) : null;
    public bool IsStalled => StallMark is { } m && m == ProgressMark;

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

    public bool HasRoute => Route != null;

    /// <summary>停在路上等：有挂起原因，走到了许可末端，手里没有还能走的步。跟着走的车不算；收尾中、已请求取消的不算</summary>
    public bool IsHalted => State == VehicleState.Working && HoldBlocker != null && !IsClosing && !CancelRequested && !HasUnwalkedGrant && !HasUnwalkedResidual;

    // yzc: 冻结态：离线 / 定位中 / 故障 / 维护——占用不再变化，规划期投影为 [当前拍, Forever)
    // yzc: 【章节8.3-Shk-车辆状态机】§8.3.1 冻结 = 非（可调度且在线）
    public bool IsFrozen => !(Life == VehicleLife.Schedulable && Online);

    /// <summary>yzc: UpdateKUn D-1：执行期占用（方案 §8.4）=
    /// 水位占用（第 ConfirmedStep 步的格 ∪ ⋃ Footprint(s), s∈(ConfirmedStep,GrantedStep]）
    /// ∪ 车尾格 ∪ 残余占用 ∪ 附加冻结格；无 Route 时为最后确认格 ∪ 车尾格 ∪ 残余 ∪ 冻结格。</summary>
    public HashSet<int> OccupiedCells() {
        var set = new HashSet<int>();
        if (Route != null && ConfirmedStep >= 0) {
            set.Add(Route.Poses[ConfirmedStep].CellIdx);                       // yzc: 第 已确认步 步的格
            for (int s = ConfirmedStep + 1; s <= GrantedStep && s < Route.Poses.Count; s++)
                foreach (var c in FootprintOf(Route, s)) set.Add(c);           // yzc: 区间内各步动作的占格并集
        } else {
            set.Add(LastConfirmed.CellIdx);
        }
        foreach (var c in TailCells) set.Add(c);                               // yzc: UpdateKUn D-1 车尾格
        if (Residual != null) {
            set.Add(Residual.Route.Poses[Residual.Confirmed].CellIdx);
            for (int s = Residual.Confirmed + 1; s <= Residual.Granted && s < Residual.Route.Poses.Count; s++)
                foreach (var c in FootprintOf(Residual.Route, s)) set.Add(c);
        }
        foreach (var c in ExtraCells) set.Add(c);
        return set;
    }

    /// <summary>yzc: UpdateKUn D-1：第 s 步动作的占格（直行/换向 = {上一步格, 本步格}，其余 = {本步格}）。
    /// yzc: 段许可更新 §8.9 开发规格：合法停点的 Entry(s) 也用它，所以改为 public</summary>
    public List<int> FootprintOf(Route r, int s) {
        if (s <= 0 || s >= r.Poses.Count) return new List<int> { r.Poses[Math.Clamp(s, 0, r.Poses.Count - 1)].CellIdx };
        var action = r.Actions[s] ?? new MoveAction(MoveKind.MoveStraight);
        return Model.Footprint(r.Poses[s - 1], r.Poses[s], action).ToList();
    }

    /// <summary>yzc: UpdateKUn D-1：确认到达第 s 步时更新车尾格。
    /// yzc: 模式：AlwaysOn（#28 否，doc 默认）/ AlwaysOff（#28 是）/ CrossAxisMovingOnly（仅目标格轴=Cross 且仍在行进时算）。</summary>
    public void UpdateTailCells(Route r, int s, bool hasMoreGranted, TailCellMode mode) {
        if (mode == TailCellMode.AlwaysOff) { TailCells.Clear(); return; }
        if (mode == TailCellMode.CrossAxisMovingOnly) {
            if (!hasMoreGranted) { TailCells.Clear(); return; }                       // yzc: 停在段尾等许可 → 车尾空
            if (s <= 0 || s >= r.Poses.Count) { TailCells.Clear(); return; }
            if (r.Poses[s].Axis == TravelAxis.Main) { TailCells.Clear(); return; }    // yzc: 母轨道直行 → 车尾空
        } else if (s <= 0 || s >= r.Poses.Count) { TailCells.Clear(); return; }
        int cur = r.Poses[s].CellIdx, prev = r.Poses[s - 1].CellIdx;
        if (cur == prev) return;                                            // yzc: 同格步（等待/原地）车尾格不变
        TailCells.Clear();
        foreach (var c in FootprintOf(r, s)) if (c != cur) TailCells.Add(c); // yzc: Footprint − {第 s 步的格}
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】有效确认步 c*（§6.3.5）：从第 ConfirmedStep 步起，连续与它同格、且占格只有本格的步中，
    /// yzc: 不超过 GrantedStep 的最后一步。原地换向 / 等待这类不换格的步位置事件推不动，用 c* 判"走到许可末端"。无路线返回 -1
    /// </summary>
    public int EffectiveConfirmedStep() {
        if (Route is not { } r || ConfirmedStep < 0) return -1;
        return EffectiveStep(r, ConfirmedStep, GrantedStep);   // yzc: 【章节8.4-Shk-执行期占用】S1：循环抽成 EffectiveStep，当前路线与残余共用同一口径
    }

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】S1：c* 统一口径——从第 c 步起，连续与它同格、且占格只有本格的步中不超过 g 的最后一步（当前路线与残余路线共用）</summary>
    public int EffectiveStep(Route r, int c, int g) {
        int cell = r.Poses[c].CellIdx, s = c;
        while (s + 1 <= g && s + 1 < r.Poses.Count && r.Poses[s + 1].CellIdx == cell
               && FootprintOf(r, s + 1).All(x => x == cell)) s++;
        return s;
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5 已完成步校验：s ∈ (c, g] 且第 c 步到第 s 步全部同格（占格可含别的格，如伸叉取放——这正是 c* 不计、
    /// yzc: 要靠已完成步推进的那类步）。当前路线与残余共用；完成进度视同"已完成步 = 末步"
    /// </summary>
    public static bool IsValidCompletedStep(Route r, int c, int g, int s) {
        if (c < 0 || s <= c || s > g || s >= r.Poses.Count) return false;
        int cell = r.Poses[c].CellIdx;
        for (int i = c + 1; i <= s; i++) if (r.Poses[i].CellIdx != cell) return false;
        return true;
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】E-9：当前路线"走到第 s 步"（完成判据用）：c* ≥ s，或 s 作为已完成步能通过校验</summary>
    public bool ReachedStep(int s) => Route is { } r && ConfirmedStep >= 0
        && (EffectiveConfirmedStep() >= s || s == ConfirmedStep || IsValidCompletedStep(r, ConfirmedStep, GrantedStep, s));

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】S1：残余路线的有效确认步，无残余返回 -1</summary>
    public int EffectiveResidualStep() => Residual is { } rs ? EffectiveStep(rs.Route, rs.Confirmed, rs.Granted) : -1;

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】S1：当前路线还有未走完的许可（g &gt; c*）；停滞检测 / 收尾滞留 / 完成判据共用</summary>
    public bool HasUnwalkedGrant => Route != null && ConfirmedStep >= 0 && GrantedStep > EffectiveConfirmedStep();

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】S1：残余路线还有未走完的许可（残余 g &gt; 残余 c*）</summary>
    public bool HasUnwalkedResidual => Residual is { } r && r.Granted > EffectiveResidualStep();

    /// <summary>旧路线还没走完的那段（残余）预计还要走几拍；没有残余 = 0</summary>
    public int ResidualTicks => Residual is { } rs ? PlannedArrival(rs.Route, rs.Granted) - PlannedArrival(rs.Route, rs.Confirmed) : 0;

    /// <summary>yzc: 计划到达第 i 步的拍：第 0 步取窗口起点，其余取上一步窗口的终点（上一步窗口到"到达本步"为止，方案 §7.3）</summary>
    public static int PlannedArrival(Route r, int i) => i <= 0 ? r.Reservations[0].FromTick : r.Reservations[i - 1].ToTick;
}
