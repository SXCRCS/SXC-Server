using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

// 契约。所有类型只带数据，不带行为，
// 唯一例外是 Tick 的区间运算——它必须全链路一个口径，放在契约里避免各模块各写一份。

// ==================== 时间（拍）====================

// 拍的口径定稿：左闭右开 [From, To)；Forever 代表 +∞。
public static class Tick {
    // +∞。只参与比较，不参与加减（加减一律走 AddSaturating）
    public const int Forever = int.MaxValue;

    // 两个左闭右开区间是否重叠：a.From < b.To && b.From < a.To
    public static bool Overlaps(int aFrom, int aTo, int bFrom, int bTo) => aFrom < bTo && bFrom < aTo;

    // 带饱和的加法：Forever + 任意数仍是 Forever，避免 int 溢出
    public static int AddSaturating(int t, int delta) {
        if (t == Forever) return Forever;
        long r = (long)t + delta;
        return r >= Forever ? Forever : (int)Math.Max(int.MinValue, r);
    }
}

// ==================== 位姿与动作 ====================

// 位姿带层号；CellIdx 是层内扁平索引 y*Width+x；Axis 即车体朝向所在轴（四向车无掉头）
public record Pose(int Layer, int CellIdx, TravelAxis Axis);

// 动作语义；StopAtEnd 表示动作结束时停稳，停车减速由适配器在 GetDuration 里计入
public record MoveAction(
    MoveKind Kind,
    TravelAxis? FromAxis = null, TravelAxis? ToAxis = null,
    HeightState? FromHeight = null, HeightState? ToHeight = null,
    LoadState? FromLoad = null, LoadState? ToLoad = null,
    bool StopAtEnd = false,
    // 固定耗时（秒，不乘单车倍率、不计加减速）：提升机换层 = 固定耗时 + 层差 × 每层秒数，由车型 Expand 按提升机参数算好；其它动作为 null
    double? FixedSec = null);

// 运动上下文：单车的轴、高度、载货、是否从静止起步、单车倍率都在这里，
// 适配器因此可以按车型无状态注册（一个实例服务同型号所有车）
public record MotionContext(
    TravelAxis Axis,
    HeightState Height,
    LoadState Load,
    bool FromStandstill,
    double TimingMultiplier = 1.0);

// 适配器展开出的邻居候选：不含 Wait（Wait 由内核统一生成，固定 1 拍），不带代价（代价由内核用 GetDuration 算）
public record MoveOption(Pose Next, MoveAction Action, IReadOnlyList<Resource>? Needs = null);

// ==================== 场地 ====================

/// <summary>地图格子元数据</summary>
/// <param name="ScarcityWeight">稀缺度权重：只乘 Wait，不乘移动</param>
/// <param name="NoStop">禁停格（路口、提升机口等），截短许可不得停在这里</param>
public record CellMeta(
    int CellIdx,
    int X, int Y,
    CellType Type,
    EdgeMask AllowedOut = EdgeMask.All,
    double ScarcityWeight = 1.0,
    bool NoStop = false,
    // 载货规则（场地配置，不按格类型写死）：LoadedNoEntry = 载货车不得驶入（如净空不够、货位有货顶不进）；
    // LoadedNoStop = 载货车可以经过但不得停（段尾 / 临时退让停点都不行）。空车不受影响
    bool LoadedNoEntry = false,
    bool LoadedNoStop = false,
    bool EmptyNoEntry = false,
    string? GroupCode = null)
{
    /// <summary>这种载货状态的车能不能停在这一格：禁停格都不能停，载货禁停格只禁载货车</summary>
    public bool NoStopFor(LoadState load) => NoStop || load == LoadState.Loaded && LoadedNoStop;
}

// 巷道：格序列按正向排列；DeadEnd = 尽头巷道（同一口进出），执行期独占
public record Lane(
    int LaneId,
    int Layer,
    IReadOnlyList<int> Cells,
    TravelAxis Axis,
    DirectionMask AllowedDirections = DirectionMask.Both,
    bool DeadEnd = false);

