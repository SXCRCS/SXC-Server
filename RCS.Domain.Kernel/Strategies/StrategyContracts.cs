using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/StrategyContracts.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies;

// yzc: 策略规格 §2 —— 策略层目标契约（demo 落地版）。
//      策略决策是纯函数：只读 StrategySnapshot（一轮只取一次、同 BuildId），不写库、不调 SubmitMove、不读壁钟/随机数。
//      执行（认领→提交→确认/释放）由 Execution/DispatchCoordinator 完成。

#region 基础值类型

/// <summary>yzc: 目标位姿：层 + 格 + 允许到达姿态（null = 任意轴）。</summary>
public sealed record PoseGoal(int Layer, int CellIdx, IReadOnlyList<TravelAxis>? AllowedAxes = null)
{
    public bool Accepts(Pose p) => p.Layer == Layer && p.CellIdx == CellIdx && (AllowedAxes is null || AllowedAxes.Contains(p.Axis));
}

/// <summary>
/// yzc: 规格 §2 的 RoutePurpose。为避免与 Contracts.RoutePurpose（内核路线用途：业务/退让/授权移位）重名，这里叫 DispatchPurpose。
/// </summary>
public enum DispatchPurpose { JobEmpty, JobLoaded, Charging, Relocation, LayerRebalance, Evasion, Manual }

/// <summary>yzc: 不可派标记（规格 §2 Vehicles 字段 / §3.2 候选硬过滤）。【章节12-Shk-策略模块】E-12：由 Rules/DispatchEligibility.Blocks 唯一映射。</summary>
[Flags]
public enum VehicleBlock
{
    None = 0,
    Recovering = 1,        // yzc: 场地恢复期不规划（§13）
    Continuation = 2,      // yzc: 退让续程期间不算空闲（§9.2）
    Pending = 4,           // yzc: 内核排队槽非空
    CancelRequested = 8,   // yzc: 【章节12-Shk-策略模块】E-12：由 VehicleView.CancelPending 置位（原定义了从不置位）
    DispatchUnknown = 16,  // yzc: 下发结果未知冻结
    Closing = 32,          // yzc: 收尾中（无停稳证据）
    ManualRequired = 64,
    Frozen = 128,          // yzc: 持久化故障等冻结
    AwaitingConfirm = 256, // yzc: 【章节12-Shk-策略模块】E-12：待终点确认（原并入 Pending，语义不同，单独成位；映射见 Rules/DispatchEligibility）
}

/// <summary>yzc: 电量样本（规格 §4.3：至少 RmsId/SoC/SampleUtc/Sequence）。</summary>
public sealed record EnergySample(double SocPercent, DateTime SampleUtc, long Sequence);

/// <summary>yzc: 车型能力（§3.2 能力匹配）。</summary>
public sealed record VehicleCapability(double MaxLoadKg = double.MaxValue, string? ForkKind = null, IReadOnlyList<int>? ReachableLayers = null);

/// <summary>yzc: 作业能力要求。</summary>
public sealed record JobRequirement(double LoadKg = 0, string? ForkKind = null);

/// <summary>yzc: 作业所在巷道（§3.2 巷道作业占用票据）：EntryEnd 0=从巷道 Cells[0] 端进入，1=从末端进入；Ordinal=作业格在巷道中的序号。</summary>
public sealed record JobLaneRef(int LaneId, int EntryEnd, int Ordinal);

/// <summary>yzc: 作业状态（真源在业务作业存储，§1.3）。</summary>
public enum JobStatus { New, Claimed, Dispatched, Queued, PickedUp, InService, Completed, Closing, Cancelled, ManualRequired }

/// <summary>yzc: 业务意图种类：搬运作业 / 充电 / 移位（§8 每车一个活动意图，三者共用同一认领协议）。</summary>
public enum IntentKind { Transport, Charging, Relocation }

#endregion

#region 快照

