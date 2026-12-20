using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
// shk：迁自 kernel-demo Scheduling.Contracts/Types.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Models，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Models;

// yzc: v0.7 契约定稿（修复方案 T11）。所有类型只带数据，不带行为（方案 §0.1），
// yzc: 唯一例外是 Tick 的区间运算——它必须全链路一个口径（T2），放在契约里避免各模块各写一份。

// ==================== 时间（拍）====================

// yzc: 拍的口径定稿（方案 §7.3，T2）：左闭右开 [From, To)；Forever 代表 +∞（取代 demo 的魔法数 99999）。
public static class Tick {
    // yzc: +∞。只参与比较，不参与加减（加减一律走 AddSaturating）
    public const int Forever = int.MaxValue;

    // yzc: 两个左闭右开区间是否重叠：a.From < b.To && b.From < a.To
    public static bool Overlaps(int aFrom, int aTo, int bFrom, int bTo) => aFrom < bTo && bFrom < aTo;

    // yzc: 带饱和的加法：Forever + 任意数仍是 Forever，避免 int 溢出
    public static int AddSaturating(int t, int delta) {
        if (t == Forever) return Forever;
        long r = (long)t + delta;
        return r >= Forever ? Forever : (int)Math.Max(int.MinValue, r);
    }
}

// ==================== 位姿与动作 ====================

// yzc: v0.7 位姿带层号（T11）；CellIdx 是层内扁平索引 y*Width+x；Axis 即车体朝向所在轴（四向车无掉头）
public record Pose(int Layer, int CellIdx, TravelAxis Axis);

// yzc: 动作语义（方案 §3）；StopAtEnd 表示动作结束时停稳，停车减速由适配器在 GetDuration 里计入（T11）
public record MoveAction(
    MoveKind Kind,
    TravelAxis? FromAxis = null, TravelAxis? ToAxis = null,
    HeightState? FromHeight = null, HeightState? ToHeight = null,
    LoadState? FromLoad = null, LoadState? ToLoad = null,
    bool StopAtEnd = false,
    // shk：固定耗时（秒，不乘单车倍率、不计加减速）：提升机换层 = 固定耗时 + 层差 × 每层秒数，由车型 Expand 按提升机参数算好；其它动作为 null【迁移方案§2.3.10】
    double? FixedSec = null);

// yzc: 运动上下文（方案 §5.1）：单车的轴、高度、载货、是否从静止起步、单车倍率都在这里，
// yzc: 适配器因此可以按车型无状态注册（一个实例服务同型号所有车）
public record MotionContext(
    TravelAxis Axis,
    HeightState Height,
    LoadState Load,
    bool FromStandstill,
    double TimingMultiplier = 1.0);

// yzc: 适配器展开出的邻居候选：不含 Wait（Wait 由内核统一生成，固定 1 拍），不带代价（代价由内核用 GetDuration 算）
public record MoveOption(Pose Next, MoveAction Action, IReadOnlyList<Resource>? Needs = null);

// ==================== 场地 ====================

/// <summary>地图格子元数据</summary>
/// <param name="ScarcityWeight">稀缺度权重：只乘 Wait，不乘移动（方案 §4.3）</param>
/// <param name="NoStop">yzc: 禁停格（路口、提升机口等），截短许可不得停在这里（方案 §8.7A，T6）</param>
public record CellMeta(
    int CellIdx,
    int X, int Y,
    CellType Type,
    EdgeMask AllowedOut = EdgeMask.All,
    double ScarcityWeight = 1.0,
    bool NoStop = false,
    // yzc: 载货规则（场地配置，不按格类型写死）：LoadedNoEntry = 载货车不得驶入（如净空不够、货位有货顶不进）；
    // yzc: LoadedNoStop = 载货车可以经过但不得停（段尾 / 临时退让停点都不行）。空车不受影响
    bool LoadedNoEntry = false,
    bool LoadedNoStop = false,
    bool EmptyNoEntry = false,
    string? GroupCode = null);

// yzc: 巷道（方案 §8.12，T8）：格序列按正向排列；DeadEnd = 尽头巷道（同一口进出），执行期独占
public record Lane(
    int LaneId,
    int Layer,
    IReadOnlyList<int> Cells,
    TravelAxis Axis,
    DirectionMask AllowedDirections = DirectionMask.Both,
    bool DeadEnd = false);