// 内核可配置项，代码里不再留常数
public record KernelConfig(
    int MinFollowGapTicks = 1,       // 跟车最小间隔（拍），加在他车窗口末端
    int PreGrantCells = 2,           // 剩余已许可格数 ≤ 此值时预放行
                                     // 设备任务不能延长，预放行省不掉任务末端的停车，只保证停稳时下一段许可已在手；
                                     // 同时是判据⑤"近处必放"的距离（保证不挂死）
    int PlanHorizonTicks = 600,      // 规划时域（拍）
    int SearchNodeLimit = 50000,     // 搜索节点上限
    int DistanceCacheSize = 256,     // 距离启发缓存的终点个数
    int MaxSegmentCells = 8,         // 内核预放行直行视野 g+MaxSegmentCells。适配层问许可不按它封顶
    double StallBufferRatio = 0.3,   // 停滞阈值缓冲（影响二）
    double StallLoadedBonus = 0.2,
    int StallExtraTicks = 2,
    int RecoveryTimeoutTicks = 30,  // 重启重建等待首条 Confirmed 的上限（拍），超时仍未上报的车按离线冻结
    TailCellMode TailCells = TailCellMode.AlwaysOn,  // 车尾格模式（默认 AlwaysOn = 到位后车尾仍算占用）
    int PreGrantStops = 1,           // 预放行遇到拐点时，只锁到拐出后第 N 个合法停点，少锁几格
    int PendingReevalTimeoutTicks = 30,   // 待重评估车停在许可末端超过此拍数 → 告警"无阻塞方滞留"（每周期一次）
    // 判据⑤ 代价权衡：远处禁停块按 C_stop ≥ C_hold 决定是否提前签发。C_stop = 减速 + 起步 + StopPrecision + NonPipelineHandshake
    int StopPrecisionMs = 0,              // 停准对位的额外耗时（现场标定）
    int NonPipelineHandshakeMs = 500,     // 停稳后下发下一条设备任务到车起步的握手耗时（无流水线硬件，现场标定）
    bool AdapterSegmentQueue = false,     // 适配层能否预收下一段（SegmentQueue）；能 → C_stop = 0
    // 下发抛异常 = 结果未知，不回滚，按同一路线号每隔 N 拍重发；超过超时拍数仍未成功 → 转收尾（占用保持，等停稳证据 / 人工）
    int DispatchRetryIntervalTicks = 2,
    int DispatchRetryTimeoutTicks = 30,
    // 落库补偿失败后每隔 N 拍重写一次当前内存状态对账，成功才解冻
    int PersistRetryIntervalTicks = 2,
    // 排队 / 续程的定时重试节拍（场地没变化时也按此节拍重试）；MaxRetryAttempts 只限"场地没变化的定时重试"次数，
    // 场地有变化的事件重试不计数（不能用 次数×节拍 误杀慢排队）
    int RetryEveryTicks = 2,
    int MaxRetryAttempts = 3,
    // 收尾滞留：收尾中（无停稳证据）且不动超过 ClosingStallTicks 拍 → 告警并要求适配层补报停稳步；
    // 再超 ClosingFaultTicks 拍→ 转故障、占用冻结、转人工。超时只告警 / 转状态，从不缩小占用
    int ClosingStallTicks = 10,
    int ClosingFaultTicks = 30,
    // 定位中且不在线超过此拍数 → 转维护（原因 OfflineTimeout）；0 = 关闭
    int OfflineMaintenanceTicks = 300,
    // 人工登记位置发出"作废全部命令"后等异步确认的上限（拍），超时拒绝登记、占用不变
    int InvalidateAckTimeoutTicks = 20,
    // 同一台车连续多少条位置事件按排序键回退被丢弃 → Critical 告警一次（疑似设备重启未加会话号 / 设备时钟回拨，F1）；0 = 关闭
    int OrderRegressionAlarmCount = 10,
    // 宿主异步模式开关；true = 上报事件只投递不等待、许可问询真异步、许可推送经自己的有序通道发布（生产宿主用），
    // false = 仿真 / 验收的同步语义（事件在调用内生效、推送在调用方线程发布），保证既有用例结果不变
    bool HostedAsyncMode = false,
    // 设备端口（下发 / 取消 / 补报 / 作废）在循环线程上的最长等待毫秒数；超时按"结果未知"处理（下发走同号重发），0 = 不限时
    int DevicePortTimeoutMs = 0,
    // 写库每条 SQL 的上限毫秒数，启动读库、关闭时等写完也按它；超时算没写成（只冻结这台车，一直重写），0 = 不限时
    int StoreTimeoutMs = 0,
    // 是否允许 ResetAll（只清内存、不清库）；生产必须关，防止误点把内存与库弄成两份
    bool AllowResetAll = true,
    // 是否要求构造时必须传入持久化实现；生产必须开，防止漏配时静默退回内存库、重启丢全部占用
    bool RequireStore = false,
    // 自动恢复：true = 掉线不转维护，重启前的路线不续跑，停滞只告警；掉线 / 故障 / 收尾 / 重启待续的车报空闲且停稳（IdleConfirmed）后，
    // 按所在格自动登记（等同人工登记位置）。人工转的维护不受影响。false = 原语义（掉线超时转维护、故障等人工）
    bool AutoRecoverOnReconnect = true)
{
    /// <summary>
    /// 生产宿主推荐配置——在给定配置上打开宿主异步模式、设备与落库超时、禁用 ResetAll、强制持久化；
    /// 宿主（RCS.Kernel.Host）统一从这里取，避免逐项漏配
    /// </summary>
    public static KernelConfig ForProduction(KernelConfig? baseConfig = null, int devicePortTimeoutMs = 2000, int storeTimeoutMs = 5000) =>
        (baseConfig ?? new KernelConfig()) with {
            HostedAsyncMode = true,
            DevicePortTimeoutMs = devicePortTimeoutMs,
            StoreTimeoutMs = storeTimeoutMs,
            AllowResetAll = false,
            RequireStore = true,
        };
}

