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

// 策略配置。按场地整体重载，Version 随建议传递（AssignmentBasis.ConfigVersion）。
//      加载即校验（Validate）：K≤KMax、预算>0、ResumeThreshold>ChargeThreshold、k安全>1；能力缺项拒绝开启对应功能。

public sealed record DispatchConfig(
    int K = 5,
    int KMax = 5,                      // KMax=K 即关闭扩 K（默认）
    int DispatchEveryTicks = 2,
    int AdmissionWaitLimitTicks = 1200,
    int Parallelism = 1,               // 试算并行度；配额先按行键/车号划定，结果与并行度无关
    DispatchBudget? Budget = null,
    int RetryIncompleteTicks = 10,     // 有单没试完（预算 / 搜索截断）时，隔多久再算一轮；车或任务有变化时立即算，不等它
    int RetryWaitingTicks = 60,        // 有单确定派不出且仍有空闲车时的兜底重试间隔
    bool YieldIdleBlockers = true,     // 空闲车占住任务起终点、停在轨道或站台上时，自动移走（挡住别的车时由内核叫它让）
    double YieldGainSeconds = 10,      // 驮着货等的车挡住别的任务：来车少等的秒数比它来回多跑的秒数多出这么多，才让它走开；排队等出口时，能近这么多秒才换地方等
    (int In, int Out, int Move)? InOutRatio = null,   // 同层入库、出库、移库都有活时按这个份额轮流派；null = 只按下单先后
    int MaxOutboundPerPort = 0)        // 每个出口同时最多几台车在途（派车起到放完为止）；0 = 不限
{
    public DispatchBudget EffectiveBudget => Budget ?? new DispatchBudget();
}

/// <summary>动作功率。E动作 = P × DurationSeconds / 3600。</summary>
public sealed record PowerTable(
    double MoveEmptyW = 300,
    double MoveLoadedW = 450,
    double TurnW = 350,
    double PickDropW = 400,
    double ChangeLayerW = 500,
    double WaitW = 60);

public sealed record ChargingConfig(
    bool Enabled = false,              // 无可靠能耗配置则生产功能不启用
    double ChargeThreshold = 30,       // ShouldCharge：SoC ≤ 阈值（等号触发）
    double ResumeThreshold = 90,       // 迟滞：充到该值才结束
    double EffectiveCapacityWh = 2000,
    PowerTable? Power = null,
    double ReserveWh = 50,             // E保底
    double SafetyFactor = 1.2,         // k安全 > 1
    double MaxQueueWaitSec = 300,      // 排队能耗上界 = 等待功率 × 该时长
    int MaxQueueLength = 1,            // 有界排队
    double ChargerReachCongestionFactor = 1.5, // 到桩静态能耗 × 该系数作为上界估算（≥1；需现场标定）
    double MaxTelemetryAgeSec = 120,
    int CooldownTicks = 60,
    bool AssumeFullBattery = false,    // 仅仿真；日志标假设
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
    int ForceFullEvery = 10,           // 正常充完这么多次都没到 100%，下一次强制充到 100% 才能工作（只这一次，充到 100% 次数清零）；0 = 不强制
    double EvalPeriodSeconds = 5,      // 充电评估周期（独立于派车轮）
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
    bool LayerRebalanceEnabled = false,
    double? AllowChangeLayerSoc = null,        // 旧字典"允许换层电量"（%）：空闲车电量大于它才能被自动调走；没有缺省，取不到则不自动调车并告警
    int MaxVehiclesPerLayer = 3,               // 旧字典 MaxVehiclesPerLayer：没有单独设上限的层，自动调车最多调到几台（派车 / 充电不受它限制）
    IReadOnlyList<int>? ReservedLayers = null, // 保留层（Kernel:Layer:ReservedLayers，没写就取旧字典 reservedVehicleLayer）：这几层一直要有 1 台车，最后 1 台谁都不能叫走；null / 空 = 没有保留层
    IReadOnlyDictionary<int, int>? MaxVehicles = null,   // 层号 → 该层车数上限，派车 / 跨层充电 / 自动调车都不许超；没写的层不限。口径见 LayerCapacity
    int NoCarWaitSeconds = 600,                // 一层有单没车连续这么久，就从有 2 台以上车的层叫一台，不管那边忙不忙
    int EvalPeriodSeconds = 20,                // 自动调车的评估周期
    int DebounceSeconds = 60,                  // 防抖：某层连续缺车这么久才从别的层叫车、调车过去
    int MinStaySeconds = 300,                  // 车到一层后至少停留这么久才会被自动调走
    int MaxConcurrentMoves = 2,                // 同时最多几台车在自动调车途中
    IReadOnlyDictionary<int, IReadOnlyList<int>>? FreeParkingCells = null)   // 层号 → 该层自由避让点（全局格号），由旧字典"X层自由避让点"解析
{
    /// <summary>这一层是不是保留层</summary>
    public bool Reserved(int layer) => ReservedLayers?.Contains(layer) == true;
}

