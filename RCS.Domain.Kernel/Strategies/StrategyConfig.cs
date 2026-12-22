using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/StrategyConfig.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Strategies;

// yzc: 策略规格 §9 —— 策略配置。按场地整体重载，Version 随建议传递（AssignmentBasis.ConfigVersion）。
//      加载即校验（Validate）：K≤KMax、预算>0、权重非负、ResumeThreshold>ChargeThreshold、k安全>1；能力缺项拒绝开启对应功能。

public enum Segment2Mode { SpatioTemporal, Static }   // yzc: Static 仅另期实验（§3.3【偏离】），未验收不默认启用

public sealed record DispatchConfig(
    int K = 5,
    int KMax = 5,                      // yzc: KMax=K 即关闭扩 K（默认）
    Segment2Mode Segment2 = Segment2Mode.SpatioTemporal,
    long Wcross = 0,                   // yzc: 跨层罚分（拍）；默认 0，不凭经验偷设权重
    long Wlate = 0,                    // yzc: 每晚 1 拍罚多少拍
    double Wsoc = 0,                   // yzc: 拍/百分点
    double SocSoftPercent = 0,
    int DispatchEveryTicks = 2,
    // yzc: 【章节12-Shk-策略模块】§3.2/§3.3/ST-25：巷道只保留软约束（拍/每单位 LaneLoad，默认 0），只改排序、不改可行性；
    //      原 LaneAdmitPerRound / DualGapCells / LaneTokenTimeoutTicks（派车期巷道令牌）已按规格 §14 否决删除
    long LaneCongestionPenalty = 0,
    int QueuedClaimTimeoutTicks = 60,
    int RequestReconcileTimeoutTicks = 60,
    int AdmissionWaitLimitTicks = 1200,
    int Parallelism = 1,               // yzc: 试算并行度；配额先按行键/车号划定，结果与并行度无关（ST-5）
    DispatchBudget? Budget = null,
    int RetryIncompleteTicks = 10,     // 有单没试完（预算 / 搜索截断）时，隔多久再算一轮；车或任务有变化时立即算，不等它
    int RetryWaitingTicks = 60,        // 有单确定派不出且仍有空闲车时的兜底重试间隔
    bool YieldIdleBlockers = true,     // 空闲车占住任务起终点 / 挡住行驶中的车时，自动移到自由避让点
    int YieldHoldTicks = 5,            // 行驶中的车被空闲车挡住多久后让空闲车移开
    int YieldCooldownTicks = 30,       // 同一辆车两次让位（含找不到停车点）的最小间隔
    double YieldGainSeconds = 10,      // 驮着货等的车挡住别的任务：来车少等的秒数比它来回多跑的秒数多出这么多，才让它走开；排队等出口时，能近这么多秒才换地方等
    (int In, int Out)? InOutRatio = null,   // 同层出入库都有活时按这个份额轮流派；null = 只按下单先后
    int MaxOutboundPerPort = 0)        // 每个出口同时最多几台车在途（派车起到放完为止）；0 = 不限
{
    public DispatchBudget EffectiveBudget => Budget ?? new DispatchBudget();
}

/// <summary>yzc: 动作功率（W）。E动作 = P × DurationSeconds / 3600（§4.3）。</summary>
public sealed record PowerTable(
    double MoveEmptyW = 300,
    double MoveLoadedW = 450,
    double TurnW = 350,
    double PickDropW = 400,
    double ChangeLayerW = 500,
    double WaitW = 60);