// 场地。BuildId 用于距离启发缓存失效
public record SiteMap(
    int Width, int Height,
    IReadOnlyList<CellMeta> Cells,
    IReadOnlyList<Lane>? Lanes = null,
    double TickMs = 1000.0,
    KernelConfig? Config = null,
    long BuildId = 1,
    int Layer = 0,
    // 关键格 = 通道口 / 巷道口 / 提升机口 / 路口，空闲车不该长期停（≠ 禁停格 NoStop）；
    // 避让配置 = 搜索半径、降级链、最大步数、日志等级、评分权重。都是场地配置，null 按默认 / 空处理
    IReadOnlyList<int>? KeyCells = null,
    EvasionConfig? Evasion = null,
    // 设施资源目录（提升机 / 充电位及其成员格）；null = 只有地图充电位格隐含的一格一桩
    IReadOnlyList<FacilityResource>? Facilities = null,
    // 本图包含的层号（按层序号排列，如 1～11）；null = 单层（只有 Layer 这一层）。各层共用 Width × Height 网格，
    // Cells 按层序号依次排列，共 LayerSize × 层数 个；内核格号是全局格号 = 层序号 × LayerSize + 本层格号
    IReadOnlyList<int>? Layers = null,
    // 场地配置版本（发布地图时的 ConfigVersion）：移动请求准入核对依据用，与策略配置版本同源
    long ConfigVersion = 1) {

    /// <summary>提升机格（全局格号）→ 提升机编号。现算的，要反复查就先存下来</summary>
    public Dictionary<int, int> LiftOfCells() => (Facilities ?? Array.Empty<FacilityResource>()).Where(f => f.Kind == ResourceKind.Lift)
        .SelectMany(f => f.Cells.Where(c => HasLayer(c.Layer)).Select(c => (Cell: GlobalOf(c.Layer, c.CellIdx), f.Id))).DistinctBy(x => x.Cell).ToDictionary(x => x.Cell, x => x.Id);

    /// <summary>全部提升机格（全局格号）。除了正常换层，车不许开进去：轿厢不一定在这一层</summary>
    public HashSet<int> LiftCells() => LiftOfCells().Keys.ToHashSet();

    /// <summary>每层格数（Width × Height）</summary>
    public int LayerSize => Width * Height;

    /// <summary>层数（单层图为 1）</summary>
    public int LayerCount => Layers is { Count: > 0 } ls ? ls.Count : 1;

    /// <summary>全局格号所在层号；单层图恒为 Layer（全局格号 = 本层格号）</summary>
    public int LayerOf(int cell) => Layers is { Count: > 0 } ls ? ls[cell / LayerSize] : Layer;

    /// <summary>全局格号 → 本层格号（= y × Width + x）</summary>
    public int LocalOf(int cell) => cell % LayerSize;

    /// <summary>该层号是否在本图里</summary>
    public bool HasLayer(int layer) => Layers is { Count: > 0 } ls ? ls.Contains(layer) : layer == Layer;

    /// <summary>(层号, 本层格号) → 全局格号；层号不在本图里抛异常（不猜）</summary>
    public int GlobalOf(int layer, int local) {
        if (Layers is not { Count: > 0 } ls) return layer == Layer ? local : throw new ArgumentOutOfRangeException(nameof(layer), layer, $"地图只有第 {Layer} 层");
        int i = -1;
        for (int k = 0; k < ls.Count; k++) if (ls[k] == layer) { i = k; break; }
        if (i < 0) throw new ArgumentOutOfRangeException(nameof(layer), layer, "地图里没有这一层");
        return i * LayerSize + local;
    }
}

