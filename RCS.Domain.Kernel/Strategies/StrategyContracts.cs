using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies;

// 策略层目标契约。
//      策略决策是纯函数：只读 StrategySnapshot（一轮只取一次、同 BuildId），不写库、不调 SubmitMove、不读壁钟/随机数。
//      执行（认领→提交→确认/释放）由 Execution/DispatchCoordinator 完成。

#region 基础值类型

/// <summary>目标位姿：层 + 格 + 允许到达姿态（null = 任意轴）。</summary>
public sealed record PoseGoal(int Layer, int CellIdx, IReadOnlyList<TravelAxis>? AllowedAxes = null)
{
    public bool Accepts(Pose p) => p.Layer == Layer && p.CellIdx == CellIdx && (AllowedAxes is null || AllowedAxes.Contains(p.Axis));
}

/// <summary>
/// 的 RoutePurpose。为避免与 Contracts.RoutePurpose（内核路线用途：业务/退让/授权移位）重名，这里叫 DispatchPurpose。
/// </summary>
public enum DispatchPurpose { JobEmpty, JobLoaded, Charging, Relocation, LayerRebalance, Evasion, Manual }

/// <summary>不可派标记（Vehicles 字段 /候选硬过滤）。除 Holding 外由 Rules/DispatchEligibility.Blocks 唯一映射。</summary>
[Flags]
public enum VehicleBlock
{
    None = 0,
    Recovering = 1,        // 场地恢复期不规划
    Continuation = 2,      // 退让续程期间不算空闲
    Pending = 4,           // 内核排队槽非空
    CancelRequested = 8,   // 由 VehicleView.CancelPending 置位（原定义了从不置位）
    DispatchUnknown = 16,  // 下发结果未知冻结
    Closing = 32,          // 收尾中（无停稳证据）
    ManualRequired = 64,
    Frozen = 128,          // 持久化故障、和别的车占了同一格等冻结
    AwaitingConfirm = 256, // 待终点确认（原并入 Pending，语义不同，单独成位；映射见 Rules/DispatchEligibility）
    Holding = 512,         // 驮着货在等终点能放（DispatchCoordinator 打上）：不派新单，但算本层有车
}

/// <summary>电量样本（至少 RmsId/SoC/SampleUtc/Sequence）。</summary>
public sealed record EnergySample(double SocPercent, DateTime SampleUtc, long Sequence, bool? Charging = null);

/// <summary>车型能力：能去哪些层（null = 都能去）</summary>
public sealed record VehicleCapability(IReadOnlyList<int>? ReachableLayers = null);

/// <summary>作业状态（真源在业务作业存储）。</summary>
public enum JobStatus { New, Claimed, Dispatched, Queued, PickedUp, InService, Completed, Closing, Cancelled, ManualRequired }

/// <summary>业务意图种类：搬运作业 / 充电 / 移位（每车一个活动意图，三者共用同一认领协议）。</summary>
public enum IntentKind { Transport, Charging, Relocation }

#endregion

#region 快照

/// <summary>快照中的车辆（Vehicles 最小字段）。</summary>
public sealed record StrategyVehicle(
    int RmsId,
    string ModelId,
    double TimingMultiplier,
    VehicleState State,
    Pose Pose,
    MotionContext Context,            // 真实上下文（Height/Load 用实际值，不硬编码 Low/Empty）
    string? RouteId,
    string? RequestId,
    long Generation,                  // 车局部代次（局部代次语义）
    VehicleBlock Blocks,
    EnergySample? Energy,
    string EnergyModelVersion,
    VehicleCapability Capability,
    string? ActiveClaimJobId,         // 作业存储中的活动认领（作业/充电/移位），非空即不可派新单
    DispatchPurpose? ActivePurpose,
    double RemainingIntentEnergyWh = 0,   // 在途车剩余意图能耗估算（在途处置）
    Pose? RemainingIntentEndPose = null,
    IReadOnlyList<int>? HeadingLayers = null);   // 正在换层去的层（路线终点、排队目标、认领的作业 / 充电 / 移位），按先后，最后一个是最终层；不含当前层，没有为 null