public sealed record ChargingConfig(
    bool Enabled = false,              // yzc: 无可靠能耗配置则生产功能不启用
    double ChargeThreshold = 30,       // yzc: ShouldCharge：SoC ≤ 阈值（等号触发）
    double ResumeThreshold = 90,       // yzc: 迟滞：充到该值才结束
    double EffectiveCapacityWh = 2000,
    PowerTable? Power = null,
    double ReserveWh = 50,             // yzc: E保底
    double SafetyFactor = 1.2,         // yzc: k安全 > 1
    double MaxQueueWaitSec = 300,      // yzc: 排队能耗上界 = 等待功率 × 该时长
    int MaxQueueLength = 1,            // yzc: 有界排队
    double ChargerReachCongestionFactor = 1.5, // yzc: 到桩静态能耗 × 该系数作为上界估算（≥1；demo 估算，需现场标定）
    double MaxTelemetryAgeSec = 120,
    int CooldownTicks = 60,
    bool AssumeFullBattery = false,    // yzc: 仅仿真；日志标假设
    string EnergyModelVersion = "demo-1",
    // ---------- 充电档位（用户 2026-12-11 确定）。ChargeThreshold = 低电量线（低于它不派新任务、空闲立即充）；ResumeThreshold = 满电电量 ----------
    double ShutdownSoc = 5,            // 关机保护线：低于它只告警，不再自动派去充电
    double ProtectSoc = 20,            // 低电量保护线：低于它不派搬运、不让位移车，只派去充电
    double WorkSoc = 60,               // 工作电量：低于它空闲 IdleWaitLowSec 秒去充，否则空闲 IdleWaitHighSec 秒去充；闲充的车达到它可被任务叫走
    double? SameLayerOnlySoc = null,   // 达到它只许同层充电；不配 = 工作电量（为补一点电占提升机不划算）
    bool CrossLayerCharge = true,      // 跨层充电开关（还须有可用提升机）
    bool LeaveWhenFull = true,         // true = 到满电电量结束并离桩；false = 充到 100% 后原地待机
    double RechargeBelowSoc = 80,      // 离桩后电量低于它才再次闲充，防止在满电线附近来回跑
    double IdleWaitLowSec = 30,
    double IdleWaitHighSec = 60,
    int ForceFullEvery = 10,           // 正常充完这么多次后，下一次强制充到 100% 才能工作；0 = 不强制
    double EvalPeriodSeconds = 5,      // 充电评估周期（独立于派车轮）
    double StallAlarmMinutes = 15,     // 充电中电量这么久没变化就告警；0 = 不告警
    double SwapUrgentSoc = 45,         // 换桩：本层没有空桩，来车低于 ProtectSoc 时，桩上的车到这个电量就让出来
    double SwapSoc = 60,               // 换桩：来车低于 ChargeThreshold 时，桩上的车到这个电量、又充够 SwapMinMinutes 分钟才让；强制充满的不让
    double SwapMinMinutes = 10)
{
    public PowerTable EffectivePower => Power ?? new PowerTable();
    public double EffectiveSameLayerOnlySoc => SameLayerOnlySoc ?? WorkSoc;
}

// 换层参数：前三组来自旧字典 sys_dict_data，其余来自 appsettings 的 Kernel:Layer（见 LayerOptions）。
// LayerRebalanceEnabled 不单独配置：与 AllowChangeLayer 一致（提升机端口接上才启用）。
public sealed record LayerConfig(
    bool AllowChangeLayer = false,
    long CrossLayerPreferencePenalty = 0,
    bool LayerRebalanceEnabled = false,
    double? AllowChangeLayerSoc = null,        // 旧字典"允许换层电量"（%）：空闲车电量大于它才能被自动调走；没有缺省，取不到则不自动调车并告警
    int MaxVehiclesPerLayer = 3,               // 旧字典 MaxVehiclesPerLayer：没有单独设上限的层，自动调车最多调到几台（派车 / 充电不受它限制）
    IReadOnlyList<int>? ReservedLayers = null, // 旧字典 reservedVehicleLayer：没任务也要留 1 台车的层；null / 空 = 第 1 层
    IReadOnlyDictionary<int, int>? MaxVehicles = null,   // 层号 → 该层车数上限，派车 / 跨层充电 / 自动调车都不许超；没写的层不限。口径见 LayerCapacity
    int CrossLayerOrderDelaySec = 0,           // 派车排序：要别层的车过来做的单，按晚下单这么多秒排（同优先级内）；0 = 严格按下单时间
    int EvalPeriodSeconds = 20,                // 自动调车的评估周期
    int DebounceSeconds = 60,                  // 防抖：某层连续缺车这么久才调车过去
    int MinStaySeconds = 300,                  // 车到一层后至少停留这么久才会被自动调走
    int MaxConcurrentMoves = 2,                // 同时最多几台车在自动调车途中
    IReadOnlyDictionary<int, IReadOnlyList<int>>? FreeParkingCells = null)   // 层号 → 该层自由避让点（全局格号），由旧字典"X层自由避让点"解析
{
    /// <summary>保留车层（未配置默认第 1 层）</summary>
    public IReadOnlyList<int> EffectiveReservedLayers => ReservedLayers is { Count: > 0 } r ? r : new[] { 1 };
}

public enum DeadlockLevel3Mode { RequestBusiness, AutoCancelRoute, Disabled }

public sealed record DeadlockConfig(
    bool Level2Enabled = false,        // yzc: 首版关闭，显式 Skipped → 级3/4
    DeadlockLevel3Mode Level3Mode = DeadlockLevel3Mode.RequestBusiness,
    int Level1GraceTicks = 20,         // yzc: 内核级1（逐台退让）尝试时间，超过仍成环视为级1失败
    int BusinessReceiptTimeoutTicks = 60,
    int CancelConfirmTimeoutTicks = 60,
    int TotalWaitLimitTicks = 300,     // yzc: 独立总等待期限，不随环指纹/候选变化重置
    int NoProgressBudgetTicks = 120);  // yzc: 原终点静态距离未创新低的最长时间