// yzc: v0.7 内核可配置项（方案附录 A #15~#22 及停滞参数），代码里不再留常数（T8）
public record KernelConfig(
    int MinFollowGapTicks = 1,       // 跟车最小间隔（拍），加在他车窗口末端
    int PreGrantCells = 2,           // 剩余已许可格数 ≤ 此值时预放行
                                     // yzc: 段许可更新（评审第 5 条）：设备任务不能延长，预放行省不掉任务末端的停车，只保证停稳时下一段许可已在手；
                                     // yzc: 段许可更新：同时是判据⑤"近处必放"的距离（保证不挂死）
    double HoldTimeoutFactor = 2.0,  // 挂起超时 = 阻塞方当前段预计耗时 × 系数
    int ReplanBudget = 3,            // 连续重规划未推进 ConfirmedStep 的上限
    int PlanHorizonTicks = 600,      // 规划时域（拍）
    int SearchNodeLimit = 50000,     // 搜索节点上限
    int DistanceCacheSize = 256,     // 距离启发缓存的终点个数（LRU）
    int MaxSegmentCells = 8,         // yzc: 段许可更新 估算挂起超时；内核预放行直行视野 g+MaxSegmentCells（§5.1，用户定：直行保留 g+8）。适配层问许可不再按它封顶（评审第 2 条）
    double StallBufferRatio = 0.3,   // 停滞阈值缓冲（方案 §6.3 影响二）
    double StallLoadedBonus = 0.2,
    int StallExtraTicks = 2,
    int DeadlockScanEveryTicks = 1,  // 等待图判环周期（拍）；yzc: 【章节13-编排层】定时拍"每秒一次等待图判环"：默认 TickMs=1000，取 1 拍（原 2 拍）
    int RecoveryTimeoutTicks = 30,  // yzc: 重启重建等待首条 Confirmed 的上限（拍），超时仍未上报的车按离线冻结（方案 §8.9）
    TailCellMode TailCells = TailCellMode.AlwaysOn,  // yzc: UpdateKUn D-1 车尾格模式（#28；默认"否"=AlwaysOn，与 doc 一致）
    bool AutoZoneAtIntersections = true,  // yzc: 地图生成时自动给"路口/充电位/出入口"建区域限额（方案 §8.15）
    int PreGrantStops = 1,           // yzc: 段许可更新 §8.9 开发规格 #29：预放行遇到拐点时，只锁到拐出后第 N 个合法停点（不再锁满 g+8），减少锁格面积
    int PendingReevalTimeoutTicks = 30,   // yzc: 段许可更新 §8.9 开发规格 #30：待重评估车停在许可末端超过此拍数 → 告警"无阻塞方滞留"（每周期一次）
    // yzc: 段许可更新 §8.9 判据⑤ 代价权衡（§4.5）：远处禁停块按 C_stop ≥ C_hold 决定是否提前签发；false = 只按近处必放（晚许可简化版）
    bool BottleneckCostModel = true,
    // yzc: 段许可更新（评审第 4 条）：C_stop 按规格 §4.5 = 减速 + 起步 + StopPrecision + NonPipelineHandshake，不再计许可问询来回
    int StopPrecisionMs = 0,              // yzc: 段许可更新 停准对位的额外耗时（现场标定，demo 0）
    int NonPipelineHandshakeMs = 500,     // yzc: 段许可更新 停稳后下发下一条设备任务到车起步的握手耗时（无流水线硬件，现场标定）
    bool AdapterSegmentQueue = false,     // yzc: 段许可更新 适配层能否预收下一段（SegmentQueue）；能 → C_stop = 0（§4.5）
    double DemandHeatPerSec = 0,          // yzc: 段许可更新 未派任务车的路口需求估计（车次/秒），C_hold 附加项 heat×T²/2；demo 无统计，默认 0
    bool PushPermitAvailable = true,      // yzc: 段许可更新 §5.2：false = 关闭推送——内核照常预放行、落库，只是不触发 PermitAvailable，适配层靠问询取
    // yzc: 严格通过顺序（20261202）：判据② 的先后顺序不因原窗口过期而失效，晚点只造成等待、不会让后车插队造成对顶死锁；
    // yzc: false = 旧规则（原窗口过期即只看物理占用），仅用于仿真对照（KernelRunner --no-strict-order）
    bool StrictPassageOrder = true,
    int ResequenceWaitTicks = 4,          // yzc: 严格顺序下，后车因判据② 等一台原窗口已过期的晚点车超过此拍数 → 让晚点车重新规划（重排先后）
    // yzc: 编排层 #3（13-编排层 §3.3）：下发抛异常 = 结果未知，不回滚，按同一路线号每隔 N 拍重发；超过超时拍数仍未成功 → 转收尾（占用保持，等停稳证据 / 人工）
    int DispatchRetryIntervalTicks = 2,
    int DispatchRetryTimeoutTicks = 30,
    // yzc: 编排层 #15：落库补偿失败后每隔 N 拍重写一次当前内存状态对账，成功才解冻
    int PersistRetryIntervalTicks = 2,
    // yzc: 编排层 #19 防抖③：同一台车两次重规划（挂起超时绕行 / 晚点重排）至少间隔多少拍；死锁环解除不受此限
    // yzc: 【章节13-编排层】§13 防抖③"同一车两次重规划间隔不小于固定超时（附录 A #30）"：默认与 HoldFixedTimeoutTicks 同为 30 拍（原 2 拍）
    int MinReplanIntervalTicks = 30,
    // yzc: 避让规格 §16.2：无进展时限——请求进入自动恢复（绕行 / 退让 / 晚点重排）后，原目标静态距离超过此拍数没有创新低 → 停止新的自动恢复并告警一次
    // 要大于 ReplanBudget × MinReplanIntervalTicks，否则第一次没成功就没有第二次机会
    int NoProgressTimeoutTicks = 120,
    // yzc: 避让规格 §16.3：排队 / 续程的定时重试节拍（场地没变化时也按此节拍重试）；MaxRetryAttempts 只限"场地没变化的定时重试"次数，
    // yzc: 场地有变化的事件重试不计数（§18.2 #11：不能用 次数×节拍 误杀慢排队），最终出口是各自的期限
    int RetryEveryTicks = 2,
    int MaxRetryAttempts = 3,
    // yzc: 避让规格 §15.4 / §16.3：三个独立期限（拍）。普通排队自请求被接受起算；续程自首次具备续程资格起算；
    // yzc: 临时退让全程 = max(预计时长 × EvasionTripFactor, EvasionTripMinTicks)，自临时路线被接受起算。到期告警一次并置待人工，保留请求与占用
    int PendingDeadlineTicks = 30,
    int ContinuationDeadlineTicks = 30,
    int EvasionTripMinTicks = 30,
    double EvasionTripFactor = 2.0,
    // yzc: 【章节8.4-Shk-执行期占用】§9.4 收尾滞留：收尾中（无停稳证据）且不动超过 ClosingStallTicks 拍 → 告警并要求适配层补报停稳步；
    // yzc: 再超 ClosingFaultTicks 拍（附录 A #30 固定超时）→ 转故障、占用冻结、转人工。超时只告警 / 转状态，从不缩小占用（§8.4 推论一）
    int ClosingStallTicks = 10,
    int ClosingFaultTicks = 30,
    // yzc: 【章节6.3-Shk-位置事件】附录 A #34：已证明更新（有序号，或设备时间晚于 T）的确认却只落在已走区（"倒退上报"）时是否按越界处理。
    // yzc: 默认否 = 按迟到丢弃并计数告警（§6.3.3 L3），占用不变
    bool BackwardReportIsOutOfRange = false,
    // yzc: 【章节9.2-Shk-死锁与活性】附录 A #35：挂起超时下限（拍）；#30：无阻塞车（隔离格等）的挂起超时（拍）；#36：同一等待环两次处置尝试的最小间隔（拍）
    int HoldTimeoutFloorTicks = 4,
    int HoldFixedTimeoutTicks = 30,
    int DeadlockRetryTicks = 10,
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 附录 A #38：定位中且不在线超过此拍数 → 转维护（原因 OfflineTimeout，§8.13"超时可转维护"）；0 = 关闭
    int OfflineMaintenanceTicks = 300,
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 附录 A #39：人工登记位置发出"作废全部命令"后等异步确认的上限（拍），超时拒绝登记、占用不变（§8.13 ②′）
    int InvalidateAckTimeoutTicks = 20,
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 附录 A #40：表外迁移的处置——否（默认，上线形态）= 拒绝 + 严重告警 + 审计，不打断单写者循环；是 = 抛异常（开发期暴露缺陷）
    bool StrictStateTransitions = false,
    // yzc: 【章节6.3-Shk-位置事件】E-9 附录 A #37：同一台车连续多少条位置事件按排序键回退被丢弃 → Critical 告警一次（疑似设备重启未加会话号 / 设备时钟回拨，§6.3.2 F1）；0 = 关闭
    int OrderRegressionAlarmCount = 10,
    // shk：宿主异步模式开关；true = 上报事件只投递不等待、许可问询真异步、许可推送经单条有序通道发布（生产宿主用），
    // shk：false = demo / 验收的同步语义（事件在调用内生效、推送在调用方线程发布），保证既有用例结果不变【迁移方案§5-C-1/C-6/C-7】
    bool HostedAsyncMode = false,
    // shk：设备端口（下发 / 取消 / 补报 / 作废）在循环线程上的最长等待毫秒数；超时按"结果未知"处理（下发走同号重发），0 = 不限时（demo）【迁移方案§5-C-1】
    int DevicePortTimeoutMs = 0,
    // shk：同步落库在循环线程上的最长等待毫秒数；超时按写失败处理（走既有 PersistFault 冻结与对账），0 = 不限时（demo）【迁移方案§5-C-2】
    int StoreTimeoutMs = 0,
    // shk：是否允许 ResetAll（只清内存、不清库）；生产必须关，防止误点把内存与库弄成两份【迁移方案§1.2-阶段0】
    bool AllowResetAll = true,
    // shk：是否要求构造时必须传入持久化实现；生产必须开，防止漏配时静默退回内存库、重启丢全部占用【迁移方案§1.2-阶段0】
    bool RequireStore = false,
    // 自动恢复：true = 掉线不转维护，重启前的路线不续跑，停滞只告警；掉线 / 故障 / 收尾 / 重启待续的车报空闲且停稳（IdleConfirmed）后，
    // 按所在格自动登记（等同人工登记位置）。人工转的维护不受影响。false = 原语义（掉线超时转维护、故障等人工）
    bool AutoRecoverOnReconnect = true)
{
    /// <summary>
    /// shk：生产宿主推荐配置——在给定配置（默认 demo 配置）上打开宿主异步模式、设备与落库超时、禁用 ResetAll、强制持久化；
    /// shk：宿主（RCS.Kernel.Host）统一从这里取，避免逐项漏配【迁移方案§2.2-阶段0】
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

// yzc: 区域限额（方案 §8.15）：一片格最多同时 N 台车；判据④按"占用与该区域相交的车数"判
// yzc: 【章节8.1-Shk-资源类型】区域是派生约束，不进资源账本、不落库。CountParked = 停驻车（可调度、无活跃路线）算不算：
// yzc: 是（默认，安全口径，如安全门后方缓冲区）/ 否（流控口径，如路口、入库口——停驻车由判据① 物理挡、§11.5 驱赶）。冻结车两种口径都算
public record Zone(
    int ZoneId,
    int Layer,
    IReadOnlyList<int> Cells,
    int Capacity,
    string Name,
    bool CountParked = true);

// yzc: 场地（demo 单层）。BuildId 用于距离启发缓存失效（方案 §7.4A）
public record SiteMap(
    int Width, int Height,
    IReadOnlyList<CellMeta> Cells,
    IReadOnlyList<Lane>? Lanes = null,
    double TickMs = 1000.0,
    KernelConfig? Config = null,
    long BuildId = 1,
    int Layer = 0,
    IReadOnlyList<Zone>? Zones = null,
    // yzc: 避让模块（方案 v0.7E §4.1、§11.5）：关键格 = 通道口 / 巷道口 / 提升机口 / 路口，空闲车不该长期停（≠ 禁停格 NoStop）；
    // yzc: 避让配置 = 搜索半径、降级链、最大步数、日志等级、评分权重。都是场地配置，null 按默认 / 空处理
    IReadOnlyList<int>? KeyCells = null,
    EvasionConfig? Evasion = null,
    // yzc: 【章节8.1-Shk-资源类型】设施资源目录（提升机 / 充电位及其成员格）；null = 只有地图充电位格隐含的一格一桩
    IReadOnlyList<FacilityResource>? Facilities = null,
    // shk：多层：本图包含的层号（按层序号排列，如 1～11）；null = 单层（只有 Layer 这一层）。各层共用 Width × Height 网格，
    // shk：Cells 按层序号依次排列，共 LayerSize × 层数 个；内核格号是全局格号 = 层序号 × LayerSize + 本层格号【迁移方案§2.3.10】
    IReadOnlyList<int>? Layers = null,
    // shk：【P0-A】场地配置版本（发布地图时的 ConfigVersion）：移动请求准入核对依据用，与策略配置版本同源
    long ConfigVersion = 1) {

    /// <summary>全部提升机格（全局格号）。除了正常换层，车不许开进去：轿厢不一定在这一层</summary>
    public HashSet<int> LiftCells() => (Facilities ?? Array.Empty<FacilityResource>()).Where(f => f.Kind == ResourceKind.Lift)
        .SelectMany(f => f.Cells).Where(c => HasLayer(c.Layer)).Select(c => GlobalOf(c.Layer, c.CellIdx)).ToHashSet();

    /// <summary>shk：每层格数（Width × Height）【迁移方案§2.3.10】</summary>
    public int LayerSize => Width * Height;

    /// <summary>shk：层数（单层图为 1）</summary>
    public int LayerCount => Layers is { Count: > 0 } ls ? ls.Count : 1;

    /// <summary>shk：全局格号所在层号；单层图恒为 Layer（全局格号 = 本层格号，行为与改造前一致）【迁移方案§2.3.10】</summary>
    public int LayerOf(int cell) => Layers is { Count: > 0 } ls ? ls[cell / LayerSize] : Layer;

    /// <summary>shk：全局格号 → 本层格号（= y × Width + x）</summary>
    public int LocalOf(int cell) => cell % LayerSize;

    /// <summary>shk：该层号是否在本图里</summary>
    public bool HasLayer(int layer) => Layers is { Count: > 0 } ls ? ls.Contains(layer) : layer == Layer;

    /// <summary>shk：(层号, 本层格号) → 全局格号；层号不在本图里抛异常（不猜）【迁移方案§2.3.10】</summary>
    public int GlobalOf(int layer, int local) {
        if (Layers is not { Count: > 0 } ls) return layer == Layer ? local : throw new ArgumentOutOfRangeException(nameof(layer), layer, $"地图只有第 {Layer} 层");
        int i = -1;
        for (int k = 0; k < ls.Count; k++) if (ls[k] == layer) { i = k; break; }
        if (i < 0) throw new ArgumentOutOfRangeException(nameof(layer), layer, "地图里没有这一层");
        return i * LayerSize + local;
    }
}

// ==================== Route ====================

// yzc: 预约时间窗（方案 §7.3）：左闭右开 [FromTick, ToTick)，直行时相邻两步的窗口在行驶期间重叠（Footprint）
public record CellWindow(int Layer, int CellIdx, int FromTick, int ToTick);

// yzc: 某一步需要的非格资源（提升机等），段许可判据④按此申请
public record ResourceNeed(int Step, Resource Resource);

/// <summary>
/// yzc: Route 契约（方案 §3）。Poses[i] 即第 i 步；Reservations[i] 是第 i 步所在格的时间窗，与 Poses 一一对应；
/// yzc: Actions[i] 是从第 i-1 步到第 i 步的动作（Actions[0] 为 null）。执行期水位 ConfirmedStep / GrantedStep 都是这里的下标。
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
    // yzc: 段许可更新 §8.9 合法停点表：LegalStops[s] = 第 s 步能否当段尾（禁停格 + 车尾 Entry 规则）。规划成功后由内核按同一套规则算好，
    // yzc: 随路线下发；内核签发与适配层选段尾都查这一张表，两边判断永远一致（不会因判断不一致多停一次车）。为 null 时各自现场计算
    IReadOnlyList<bool>? LegalStops = null,
    // yzc: 编排层 #7/#8（13-编排层 §4.5，W2）：这条路线所属作业的上下文（作业号 + 完整定序键 + 版本），随路线同步落库，
    // yzc: 是定序键的持久化依据；预约表里每条窗口带的是它的同版副本。内核提交的每条路线都带；为 null 只可能是旧数据
    JobContext? Job = null,
    // yzc: 避让规格 §6.1 / §14.2：路线用途（业务移动 / 临时退让 / 业务授权移位）。临时退让路线走完不等于业务段完成
    RoutePurpose Purpose = RoutePurpose.BusinessMove,
    // yzc: 避让规格 §16.4：这条路线所在原子写组的提交版本（车辆级单调）；提交结果不明时按它向存储核对
    long CommitVersion = 0,
    // yzc: 避让规格 §16.4：临时退让链的稳定身份（同一条续程链的嵌套退让共用一个），业务移动路线为 null
    string? ContinuationId = null,
    // shk：线 B：每步动作占格快照（Footprints[s] = 第 s 步的占格，第 0 步 = 起点格），提交时与 LegalStops 一起由内核按车型算好，
    // shk：落 route_step.footprint_json（v0.4 §3.3"绑定车型版本计算的轨迹覆盖集"）；内核运行期仍按车型现场计算，不读它。为 null 只可能是旧数据【迁移方案§2.3.8】
    IReadOnlyList<IReadOnlyList<int>>? Footprints = null) {

    // yzc: 终点步下标
    public int LastStep => Poses.Count - 1;
}

