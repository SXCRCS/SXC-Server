// shk：迁自 kernel-demo Scheduling.Strategies/StrategyConfig.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Strategies;

// yzc: 策略规格 §9 —— 策略配置。按场地整体重载，Version 随建议传递（AssignmentBasis.ConfigVersion）。
//      加载即校验（Validate）：K≤KMax、预算>0、权重非负、ResumeThreshold>ChargeThreshold、k安全>1；能力缺项拒绝开启对应功能。

public enum Segment2Mode { SpatioTemporal, Static }   // yzc: Static 仅另期实验（§3.3【偏离】），未验收不默认启用
public enum MatchingAlgorithm { StrictOrderMinSum }    // yzc: 首版只实现 StrictOrder + MinSumCost；Greedy 不可冒充（§3.5）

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
    DispatchBudget? Budget = null)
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
    string EnergyModelVersion = "demo-1")
{
    public PowerTable EffectivePower => Power ?? new PowerTable();
}

public sealed record LayerConfig(bool AllowChangeLayer = false, long CrossLayerPreferencePenalty = 0, bool LayerRebalanceEnabled = false);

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
        var c = Charging;
        // yzc: 电量软罚分按有效容量换算 SoC，与是否启用充电策略无关：Wsoc>0 就必须有正容量，否则 /0 → NaN/∞ → 负代价边，匹配器整轮抛异常
        Require(d.Wsoc == 0 || c.EffectiveCapacityWh > 0, "Wsoc>0 时 EffectiveCapacityWh 必须 >0");
        if (c.Enabled)
        {
            Require(c.ResumeThreshold > c.ChargeThreshold, "ResumeThreshold 必须大于 ChargeThreshold");
            Require(c.ChargeThreshold is >= 0 and <= 100 && c.ResumeThreshold <= 100, "阈值必须在 0–100");
            Require(c.SafetyFactor > 1, "k安全 必须 >1");
            Require(c.EffectiveCapacityWh > 0 && c.ReserveWh >= 0, "容量/保底非法");
            Require(c.ChargerReachCongestionFactor >= 1, "到桩估算系数必须 ≥1");
            Require(c.MaxQueueLength >= 0 && c.MaxQueueWaitSec >= 0, "排队上界非法");
        }
        Require(Deadlock.TotalWaitLimitTicks > 0 && Deadlock.BusinessReceiptTimeoutTicks > 0, "死锁期限必须 >0");
        return this;
    }

    private static void Require(bool ok, string msg)
    {
        if (!ok) throw new ArgumentException("yzc: 策略配置非法：" + msg);
    }
}