public sealed record StrategyConfig(
    long Version,
    DispatchConfig Dispatch,
    ChargingConfig Charging,
    LayerConfig Layer,
    DeadlockConfig Deadlock)
{
    public static StrategyConfig Default(long version = 1) => new(version, new DispatchConfig(), new ChargingConfig(), new LayerConfig(), new DeadlockConfig());

    /// <summary>yzc: 加载期硬校验（§9【新增】），不合法直接抛出，不运行期静默降级。</summary>
    public StrategyConfig Validate()
    {
        var d = Dispatch;
        var b = d.EffectiveBudget;
        Require(d.K > 0 && d.K <= d.KMax, "K 必须 >0 且 ≤ KMax");
        Require(b.MaxJobsScanned > 0 && b.MaxTrialsPerRound > 0 && b.SearchNodeLimit > 0 && b.MaxPlanningExpansions > 0 && b.MaxMatchingOperations > 0, "各预算必须 >0");
        Require(d.Wcross >= 0 && d.Wlate >= 0 && d.Wsoc >= 0 && d.LaneCongestionPenalty >= 0, "权重必须非负");
        Require(d.Parallelism >= 1, "并行度必须 ≥1");
        Require(d.DispatchEveryTicks >= 1, "DispatchEveryTicks 必须 ≥1");
        Require(d.RetryIncompleteTicks >= 1 && d.RetryWaitingTicks >= 1 && d.YieldHoldTicks >= 0 && d.YieldCooldownTicks >= 1, "派车重试 / 让位间隔非法");
        var c = Charging;
        // yzc: 电量软罚分按有效容量换算 SoC，与是否启用充电策略无关：Wsoc>0 就必须有正容量，否则 /0 → NaN/∞ → 负代价边，匹配器整轮抛异常
        Require(d.Wsoc == 0 || c.EffectiveCapacityWh > 0, "Wsoc>0 时 EffectiveCapacityWh 必须 >0");
        if (c.Enabled)
        {
            Require(c.ResumeThreshold > c.ChargeThreshold, "ResumeThreshold 必须大于 ChargeThreshold");
            Require(c.ChargeThreshold is >= 0 and <= 100 && c.ResumeThreshold <= 100, "阈值必须在 0–100");
            Require(c.ShutdownSoc >= 0 && c.ShutdownSoc <= c.ProtectSoc && c.ProtectSoc <= c.ChargeThreshold && c.ChargeThreshold <= c.WorkSoc && c.WorkSoc <= c.ResumeThreshold,
                "充电档位必须满足 关机 ≤ 保护 ≤ 低电量 ≤ 工作 ≤ 满电");
            Require(c.RechargeBelowSoc <= c.ResumeThreshold && c.EffectiveSameLayerOnlySoc is >= 0 and <= 100, "再充线须 ≤ 满电电量，同层充电线须在 0–100");
            Require(c.IdleWaitLowSec >= 0 && c.IdleWaitHighSec >= 0 && c.ForceFullEvery >= 0 && c.EvalPeriodSeconds > 0 && c.StallAlarmMinutes >= 0, "充电等待 / 次数 / 周期非法");
            Require(c.SwapUrgentSoc > c.ProtectSoc && c.SwapSoc > c.ChargeThreshold && c.SwapMinMinutes >= 0, "换桩电量须高于来车的电量线");
            Require(c.SafetyFactor > 1, "k安全 必须 >1");
            Require(c.EffectiveCapacityWh > 0 && c.ReserveWh >= 0, "容量/保底非法");
            Require(c.ChargerReachCongestionFactor >= 1, "到桩估算系数必须 ≥1");
            Require(c.MaxQueueLength >= 0 && c.MaxQueueWaitSec >= 0, "排队上界非法");
        }
        var l = Layer;
        Require(l.CrossLayerOrderDelaySec >= 0, "跨层派车延后秒数不能为负");
        Require(l.MaxVehicles is null || l.MaxVehicles.Values.All(n => n >= 0), "每层车数上限不能为负");
        if (l.LayerRebalanceEnabled)
        {
            Require(l.MaxVehiclesPerLayer > 0 && l.MaxConcurrentMoves > 0, "自动调车的车数参数必须 >0");
            Require(l.EvalPeriodSeconds >= 1 && l.DebounceSeconds >= 0 && l.MinStaySeconds >= 0, "自动调车的周期 / 防抖 / 停留时间非法");
        }
        Require(Deadlock.TotalWaitLimitTicks > 0 && Deadlock.BusinessReceiptTimeoutTicks > 0, "死锁期限必须 >0");
        return this;
    }

    private static void Require(bool ok, string msg)
    {
        if (!ok) throw new ArgumentException("yzc: 策略配置非法：" + msg);
    }
}