// ==================== 统一优先序 ====================

/// <summary>
/// yzc: 编排层 #8~#12（13-编排层 §4.5，W2）统一定序键：越小越优先。
/// yzc: ① 作业优先级降序（数值大者优先，与内核一贯口径一致；数据库文档 task.priority "数值小优先" 需改成同一口径，#11）；
/// yzc: ② OrderTimeUtc 升序：有作业创建时间用它，否则为首次提交的 UTC；重试 / 续程 / 重规划 / 重启都沿用同一个值（不再用拍号，拍号原点跨重启会变，#12）；
/// yzc: ③ 车号升序。降序比较直接反向 CompareTo，不对优先级取负（避免 int.MinValue 取负溢出）。
/// </summary>
public readonly record struct OrderKey(int Priority, DateTime OrderTimeUtc, int RmsId) : IComparable<OrderKey> {
    public int CompareTo(OrderKey other) {
        int c = other.Priority.CompareTo(Priority);          // yzc: 优先级降序
        if (c != 0) return c;
        c = OrderTimeUtc.CompareTo(other.OrderTimeUtc);      // yzc: 时间升序
        return c != 0 ? c : RmsId.CompareTo(other.RmsId);    // yzc: 车号升序
    }
}

/// <summary>
/// yzc: 编排层 #7/#8：作业上下文 = 作业号 + 完整定序键 + 版本。版本只在急件升级这类"改键"时加一；
/// yzc: 窗口副本、路线上的上下文必须同版，不一致即冻结告警，不退化为车号序（§4.5 一致性规则）
/// </summary>
// yzc: 避让规格 §14.2 / §16.2：RequestId = 一次业务移动请求的身份（业务传入，或内核在 SubmitMove 时生成）。它随路线、排队、续程、重启一直不变：
// yzc: 临时退让、嵌套退让、续程、重规划都沿用同一个 RequestId；同号重复提交幂等，同号改目标拒绝；只有业务的新请求才换号
// shk：线 B 补 ClaimVersion = 业务认领版本（v0.4 route / vehicle_intent / vehicle_runtime.claim_version）：SubmitMove 带入，随路线、排队、续程不变；内部 / 人工移动为 null【迁移方案§2.3.8】
public record JobContext(string? JobId, OrderKey Key, long Version = 1, string? RequestId = null, long? ClaimVersion = null);