/// <summary>yzc: 快照中的车辆（§2 Vehicles 最小字段）。</summary>
public sealed record StrategyVehicle(
    int RmsId,
    string ModelId,
    double TimingMultiplier,
    VehicleState State,
    Pose Pose,
    MotionContext Context,            // yzc: 真实上下文（Height/Load 用实际值，不硬编码 Low/Empty）
    string? RouteId,
    string? RequestId,
    long Generation,                  // yzc: 车局部代次（§3.8 局部代次语义）
    VehicleBlock Blocks,
    EnergySample? Energy,
    string EnergyModelVersion,
    VehicleCapability Capability,
    string? ActiveClaimJobId,         // yzc: 作业存储中的活动认领（作业/充电/移位），非空即不可派新单
    DispatchPurpose? ActivePurpose,
    double RemainingIntentEnergyWh = 0,   // yzc: 在途车剩余意图能耗估算（§4.2 在途处置）
    Pose? RemainingIntentEndPose = null,
    IReadOnlyList<int>? HeadingLayers = null);   // 正在换层去的层（路线终点、排队目标、认领的作业 / 充电 / 移位），按先后，最后一个是最终层；不含当前层，没有为 null

/// <summary>yzc: 快照中的作业（§2 Jobs）。</summary>
public sealed record StrategyJob(
    string JobId,
    int Segment,
    PoseGoal Pickup,
    PoseGoal Dropoff,
    int Priority,
    DateTime OrderTimeUtc,
    int? DeadlineTick,
    long Version,
    JobStatus Status,
    JobRequirement Requirement,
    string? ServicePointKey = null,   // yzc: 独占服务点/同货物互斥键：每轮只准入原键最前的一单
    string? PortKey = null,           // yzc: 容量口键：容量由 Ports 给出
    JobLaneRef? Lane = null,
    bool PreconditionsMet = true,     // yzc: 依赖/货物可用等业务前置条件
    JobFlow Flow = JobFlow.Other,     // 入库 / 出库，按起终点是不是站台定
    int? PickupLane = null,           // 起点在哪条通道里
    IReadOnlySet<int>? Barred = null);   // 不能派的车：去取货的路刚被堵死，挡路的车还没动

/// <summary>yzc: 充电位只读视图（§2 Resources；一桩一 ChargingPoint，不用 Zone 计容量 §4.4）。</summary>
// yzc: ParkedBlocked = 物理占位车没有该桩的活动充电认领（只是停在桩上的空闲车），排队不会被它释放
public sealed record ChargerView(string Code, int Layer, int CellIdx, TravelAxis EntryAxis, bool Healthy, int? OccupiedByRmsId, int QueueLength,
    bool ParkedBlocked = false);

/// <summary>
/// yzc: 【章节12-Shk-策略模块】巷道只读视图（§3.2 巷道准入不做派车期容量限制 / §3.3 巷道拥堵软项）。
///      ActiveJobVehicles = 目标巷道当前有活动作业认领（已认领/已下发/取货后）的车数；QueuedJobs = 本巷 Queued 作业数。
///      LaneLoad = 二者之和，只进 LaneCongestionPenalty 软代价，不做硬过滤、不产生 LaneBusy 拒绝（ST-25）。
///      巷内不重叠由执行期方向锁（方案 §8.14）+ 判据①保证。Occupants 只用于诊断/展示；Busy = 有车在忙，派车排先后用，见 StrictOrderDispatchPolicy.OrderJobs。
/// </summary>
public sealed record LaneView(int LaneId, int CellCount, int ActiveJobVehicles, int QueuedJobs, IReadOnlyList<LaneOccupant> Occupants, bool Busy = false)
{
    public int Load => ActiveJobVehicles + QueuedJobs;
}
public sealed record LaneOccupant(int RmsId, int Ordinal, bool DrivingOut);

/// <summary>yzc: 他车有效计划的占用投影窗（[From,To) 拍；To=Tick.Forever 表示永久）。试算时剔除本车自己的窗（"自己的视图"）。</summary>
public sealed record OccupancyWindow(int RmsId, int Layer, int CellIdx, int From, int To);