/// <summary>快照中的作业（Jobs）。</summary>
public sealed record StrategyJob(
    string JobId,
    int Segment,
    PoseGoal Pickup,
    PoseGoal Dropoff,
    int Priority,
    DateTime OrderTimeUtc,
    long Version,
    JobStatus Status,
    bool PreconditionsMet = true,     // 依赖/货物可用等业务前置条件
    JobFlow Flow = JobFlow.Other,     // 入库 / 出库 / 移库，按起终点是不是站台定
    int? PickupLane = null,           // 起点在哪条通道里
    IReadOnlySet<int>? Barred = null, // 不能派的车：去取货的路刚被堵死，挡路的车还没动
    bool Awaited = false,             // 按通道深浅，别的种类的单在等它先做：不按入库、出库、移库的比例往后排
    int? Unbound = null);             // 人工解绑前的车：本层没有别的车能做才派给它

/// <summary>充电位只读视图（Resources；一桩一 ChargingPoint，不用 Zone 计容量）。</summary>
// ParkedBlocked = 物理占位车没有该桩的活动充电认领（只是停在桩上的空闲车），排队不会被它释放
public sealed record ChargerView(string Code, int Layer, int CellIdx, TravelAxis EntryAxis, bool Healthy, int? OccupiedByRmsId, int QueueLength,
    bool ParkedBlocked = false);

/// <summary>通道里有没有车在忙，派车排先后用，见 StrictOrderDispatchPolicy.OrderJobs。通道不限制派几台车：里面不重叠由走车时的方向锁和占格检查保证</summary>
public sealed record LaneView(int LaneId, bool Busy);

/// <summary>他车有效计划的占用投影窗（[From,To) 拍；To=Tick.Forever 表示永久）。试算时剔除本车自己的窗（"自己的视图"）。</summary>
public sealed record OccupancyWindow(int RmsId, int Layer, int CellIdx, int From, int To);

/// <summary>派车预算（Budget）。与调用参数必须一致，否则拒绝该轮。</summary>
public sealed record DispatchBudget(
    int MaxTrialsPerRound = 200,   // 走不通的不算
    int SearchNodeLimit = 50000,
    long MaxPlanningExpansions = 2_000_000,
    long MaxMatchingOperations = 5_000_000);

/// <summary>一轮派车的不可变快照（StrategySnapshot）。由 Snapshot/StrategySnapshotBuilder 构造。</summary>
public sealed record StrategySnapshot(
    string SiteId,
    long BuildId,
    long ConfigVersion,
    int NowTick,
    DateTime NowUtc,
    double TickMs,
    SiteRunState RunState,
    IReadOnlyList<StrategyVehicle> Vehicles,
    IReadOnlyList<StrategyJob> Jobs,
    IReadOnlyList<ChargerView> Chargers,
    IReadOnlyList<LaneView> Lanes,
    IReadOnlyList<OccupancyWindow> Occupancy,
    IReadOnlyList<int> BlockedCells,                  // 隔离格等永久不可入
    DispatchBudget Budget,
    int MinFollowGapTicks = 1,
    int PlanHorizonTicks = 600,
    IReadOnlyDictionary<int, InOutTurn>? InOut = null,   // 各层入库、出库、移库轮到谁
    IReadOnlySet<int>? ShortLayers = null,               // 已经连续缺车满防抖时间的层（见 LayerShortage），派车时可以从别的层叫车
    IReadOnlySet<int>? NoCarLayers = null);              // 有单没车已经满 NoCarWaitSeconds 的层，派车时别的层有 2 台车就叫一台，不算账

#endregion

#region 试算

/// <summary>单次搜索上限（节点数）。</summary>
public readonly record struct SearchLimit(int MaxNodes);

/// <summary>Unknown = 预算截断，不得当作不可行或可行。</summary>
public enum TrialStatus { Ok, Infeasible, Unknown }

/// <param name="InWay">走不通时挡在路上的车；空 = 没有车挡着，就是没有路；null = 说不准（别的车正在过，等等就好）</param>
public sealed record TrialResult(TrialStatus Status, int DurationTicks, int ArrivalTick, Pose EndPose, double EnergyWh, int NodesUsed, string? Reason = null, IReadOnlyList<int>? InWay = null);

public sealed record JobTrialRequest(int RmsId, Pose From, int StartTick, PoseGoal Pickup, PoseGoal Dropoff,
    MotionContext BeforePickup, MotionContext AfterPickup);