// ==================== 资源账本 ====================

/// <summary>
/// yzc: 【章节8.1-Shk-资源类型】资源 key（方案 §8.1）。身份 = (类型, 编码 Id)；层与格只是资源目录里的成员格，不进入身份。
/// yzc: 【章节8.1-Shk-资源类型】唯一例外：Cell 只用于人工隔离，身份 = (层, 格索引)。SiteRuntime 按场地隔离，所以不带 SiteId。
/// yzc: 【章节8.1-Shk-资源类型】record 全字段参与相等：一律经工厂方法构造；账本入口再 Normalize() 一次（防御"从不同层口构造出两台提升机"）
/// </summary>
public record Resource(ResourceKind Kind, int Layer, int CellIdx = -1, int Id = -1) {
    public static Resource Lift(int code) => new(ResourceKind.Lift, -1, -1, code);
    public static Resource ChargingPoint(int code) => new(ResourceKind.ChargingPoint, -1, -1, code);
    public static Resource Lane(int code) => new(ResourceKind.Lane, -1, -1, code);
    public static Resource Cell(int layer, int cellIdx) => new(ResourceKind.Cell, layer, cellIdx, -1);

    /// <summary>yzc: 【章节8.1-Shk-资源类型】归一化：格保留 (层, 格)，其它类型只保留 (类型, 编码)</summary>
    public Resource Normalize() => Kind == ResourceKind.Cell
        ? (Id == -1 ? this : this with { Id = -1 })
        : (Layer == -1 && CellIdx == -1 ? this : this with { Layer = -1, CellIdx = -1 });