/// <summary>yzc: 派车预算（§2 Budget / §3.8）。与调用参数必须一致，否则拒绝该轮。</summary>
public sealed record DispatchBudget(
    int MaxJobsScanned = 200,
    int MaxTrialsPerRound = 200,
    int SearchNodeLimit = 50000,
    long MaxPlanningExpansions = 2_000_000,
    long MaxMatchingOperations = 5_000_000,
    int EmergencyStopMs = 0);         // yzc: 0=不启用急停；启用后结果标"非确定"

/// <summary>yzc: 一轮派车的不可变快照（§2 StrategySnapshot）。由 Snapshot/StrategySnapshotBuilder 构造。</summary>
public sealed record StrategySnapshot(
    string SiteId,
    long BuildId,
    long ConfigVersion,
    int NowTick,
    DateTime EpochUtc,                // yzc: 拍号 0 对应的 UTC；作业截止已由构造方换算成 DeadlineTick
    DateTime NowUtc,
    double TickMs,
    SiteRunState RunState,
    IReadOnlyList<StrategyVehicle> Vehicles,
    IReadOnlyList<StrategyJob> Jobs,
    IReadOnlyList<ChargerView> Chargers,
    IReadOnlyList<LaneView> Lanes,
    IReadOnlyDictionary<string, int> PortRemaining,   // yzc: 容量口剩余票据数
    IReadOnlyList<OccupancyWindow> Occupancy,
    IReadOnlyList<int> BlockedCells,                  // yzc: 隔离格等永久不可入
    DispatchBudget Budget,
    int MinFollowGapTicks = 1,
    int PlanHorizonTicks = 600,
    IReadOnlyDictionary<int, InOutTurn>? InOut = null);   // 各层出入库轮到谁

#endregion

#region 试算

/// <summary>yzc: 单次搜索上限（节点数）。</summary>
public readonly record struct SearchLimit(int MaxNodes);

/// <summary>yzc: Unknown = 预算/急停截断，不得当作不可行或可行（§2）。</summary>
public enum TrialStatus { Ok, Infeasible, Unknown }

public sealed record TrialResult(TrialStatus Status, int DurationTicks, int ArrivalTick, Pose EndPose, double EnergyWh, int NodesUsed, string? Reason = null);

public sealed record JobTrialRequest(int RmsId, Pose From, int StartTick, PoseGoal Pickup, PoseGoal Dropoff,
    MotionContext BeforePickup, MotionContext AfterPickup, MotionContext AfterDropoff);

public sealed record JobTrialResult(TrialStatus Status, int T1, int Tpick, int T2, int Tdrop,
    int CompletionTick, Pose EndPose, double EnergyWh, int NodesUsed, string? Reason = null);

/// <summary>
/// yzc: 试算服务（§2）：实例绑定本轮不可变快照；不消耗路线序号、不写预约、不读活状态，可在锁外并行调用。
/// </summary>
public interface ITrialPlanner
{
    TrialResult Plan(int rmsId, Pose from, PoseGoal goal, MotionContext ctx, int startTick, SearchLimit limit);
    TrialResult StaticDuration(string modelId, double multiplier, Pose from, PoseGoal goal, MotionContext ctx, SearchLimit limit);
    // yzc: 整单复合试算：同一私有草稿内验证段1→取货停留→段2→卸货停留，不把两个独立 Plan 的 Ok 拼成整单 Ok
    JobTrialResult PlanJob(JobTrialRequest request, SearchLimit limit);
    /// <summary>yzc: 粗筛时间下界（§3.3 粗筛）：格距×车型最小单格耗时（已含倍率）；不可达返回 null。必须真为下界。</summary>
    long? LowerBoundTicks(int rmsId, Pose from, PoseGoal goal, LoadState load);
    /// <summary>yzc: 整单时间下界 = 段1下界 + 取货下界 + 载货段无冲突下界 + 卸货下界（§3.3 粗筛 LB）；不可达返回 null。</summary>
    long? JobLowerBoundTicks(JobTrialRequest request);
}