public sealed record StrategyConfig(
    long Version,
    DispatchConfig Dispatch,
    ChargingConfig Charging,
    LayerConfig Layer)
{
    public static StrategyConfig Default(long version = 1) => new(version, new DispatchConfig(), new ChargingConfig(), new LayerConfig());

    /// <summary>加载期硬校验（【新增】），不合法直接抛出，不运行期静默降级。</summary>
    public StrategyConfig Validate()
    {
        var d = Dispatch;
        var b = d.EffectiveBudget;
        Require(d.K > 0 && d.K <= d.KMax, $"Kernel:Dispatch 的 K = {d.K} 必须 >0 且 ≤ KMax = {d.KMax}");
        Require(b.MaxJobsScanned > 0 && b.MaxTrialsPerRound > 0 && b.SearchNodeLimit > 0 && b.MaxPlanningExpansions > 0 && b.MaxMatchingOperations > 0, "各预算必须 >0");
        Require(d.Parallelism >= 1, "并行度必须 ≥1");
        Require(d.DispatchEveryTicks >= 1, "DispatchEveryTicks 必须 ≥1");
        Require(d.RetryIncompleteTicks >= 1 && d.RetryWaitingTicks >= 1, "派车重试间隔非法");
        var c = Charging;
        if (c.Enabled)
        {
            const string Section = "Kernel:Charging";
            var low = (Name: "低电量线 ChargeThreshold", Value: c.ChargeThreshold);
            var protect = (Name: "低电量保护线 ProtectSoc", Value: c.ProtectSoc);
            var work = (Name: "工作电量 WorkSoc", Value: c.WorkSoc);
            var full = (Name: "满电电量 ResumeThreshold", Value: c.ResumeThreshold);
            const string LowFrom = "（ChargeThreshold 没配时取旧字典，默认是“不分配任务的电量”）";
            RequireAbove(full, low, Section, LowFrom, orEqual: false);
            Require(c.ShutdownSoc >= 0 && c.ChargeThreshold is >= 0 and <= 100 && c.ResumeThreshold <= 100 && c.EffectiveSameLayerOnlySoc is >= 0 and <= 100,
                $"{Section} 的各条电量线必须在 0–100：ShutdownSoc = {c.ShutdownSoc}，ChargeThreshold = {c.ChargeThreshold}，ResumeThreshold = {c.ResumeThreshold}，SameLayerOnlySoc = {c.EffectiveSameLayerOnlySoc}");
            RequireAbove(protect, ("关机保护线 ShutdownSoc", c.ShutdownSoc), Section);
            RequireAbove(low, protect, Section, LowFrom);
            RequireAbove(work, low, Section, LowFrom);
            RequireAbove(full, work, Section);
            RequireAbove(full, ("再充线 RechargeBelowSoc", c.RechargeBelowSoc), Section);
            Require(c.IdleWaitLowSec >= 0 && c.IdleWaitHighSec >= 0 && c.ForceFullEvery >= 0 && c.EvalPeriodSeconds > 0, "充电等待 / 次数 / 周期非法");
            RequireAbove(("换桩电量 SwapUrgentSoc", c.SwapUrgentSoc), protect, Section, orEqual: false);
            RequireAbove(("换桩电量 SwapSoc", c.SwapSoc), low, Section, LowFrom, orEqual: false);
            Require(c.SwapMinMinutes >= 0, "换桩至少充电分钟数 SwapMinMinutes 不能为负");
            Require(c.SafetyFactor > 1, "k安全 必须 >1");
            Require(c.EffectiveCapacityWh > 0 && c.ReserveWh >= 0, "容量/保底非法");
            Require(c.ChargerReachCongestionFactor >= 1, "到桩估算系数必须 ≥1");
            Require(c.MaxQueueLength >= 0 && c.MaxQueueWaitSec >= 0, "排队上界非法");
        }
        var l = Layer;
        Require(l.DebounceSeconds >= 0, $"Kernel:Layer 的防抖秒数 DebounceSeconds = {l.DebounceSeconds} 不能为负");
        RequireAbove(("没车最多等的秒数 NoCarWaitSeconds", l.NoCarWaitSeconds), ("防抖秒数 DebounceSeconds", l.DebounceSeconds), "Kernel:Layer");
        Require(l.MaxVehicles is null || l.MaxVehicles.Values.All(n => n >= 0), "每层车数上限不能为负");
        if (l.LayerRebalanceEnabled)
        {
            Require(l.MaxVehiclesPerLayer > 0 && l.MaxConcurrentMoves > 0, "自动调车的车数参数必须 >0");
            Require(l.EvalPeriodSeconds >= 1 && l.MinStaySeconds >= 0, "自动调车的周期 / 停留时间非法");
        }
        return this;
    }

    /// <summary>两个配置要一高一低：不对时写清是哪两个数、改哪里</summary>
    private static void RequireAbove((string Name, double Value) high, (string Name, double Value) low, string section, string note = "", bool orEqual = true) =>
        Require(orEqual ? high.Value >= low.Value : high.Value > low.Value,
            $"{high.Name} = {high.Value} 必须{(orEqual ? "不低于" : "高于")}{low.Name} = {low.Value}，请改 appsettings 的 {section}{note}");

    private static void Require(bool ok, string msg)
    {
        if (!ok) throw new ArgumentException("策略配置非法：" + msg);
    }
}