    /// <summary>yzc: 【章节8.1-Shk-资源类型】设施（独占）：提升机、充电位</summary>
    public bool IsFacility => Kind is ResourceKind.Lift or ResourceKind.ChargingPoint;

    public override string ToString() => Kind == ResourceKind.Cell ? $"Cell({Layer},{CellIdx})" : $"{Kind}#{Id}";
}

// yzc: 【章节8.1-Shk-资源类型】格引用（层, 格索引）：设施成员格可跨层（提升机各层口）
public readonly record struct CellRef(int Layer, int CellIdx);

/// <summary>
/// yzc: 【章节8.1-Shk-资源类型】设施资源定义（场地配置的资源目录）：类型（Lift / ChargingPoint）、编码、显示码、成员格。
/// yzc: 第 s 步 Footprint 与成员格相交即"需要"该设施（§8.1）。地图里未被任何设施覆盖的充电位格，内核隐含一个"一格一桩"的充电位设施
/// </summary>
// shk：多层（§2.3.10）：Cells 的 CellIdx 是该层的本层格号，由地图换算成全局格号。提升机参数：
// shk：LiftSecPerLayer / LiftFixedSec = 换层耗时（固定 + 层差 × 每层秒数，不乘单车倍率）；CarriesLoaded = 能否载载货车（用户确认：不能，默认 false）。
// shk：只有成员格分布在不同层时才产生换层动作（同层多口的提升机只作独占资源，行为与改造前一致）【迁移方案§2.3.10】
// shk：Approach = 提升机各层层间线格（conveyor{层} 设备的取货格、放货格），不是成员格：只用于本车的租约释放与出车完成判定（2026-12-18 换层重构）
public record FacilityResource(ResourceKind Kind, int Id, string Code, IReadOnlyList<CellRef> Cells,
                               double LiftSecPerLayer = 0, double LiftFixedSec = 0, bool CarriesLoaded = false,
                               IReadOnlyList<CellRef>? Approach = null);