// ==================== Route ====================

// 预约时间窗：左闭右开 [FromTick, ToTick)，直行时相邻两步的窗口在行驶期间重叠（Footprint）
public record CellWindow(int Layer, int CellIdx, int FromTick, int ToTick);

// 某一步需要的非格资源（提升机等），段许可判据④按此申请
public record ResourceNeed(int Step, Resource Resource);

/// <summary>
/// Route 契约。Poses[i] 即第 i 步；Reservations[i] 是第 i 步所在格的时间窗，与 Poses 一一对应；
/// Actions[i] 是从第 i-1 步到第 i 步的动作（Actions[0] 为 null）。执行期水位 ConfirmedStep / GrantedStep 都是这里的下标。
/// </summary>
public record Route(
    string RouteId,
    IReadOnlyList<Pose> Poses,
    IReadOnlyList<MoveAction?> Actions,
    IReadOnlyList<CellWindow> Reservations,
    IReadOnlyList<ResourceNeed> Needs,
    double TotalDuration,     // 纯时间（秒），派车 / ETA 读它
    double TotalCost,         // 搜索偏好：TotalDuration + Wait 的稀缺度惩罚
    bool Success,
    RouteFailReason FailReason = RouteFailReason.None,
    int? BlockedByRmsId = null,
    // 合法停点表：LegalStops[s] = 第 s 步能否当段尾（禁停格 + 车尾 Entry 规则）。规划成功后由内核按同一套规则算好，
    // 随路线下发；内核签发与适配层选段尾都查这一张表，两边判断永远一致（不会因判断不一致多停一次车）。为 null 时各自现场计算
    IReadOnlyList<bool>? LegalStops = null,
    // 这条路线所属作业的上下文（作业号 + 完整定序键 + 版本），随路线同步落库，
    // 是定序键的持久化依据；预约表里每条窗口带的是它的同版副本。内核提交的每条路线都带；为 null 只可能是旧数据
    JobContext? Job = null,
    // 路线用途（业务移动 / 临时退让 / 业务授权移位）。临时退让路线走完不等于业务段完成
    RoutePurpose Purpose = RoutePurpose.BusinessMove,
    // 这条路线所在原子写组的提交版本（车辆级单调）；提交结果不明时按它向存储核对
    long CommitVersion = 0,
    // 临时退让链的稳定身份（同一条续程链的嵌套退让共用一个），业务移动路线为 null
    string? ContinuationId = null,
    // 每步动作占格快照（Footprints[s] = 第 s 步的占格，第 0 步 = 起点格），提交时与 LegalStops 一起由内核按车型算好，
    // 落 route_step.footprint_json（"绑定车型版本计算的轨迹覆盖集"）；内核运行期仍按车型现场计算，不读它。为 null 只可能是旧数据
    IReadOnlyList<IReadOnlyList<int>>? Footprints = null) {

    // 终点步下标
    public int LastStep => Poses.Count - 1;
}

// ==================== 统一优先序 ====================

/// <summary>
/// 统一定序键：越小越优先。
/// ① 作业优先级降序（数值大者优先，与内核一贯口径一致；数据库文档 task.priority "数值小优先" 需改成同一口径）；
/// ② OrderTimeUtc 升序：有作业创建时间用它，否则为首次提交的 UTC；重试 / 续程 / 重规划 / 重启都沿用同一个值（不用拍号，拍号原点跨重启会变）；
/// ③ 车号升序。降序比较直接反向 CompareTo，不对优先级取负（避免 int.MinValue 取负溢出）。
/// </summary>
public readonly record struct OrderKey(int Priority, DateTime OrderTimeUtc, int RmsId) : IComparable<OrderKey> {
    public int CompareTo(OrderKey other) {
        int c = other.Priority.CompareTo(Priority);          // 优先级降序
        if (c != 0) return c;
        c = OrderTimeUtc.CompareTo(other.OrderTimeUtc);      // 时间升序
        return c != 0 ? c : RmsId.CompareTo(other.RmsId);    // 车号升序
    }
}