#endregion

#region 派车输出

public enum SkipReason
{
    NotScanned,            // 不再使用：本轮没看到的单只计数（AssignmentResult.NotReached），不逐单列
    PreconditionNotMet,
    ServicePointBusy,      // yzc: 同服务点/同货物本轮已有更前的一单
    PortFull,
    // yzc: 【章节12-Shk-策略模块】§3.2 / ST-25：巷道不做派车期容量限制，已删除 LaneAdmitLimit / LaneBusy / LaneOccupiedByOther（规格 §14 否决巷道作业令牌）
    NoCandidateVehicle,    // yzc: 无通过硬过滤的车
    CapabilityMismatch,
    LayerChangeForbidden,
    LayerFull,             // 本层没有能接单的车，要去的层车数又已到上限（Kernel:Layer:MaxVehicles），别层的车不能进
    EnergyInsufficient,
    EnergyUnknown,
    EndpointOccupied,      // 起点或终点被别的车占住（或被隔离），谁去都不可行：挂起等它离开，不试算
    Jammed,                // 能派的车去取货的路都被堵死，等挡路的车走开
    Infeasible,            // yzc: 已试算的候选全部确定不可行
    TrialUnknown,          // yzc: 有试算被预算截断（Unknown），且无可行边
    TrialBudgetExhausted,  // yzc: 候选未试算完就耗尽 MaxTrialsPerRound
    NotSelected,           // yzc: 有边但第一级 Hall 冲突落选（例：A、B 都只能用车1）
    MatchingBudgetExhausted,
}

/// <summary>yzc: 【章节12-Shk-策略模块】代价分解（§3.3，单位拍，全部非负）。LanePenaltyTicks = LaneCongestionPenalty × LaneLoad（软项，默认 0）。</summary>
public sealed record AssignmentCost(long DurationTicks, long CrossPenaltyTicks, long LatePenaltyTicks, long SocPenaltyTicks, long LanePenaltyTicks = 0)
{
    public long Total => checked(DurationTicks + CrossPenaltyTicks + LatePenaltyTicks + SocPenaltyTicks + LanePenaltyTicks);
}

public sealed record AssignmentBasis(long BuildId, long ConfigVersion, long VehicleGeneration, long JobVersion);

public sealed record Assignment(string JobId, int Segment, int RmsId, long CostTicks, int EtaTick,
    AssignmentCost CostBreakdown, AssignmentBasis Basis, int Priority, DateTime OrderTimeUtc, double JobEnergyWh);

public sealed record MatchingScope(IReadOnlyList<string> ScannedJobIds, IReadOnlyList<string> SelectedJobIds,
    IReadOnlyList<int> CandidateRmsIds, string KnownGraphHash);

/// <param name="Blockers">占住起点 / 终点的车号（没有被占为 null；被隔离时为空列表）</param>
public sealed record SkippedJob(string JobId, SkipReason Reason, string? Detail = null, IReadOnlyList<int>? Blockers = null);

public sealed record AssignmentResult(
    IReadOnlyList<Assignment> Assignments,
    IReadOnlyList<SkippedJob> Skipped,
    bool IsComplete,
    bool SelectionComplete,
    bool CostOptimal,
    MatchingScope Scope,
    int TrialsUsed,
    long PlanningExpansionsUsed,
    long MatchingOperationsUsed,
    string InputHash,
    bool Deterministic = true,        // yzc: 急停触发时为 false
    string? RejectedReason = null,    // yzc: 整轮拒绝原因（预算不一致/非 Running 等）
    int NotReached = 0);              // 排在后面、本轮没看的单数（车已配完，或试算预算用完）

#endregion

#region 策略接口（§2）

public interface IDispatchPolicy { AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget); }
public interface IChargingPolicy { IReadOnlyList<ChargingAdvice> Advise(StrategySnapshot snap, ITrialPlanner planner, ChargingMemory memory); }
public interface ILayerChangePolicy { LayerPreference Preference(StrategySnapshot snap); }

#endregion