/// <summary>
/// yzc: 资源账本记录（方案 §8.2）：删除了 FromTick/ToTick、SuspectSinceUtc、SuspendReason（v0.7）。
/// yzc: 【章节8.2-Shk-两层占用】增 RouteId / Step = 申请时的路线号与步号（审计、处置界面"持有原因"）；隔离为 null / -1。
/// yzc: 【章节8.2-Shk-两层占用】Released 只是落库墓碑：内存账本只有 Held / Quarantined。合法组合见 §8.2（账本入口校验）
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

// yzc: 阻塞信息：谁挡住了第几步、什么原因；BlockedByRmsId 为空表示被隔离格挡住
// yzc: 【章节9.1-Shk-死锁与活性】L1：增 AllBlockers（全部阻塞车，第一个 = BlockedByRmsId；为空等价只有 BlockedByRmsId）。边语义由 Reason 派生（ZoneFull = 任一，其余 = 全部）。
// yzc: 【章节9.1-Shk-死锁与活性】record 默认 Equals 会比较列表引用，所以不要对 PermitBlocker 做 == / Equals（SetHold 只比较 Step 与 BlockedByRmsId）
public record PermitBlocker(int? BlockedByRmsId, int Step, WaitReason Reason, IReadOnlyList<int>? AllBlockers = null) {
    /// <summary>yzc: 【章节9.1-Shk-死锁与活性】全部阻塞车（第一个 = BlockedByRmsId）；隔离格等无阻塞车时为空</summary>
    public IReadOnlyList<int> Blockers => AllBlockers is { Count: > 0 } a ? a : BlockedByRmsId is int b ? new[] { b } : Array.Empty<int>();
}