/// <summary>
/// 作业上下文 = 作业号 + 完整定序键 + 版本。版本只在急件升级这类"改键"时加一；
/// 窗口副本、路线上的上下文必须同版，不一致即冻结告警，不退化为车号序（一致性规则）
/// </summary>
// RequestId = 一次业务移动请求的身份（业务传入，或内核在 SubmitMove 时生成）。它随路线、排队、续程、重启一直不变：
// 临时退让、嵌套退让、续程、重规划都沿用同一个 RequestId；同号重复提交幂等，同号改目标拒绝；只有业务的新请求才换号
// ClaimVersion = 业务认领版本：SubmitMove 带入，随路线、排队、续程不变；内部 / 人工移动为 null
// Loaded = 送货途中（货已取，载货去终点或去等待点）：算路、下发一律按载货，不看有货开关。不落库：重启后按车辆行里记的载货状态
public record JobContext(string? JobId, OrderKey Key, long Version = 1, string? RequestId = null, long? ClaimVersion = null, bool Loaded = false);

// ==================== 资源账本 ====================

/// <summary>
/// 资源 key。身份 = (类型, 编码 Id)；层与格只是资源目录里的成员格，不进入身份。
/// 唯一例外：Cell 只用于人工隔离，身份 = (层, 格索引)。SiteRuntime 按场地隔离，所以不带 SiteId。
/// record 全字段参与相等：一律经工厂方法构造；账本入口再 Normalize() 一次（防御"从不同层口构造出两台提升机"）
/// </summary>
public record Resource(ResourceKind Kind, int Layer, int CellIdx = -1, int Id = -1) {
    public static Resource Lift(int code) => new(ResourceKind.Lift, -1, -1, code);
    public static Resource ChargingPoint(int code) => new(ResourceKind.ChargingPoint, -1, -1, code);
    public static Resource Lane(int code) => new(ResourceKind.Lane, -1, -1, code);
    public static Resource Cell(int layer, int cellIdx) => new(ResourceKind.Cell, layer, cellIdx, -1);

    /// <summary>归一化：格保留 (层, 格)，其它类型只保留 (类型, 编码)</summary>
    public Resource Normalize() => Kind == ResourceKind.Cell
        ? (Id == -1 ? this : this with { Id = -1 })
        : (Layer == -1 && CellIdx == -1 ? this : this with { Layer = -1, CellIdx = -1 });

    /// <summary>设施（独占）：提升机、充电位</summary>
    public bool IsFacility => Kind is ResourceKind.Lift or ResourceKind.ChargingPoint;

    public override string ToString() => Kind == ResourceKind.Cell ? $"Cell({Layer},{CellIdx})" : $"{Kind}#{Id}";
}

// 格引用（层, 格索引）：设施成员格可跨层（提升机各层口）
public readonly record struct CellRef(int Layer, int CellIdx);

/// <summary>
/// 设施资源定义（场地配置的资源目录）：类型（Lift / ChargingPoint）、编码、显示码、成员格。
/// 第 s 步 Footprint 与成员格相交即"需要"该设施。地图里未被任何设施覆盖的充电位格，内核隐含一个"一格一桩"的充电位设施
/// </summary>
// Cells 的 CellIdx 是该层的本层格号，由地图换算成全局格号。提升机参数：
// LiftSecPerLayer / LiftFixedSec = 换层耗时（固定 + 层差 × 每层秒数，不乘单车倍率）；CarriesLoaded = 能否载载货车（用户确认：不能，默认 false）。
// 只有成员格分布在不同层时才产生换层动作（同层多口的提升机只作独占资源）
// Approach = 提升机各层层间线格（conveyor{层} 设备的取货格、放货格），不是成员格：只用于本车的租约释放与出车完成判定
public record FacilityResource(ResourceKind Kind, int Id, string Code, IReadOnlyList<CellRef> Cells,
                               double LiftSecPerLayer = 0, double LiftFixedSec = 0, bool CarriesLoaded = false,
                               IReadOnlyList<CellRef>? Approach = null);