/// <param name="InWay">同 TrialResult</param>
public sealed record JobTrialResult(TrialStatus Status, int CompletionTick, Pose EndPose, double EnergyWh, int NodesUsed, string? Reason = null, IReadOnlyList<int>? InWay = null);

/// <summary>
/// 试算服务：实例绑定本轮不可变快照；不消耗路线序号、不写预约、不读活状态，可在锁外并行调用。
/// </summary>
public interface ITrialPlanner
{
    TrialResult Plan(int rmsId, Pose from, PoseGoal goal, MotionContext ctx, int startTick, SearchLimit limit);
    TrialResult StaticDuration(string modelId, double multiplier, Pose from, PoseGoal goal, MotionContext ctx, SearchLimit limit);
    // 整单复合试算：同一私有草稿内验证段1→取货停留→段2→卸货停留，不把两个独立 Plan 的 Ok 拼成整单 Ok
    JobTrialResult PlanJob(JobTrialRequest request, SearchLimit limit);
    /// <summary>粗筛时间下界（粗筛）：格距×车型最小单格耗时（已含倍率）；不可达返回 null。必须真为下界。</summary>
    long? LowerBoundTicks(int rmsId, Pose from, PoseGoal goal, LoadState load);
    /// <summary>整单时间下界 = 段1下界 + 取货下界 + 载货段无冲突下界 + 卸货下界（粗筛 LB）；不可达返回 null。</summary>
    long? JobLowerBoundTicks(JobTrialRequest request);
}

#endregion

#region 派车输出

public enum SkipReason
{
    PreconditionNotMet,
    NoCandidateVehicle,    // 无通过硬过滤的车
    CapabilityMismatch,
    LayerChangeForbidden,
    LayerFull,             // 本层没有能接单的车，要去的层车数又已到上限（Kernel:Layer:MaxVehicles），别层的车不能进
    LayerChangeHeld,       // 先不换层：那一层车够用，或缺车还没连续满 Kernel:Layer:DebounceSeconds，或别的层也抽不出车
    EnergyInsufficient,
    EnergyUnknown,
    EndpointOccupied,      // 起点或终点被别的车占住（或被隔离），谁去都不可行：挂起等它离开，不试算
    Jammed,                // 能派的车去取货的路都被堵死，等挡路的车走开
    Unbound,               // 刚和这台空车人工解绑，等本层别的车来做
    Infeasible,            // 已试算的候选全部确定不可行
    TrialUnknown,          // 有试算被预算截断（Unknown），且无可行边
    TrialBudgetExhausted,  // 候选未试算完就耗尽 MaxTrialsPerRound
    NotSelected,           // 有边但第一级 Hall 冲突落选（例：A、B 都只能用车1）
    MatchingBudgetExhausted,
}

public sealed record AssignmentBasis(long BuildId, long ConfigVersion, long VehicleGeneration, long JobVersion);

public sealed record Assignment(string JobId, int Segment, int RmsId, AssignmentBasis Basis, int Priority, DateTime OrderTimeUtc);

public sealed record MatchingScope(IReadOnlyList<string> ScannedJobIds, IReadOnlyList<int> CandidateRmsIds);

/// <param name="Blockers">占住起点 / 终点的车号（没有被占为 null；被隔离时为空列表）</param>
/// <param name="InWay">本层的车试过都走不通时，挡在路上的车（没有车挡着为空列表）；没试过、有车走得通为 null</param>
public sealed record SkippedJob(string JobId, SkipReason Reason, string? Detail = null, IReadOnlyList<int>? Blockers = null, IReadOnlyList<int>? InWay = null);

public sealed record AssignmentResult(
    IReadOnlyList<Assignment> Assignments,
    IReadOnlyList<SkippedJob> Skipped,
    bool IsComplete,
    MatchingScope Scope,
    int TrialsUsed,
    long PlanningExpansionsUsed,
    string? RejectedReason = null,    // 整轮拒绝原因（预算不一致/非 Running 等）
    int NotReached = 0);              // 排在后面、本轮没看的单数（车已配完，或试算预算用完）

#endregion

#region 策略接口

public interface IDispatchPolicy { AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget); }
public interface IChargingPolicy { IReadOnlyList<ChargingAdvice> Advise(StrategySnapshot snap, ITrialPlanner planner, ChargingMemory memory); }

#endregion