/// <summary>
/// yzc: 段许可三态（方案 §8.7A，T6）。按步序表达：Grant / Truncated 给出许可到第几步（含），
/// yzc: Truncated 的末步一定是合法停点；Hold 表示一步都不许可。
/// </summary>
public abstract record SegmentPermitResult {
    public sealed record Grant(int ToStep) : SegmentPermitResult;
    public sealed record Truncated(int ToStep, PermitBlocker Blocker) : SegmentPermitResult;
    public sealed record Hold(PermitBlocker Blocker) : SegmentPermitResult;
}

// yzc: 内核主动推送的许可（阻塞解除 / 预放行），适配层收到即可下发 (旧许可末步, GrantedToStep]
public record PermitPush(int RmsId, string RouteId, int GrantedToStep);

// ==================== 上行事件 ====================

// yzc: v0.7 位置事件（方案 §6.2）：不带内核拍号（内核收到时用 IClock 打戳）；
// yzc: 带 RouteId 以便按旧 Route 解释迟到事件；DeviceUtc 只用于监控与歧义判定
// yzc: 【章节6.3-Shk-位置事件】§6.3.1 适配层义务：RouteId 只填设备回显的路线号（不回显填空，不得按"最后下发"猜）；
// yzc: Seq / DeviceUtc 至少带其一（可排序）；SeqEpoch = 序号会话号，设备序号重置（重启、回绕）时适配层加一，
// yzc: 内核按 (SeqEpoch, Seq) 字典序去重。SeqEpoch 为空 = 适配层不提供会话语义，内核退回"上线清零"的兼容口径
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