/// <summary>
/// 资源账本记录：删除了 FromTick/ToTick、SuspectSinceUtc、SuspendReason。
/// 增 RouteId / Step = 申请时的路线号与步号（审计、处置界面"持有原因"）；隔离为 null / -1。
/// Released 只是落库墓碑：内存账本只有 Held / Quarantined。合法组合见（账本入口校验）
/// </summary>
public record Lease(
    Guid LeaseId,
    Resource Resource,
    int OwnerRmsId,              // 人工隔离为 -1
    DirectionMask Direction,
    LeaseStatus Status,
    DateTime AcquiredAtUtc,
    string Reason,
    string? RouteId = null,
    int Step = -1);

// ==================== 告警 ====================

/// <summary>
/// 告警。Message = 中文兜底文案（T_SYS_LOG、运维日志、未适配多语言的旧调用端用）；Code = 稳定告警标识（前端按 Code + Args 走自己的多语言资源，
/// 找不到键时降级显示 Message）；Args = 结构化参数；Layer / CellIdx / RouteId = 位置上下文（车辆告警由 KernelJournal 按车补齐）
/// </summary>
public record Alarm(DateTime UtcAt, AlarmLevel Level, AlarmKind Kind, int? RmsId, string Message,
    string? Code = null, IReadOnlyDictionary<string, object?>? Args = null, int? Layer = null, int? CellIdx = null, string? RouteId = null, TravelAxis? Axis = null);

/// <summary>稳定告警标识：内核告警 kernel.alarm.{kind 蛇形}；车辆设备故障 vehicle.fault.{故障码}（前端多语言键，改名即破坏兼容）</summary>
public static class KernelAlarmCodes
{
    public const string KernelPrefix = "kernel.alarm.";
    public const string VehicleFaultPrefix = "vehicle.fault.";

    /// <summary>告警种类的默认标识，如 VehicleOffline → kernel.alarm.vehicle_offline</summary>
    public static string Of(AlarmKind kind) => KernelPrefix + SnakeCase(kind.ToString());

    /// <summary>车辆设备故障标识，如 SendUnknown → vehicle.fault.send_unknown；协议故障码列表（"12;15"）原样保留</summary>
    public static string VehicleFault(string code) => VehicleFaultPrefix + SnakeCase(code);

    private static string SnakeCase(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length + 8);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(s[i - 1]) || char.IsDigit(s[i - 1]))) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

// ==================== 段许可 ====================

// 阻塞信息：谁挡住了第几步、什么原因；BlockedByRmsId 为空表示被隔离格挡住
// 增 AllBlockers（全部阻塞车，第一个 = BlockedByRmsId；为空等价只有 BlockedByRmsId）。要全部让开才能走。
// record 默认 Equals 会比较列表引用，所以不要对 PermitBlocker 做 == / Equals（SetHold 只比较 Step 与 BlockedByRmsId）
public record PermitBlocker(int? BlockedByRmsId, int Step, WaitReason Reason, IReadOnlyList<int>? AllBlockers = null) {
    /// <summary>全部阻塞车（第一个 = BlockedByRmsId）；隔离格等无阻塞车时为空</summary>
    public IReadOnlyList<int> Blockers => AllBlockers is { Count: > 0 } a ? a : BlockedByRmsId is int b ? new[] { b } : Array.Empty<int>();
}

/// <summary>
/// 段许可三态。按步序表达：Grant / Truncated 给出许可到第几步（含），
/// Truncated 的末步一定是合法停点；Hold 表示一步都不许可。
/// </summary>
public abstract record SegmentPermitResult {
    public sealed record Grant(int ToStep) : SegmentPermitResult;
    public sealed record Truncated(int ToStep, PermitBlocker Blocker) : SegmentPermitResult;
    public sealed record Hold(PermitBlocker Blocker) : SegmentPermitResult;
}

// 内核主动推送的许可（阻塞解除 / 预放行），适配层收到即可下发 (旧许可末步, GrantedToStep]
public record PermitPush(int RmsId, string RouteId, int GrantedToStep);

// ==================== 上行事件 ====================

// 位置事件：不带内核拍号（内核收到时用 IClock 打戳）；
// 带 RouteId 以便按旧 Route 解释迟到事件；DeviceUtc 只用于监控与歧义判定
// 适配层义务：RouteId 只填设备回显的路线号（不回显填空，不得按"最后下发"猜）；
// Seq / DeviceUtc 至少带其一（可排序）；SeqEpoch = 序号会话号，设备序号重置（重启、回绕）时适配层加一，
// 内核按 (SeqEpoch, Seq) 字典序去重。SeqEpoch 为空 = 适配层不提供会话语义，内核退回"上线清零"的兼容口径
public record VehiclePositionEvent(
    int RmsId,
    string? RouteId,
    long? Seq,
    DateTime? DeviceUtc,
    PositionSource Source,
    Pose Pose,
    bool Confirmed = true,
    bool Moving = false,
    int? SeqEpoch = null);