// yzc: 任务进度（方案 §2.4、§10）：StopStep = 失败 / 取消后车停稳的步序，内核据此收回 GrantedStep
// yzc: 【章节6.3-Shk-位置事件】E-9：CompletedStep = 已完成步（§2.4 / §6.3.5）：推进取放等"不换格"的步；须在 (c, g]（残余为 (rc, rg]）内且第 c 步到该步全部同格，否则不采信并告警
public record VehicleTaskProgress(int RmsId, string RouteId, KernelTaskStatus Status, int? StopStep = null, string? Reason = null, int? CompletedStep = null);
public record VehicleFaulted(int RmsId, string Code, string Message);
/// <summary>
/// 空闲证据：车报就绪 / 充电中、停稳在 Cell（连续多帧同一条码）、无故障、车上没有未结束的任务、近期没给它发过指令。
/// Clean = 执行器侧也没有路线 / 任务 / 待对账项；Carrying = 车上是否带货（顶升在上位且有货 = true，顶升在下位 = false，说不清 = null）；
/// GoodsAbove = 车上方有没有货（不管托板高低）
/// </summary>
public record VehicleIdleConfirmed(int RmsId, int Cell, bool Clean, bool? Carrying, bool GoodsAbove = false);
// shk：换层结束：车已离开提升机格和层间线格并停稳（或路线终点就在层间线格），执行器已写出车完成 6 → 内核可释放该提升机租约（2026-12-18 换层重构）
public record VehicleLiftReleased(int RmsId, int LiftId);
// shk：重启后接着换层：执行器认领了重启前没做完的换层组，车停稳在 Cell（轿厢里或梯外），请内核从这一格重新算路到原目标；没有路线前约每秒报一次（2026-12-18）
public record VehicleLiftResume(int RmsId, int Cell, int LiftId);
public record VehicleOffline(int RmsId);
public record VehicleOnline(int RmsId);   // yzc: v0.7 新增：重新上线，随后应上报一条 Confirmed
// yzc: 【章节8.3-Shk-车辆状态机】E-10 §8.13 ②′：适配层对"作废全部命令"（InvalidateCommandsAsync）的确认。RequestId 与请求一一对应（迟到 / 不匹配的确认丢弃）；
// yzc: Success = 该车全部路线、许可、推送已作废且车已停稳；false = 作废失败（Detail 说明），内核拒绝登记
// Cell = 确认时车停稳的格（不知道为 null）：自动恢复据此复核登记格，车在等待期间又走了就按新位置重来
public record VehicleCommandsInvalidated(int RmsId, string RequestId, bool Success, string? Detail = null, int? Cell = null);
// yzc: 避让规格 §1.1 / 批次 A：遥测带上载货 / 顶升高度（为 null 表示不变），内核据此更新本车 Height/Load——规划与避让候选都用真实值，不再恒 Low / Empty
public record VehicleTelemetry(int RmsId, double BatteryPercent, LoadState? Load = null, HeightState? Height = null);

// ==================== 能力位 ====================

public record HeightProfile(HeightProfileMode Mode,
                            HeightState MainAxisHeight = HeightState.Low,
                            HeightState CrossEmptyHeight = HeightState.Mid,
                            HeightState CrossLoadedHeight = HeightState.High);

public record PositionReportingCapability(
    PositionReportingKind Kind,
    int ReportPeriodMs,          // yzc: CellArrivalOnly 时填"单格耗时"量级（方案附录 A #2）
    bool ReportsMovingState,
    bool HasMonotonicSequence,
    // yzc: 【章节6.3-Shk-位置事件】§6.3.1 可排序义务：上报是否带设备时间。与 HasMonotonicSequence 都为假的车型拒绝注册
    bool HasDeviceTime = true,
    // yzc: 【章节6.3-Shk-位置事件】附录 A #3 附带声明：停稳上报（Moving=否）= 整车已就位（精定位完成、车身不再压上一格）。
    // yzc: 只有 ReportsMovingState 与本项都为真，"原地 + Moving=否"才算停稳确认（§6.3.4、§8.4，只清车尾格）
    bool StopReportMeansSettled = false,
    // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.1：适配层是否提供序号会话号 SeqEpoch。声明了 = 每条带序号的事件都必须带会话号（缺即违约丢弃）；
    // yzc: 未声明 = 事件里的会话号一律忽略，走"上线清零序号维"的兼容口径（内核只采信声明过的字段，§6.3.2 F0）
    bool HasSeqEpoch = false);