// 任务进度：StopStep = 失败 / 取消后车停稳的步序，内核据此收回 GrantedStep
// CompletedStep = 已完成步：推进取放等"不换格"的步；须在 (c, g]（残余为 (rc, rg]）内且第 c 步到该步全部同格，否则不采信并告警
public record VehicleTaskProgress(int RmsId, string RouteId, KernelTaskStatus Status, int? StopStep = null, string? Reason = null, int? CompletedStep = null);
public record VehicleFaulted(int RmsId, string Code, string Message);
/// <summary>
/// 空闲证据：车报就绪 / 充电中、停稳在 Cell（连续多帧同一条码）、无故障、车上没有未结束的任务、近期没给它发过指令。
/// Clean = 执行器侧也没有路线 / 任务 / 待对账项；Carrying = 车上是否带货（顶升在上位且有货 = true，顶升在下位 = false，说不清 = null）；
/// GoodsAbove = 车上方有没有货（不管托板高低）
/// </summary>
public record VehicleIdleConfirmed(int RmsId, int Cell, bool Clean, bool? Carrying, bool GoodsAbove = false);
// 换层结束：车已离开提升机格和层间线格并停稳（或路线终点就在层间线格） → 内核可释放该提升机租约
public record VehicleLiftReleased(int RmsId, int LiftId);
// 人工取消时，车还停在口外、这条路线没建换层组也没叫过梯，执行器已锁住不再叫 → 内核不用等车开出来，可以直接取消这条路线（2026-12-26）
public record VehicleLiftNotCalled(int RmsId, string RouteId);
// 重启后接着换层：执行器认领了重启前没做完的换层组，车停稳在 Cell（轿厢里或梯外），请内核从这一格重新算路到原目标；没有路线前约每秒报一次（2026-12-18）
public record VehicleLiftResume(int RmsId, int Cell, int LiftId);
public record VehicleOffline(int RmsId);
public record VehicleOnline(int RmsId);   // 新增：重新上线，随后应上报一条 Confirmed
// ②′：适配层对"作废全部命令"（InvalidateCommandsAsync）的确认。RequestId 与请求一一对应（迟到 / 不匹配的确认丢弃）；
// Success = 该车全部路线、许可、推送已作废且车已停稳；false = 作废失败（Detail 说明），内核拒绝登记
// Cell = 确认时车停稳的格（不知道为 null）：自动恢复据此复核登记格，车在等待期间又走了就按新位置重来
public record VehicleCommandsInvalidated(int RmsId, string RequestId, bool Success, string? Detail = null, int? Cell = null);
// 遥测带上载货 / 顶升高度（为 null 表示不变），内核据此更新本车 Height/Load——规划与避让候选都用真实值；Charging = 车自己报的是不是在充电（null = 说不清）
// Moving = 车正在行驶（变化时立即报，行驶中每隔几秒再报）；没扫到格码时靠它知道车没停
public record VehicleTelemetry(int RmsId, double BatteryPercent, LoadState? Load = null, HeightState? Height = null, bool? Charging = null, bool Moving = false);

// ==================== 能力位 ====================

public record HeightProfile(HeightProfileMode Mode,
                            HeightState MainAxisHeight = HeightState.Low,
                            HeightState CrossEmptyHeight = HeightState.Mid,
                            HeightState CrossLoadedHeight = HeightState.High);

public record PositionReportingCapability(
    PositionReportingKind Kind,
    int ReportPeriodMs,          // CellArrivalOnly 时填"单格耗时"量级
    bool HasMonotonicSequence,
    // 可排序义务：上报是否带设备时间。与 HasMonotonicSequence 都为假的车型拒绝注册
    bool HasDeviceTime = true,
    // 适配层是否提供序号会话号 SeqEpoch。声明了 = 每条带序号的事件都必须带会话号（缺即违约丢弃）；
    // 未声明 = 事件里的会话号一律忽略，走"上线清零序号维"的兼容口径（内核只采信声明过的字段，F0）
    bool HasSeqEpoch = false);
