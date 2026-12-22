using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Domain.Kernel.Legacy;
namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 内核运行模式
    /// shk：Off = 不启动内核（默认，旧调度照常）；Shadow = 只接收上报、建模、判许可，不下发；Active = 内核接管调度（旧作业按开关门控）【迁移方案§3.5 / §6 阶段3】
    /// </summary>
    public enum KernelMode
    {
        Off,
        Shadow,
        Active,
    }

    /// <summary>
    /// 内核配置（对应 appsettings 的 Kernel 节，绑定在线 E 的宿主里做）
    /// shk：只放宿主层参数；内核算法参数仍在 KernelConfig（地图 site_config 发布），生产统一取 KernelConfig.ForProduction【迁移方案§2.3.3 / §3.5】
    /// </summary>
    /// <summary>
    /// shk：Active 的充电策略配置（Kernel:Charging 节）：充电位取地图里的充电格（Kernel:Map:ChargerDicts，即旧字典 AllChargingPositions），桩名 = 格码、进桩方向 Cross；
    /// shk：作用逻辑：Active 下旧 AutoBattey 被门控跳过，由内核充电策略接管（用户 2026-12-08 确认 E-3 一并做）。阈值按旧行为取默认：
    /// shk：触发线 = 旧字典"不分配任务的电量"（未配按 30）、满电结束 95（旧代码写死）、一桩一车不排队（旧行为）；容量 / 保底 / 安全系数无旧来源，取内核默认，待现场标定【迁移方案§2.3.12 E-3】
    /// </summary>
    public sealed class ChargingOptions
    {
        /// <summary>shk：是否启用内核充电（Active 有效；Shadow 不派车）</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>shk：触发充电的电量百分比（空闲车 SoC ≤ 该值去充）；不配 = 读旧字典 ChargeThresholdDict，字典也没有 = 30</summary>
        public double? ChargeThreshold { get; set; }

        /// <summary>shk：触发线取值的旧字典键（sys_dict_data.code）</summary>
        public string ChargeThresholdDict { get; set; } = "不分配任务的电量";

        /// <summary>满电电量：LeaveWhenFull = true 时充到它就结束并离桩；须大于触发线</summary>
        public double ResumeThreshold { get; set; } = 90;

        /// <summary>关机保护线（%）：低于它不再自动派去充电，告警等人工（车辆自己关机）</summary>
        public double ShutdownSoc { get; set; } = 5;

        /// <summary>低电量保护线（%）：低于它不派搬运、不让位移车，只派去充电</summary>
        public double ProtectSoc { get; set; } = 20;

        /// <summary>工作电量（%）：低于它空闲 IdleWaitLowSec 秒去充，达到它空闲 IdleWaitHighSec 秒去充；充电中的车达到它可被新任务叫走</summary>
        public double WorkSoc { get; set; } = 60;

        /// <summary>同层充电线（%）：达到它只许同层充电；不配 = 工作电量</summary>
        public double? SameLayerOnlySoc { get; set; }

        /// <summary>跨层充电开关：电量低于同层充电线时允许跨层找桩</summary>
        public bool CrossLayerCharge { get; set; } = true;

        /// <summary>true = 充到满电电量自动离桩；false = 充到 100% 后原地待机</summary>
        public bool LeaveWhenFull { get; set; } = true;

        /// <summary>再充线（%）：离桩后低于它才再次闲充，防止在满电线附近来回跑；设成与满电电量相同 = 不防抖</summary>
        public double RechargeBelowSoc { get; set; } = 80;

        /// <summary>电量低于工作电量时，空闲多少秒后去充</summary>
        public double IdleWaitLowSec { get; set; } = 30;

        /// <summary>电量达到工作电量时，空闲多少秒后去充</summary>
        public double IdleWaitHighSec { get; set; } = 60;

        /// <summary>正常充完多少次后，下一次强制充到 100% 才能工作（被任务叫走的不计次）；0 = 不强制</summary>
        public int ForceFullEvery { get; set; } = 10;

        /// <summary>充电评估周期（秒），独立于派车</summary>
        public double EvalPeriodSeconds { get; set; } = 5;

        /// <summary>充电中电量多少分钟没变化就告警；0 = 不告警</summary>
        public double StallAlarmMinutes { get; set; } = 15;

        /// <summary>换桩（本层没有空桩时）：来车低于低电量保护线，桩上的车到这个电量（%）就让出来</summary>
        public double SwapUrgentSoc { get; set; } = 45;

        /// <summary>换桩：来车低于低电量线，桩上的车到这个电量（%）、又充够 SwapMinMinutes 分钟才让；强制充满的只让给低于保护线的车</summary>
        public double SwapSoc { get; set; } = 60;
        public double SwapMinMinutes { get; set; } = 10;

        /// <summary>shk：每桩排队上限（旧系统一桩一车 = 0）</summary>
        public int MaxQueueLength { get; set; } = 0;

        /// <summary>shk：电池有效容量（Wh，待现场标定）</summary>
        public double EffectiveCapacityWh { get; set; } = 2000;

        /// <summary>shk：保底能量（Wh，待现场标定）</summary>
        public double ReserveWh { get; set; } = 50;

        /// <summary>shk：能耗安全系数（&gt; 1，待现场标定）</summary>
        public double SafetyFactor { get; set; } = 1.2;

        /// <summary>shk：电量遥测过期秒数（过期按电量未知，不派充电）</summary>
        public double MaxTelemetryAgeSec { get; set; } = 120;

        /// <summary>shk：同一车充电建议冷却（拍）</summary>
        public int CooldownTicks { get; set; } = 60;
    }

    /// <summary>换层参数（Kernel:Layer 节）：每层车数上限、派车时本层任务优先、自动调车。改完重启内核生效</summary>
    public sealed class LayerOptions
    {
        /// <summary>没单独写上限的层最多几台车；0 = 不限。不限时任务集中在一层会把车全叫过去，大任务量压测里一层 4 台以上就会互相堵死，2 台产量最高</summary>
        public int DefaultMaxVehicles { get; set; } = 2;

        /// <summary>每层最多几台车：层号 → 台数，如 { "1": 3, "2": 2 }；没写的层按 DefaultMaxVehicles。派车、跨层充电、自动调车都不超过它，人工换层不受限</summary>
        public Dictionary<string, int> MaxVehicles { get; set; } = new();

        /// <summary>要别层的车过来做的单，派车排序时按晚下单这么多秒算（只在同优先级内），让车先做完本层的活再换层；0 = 严格按下单时间</summary>
        public int CrossLayerOrderDelaySec { get; set; } = 120;

        /// <summary>自动调车的评估周期（秒）</summary>
        public int EvalPeriodSeconds { get; set; } = 20;

        /// <summary>防抖：某层连续缺车多少秒才调车过去</summary>
        public int DebounceSeconds { get; set; } = 60;

        /// <summary>车到一层后至少停留多少秒才会被自动调走（派车不受限）</summary>
        public int MinStaySeconds { get; set; } = 300;

        /// <summary>同时最多几台车在自动调车途中</summary>
        public int MaxConcurrentMoves { get; set; } = 2;
    }

    /// <summary>派车参数（Kernel:Dispatch 节）：候选车数量、重试间隔、空闲占位车让位</summary>
    public sealed class DispatchOptions
    {
        /// <summary>每单先精算估时最短的几辆车</summary>
        public int K { get; set; } = 5;

        /// <summary>前 K 辆都不行时，只对派不出的单接着往后试，最多试到几辆；等于 K = 不扩展</summary>
        public int KMax { get; set; } = 20;

        /// <summary>有单没算完时隔多少拍再算；车或任务有变化时立即算</summary>
        public int RetryIncompleteTicks { get; set; } = 10;

        /// <summary>有单派不出、仍有空闲车时的兜底重试间隔（拍）</summary>
        public int RetryWaitingTicks { get; set; } = 60;

        /// <summary>空闲车占住任务起终点 / 挡住行驶中的车时，自动移到自由避让点</summary>
        public bool YieldIdleBlockers { get; set; } = true;

        /// <summary>行驶中的车被空闲车挡住多少拍后，让空闲车移开</summary>
        public int YieldHoldTicks { get; set; } = 5;

        /// <summary>同一辆车两次让位的最小间隔（拍）</summary>
        public int YieldCooldownTicks { get; set; } = 30;

        /// <summary>驮着货等的车挡住别的任务时，来车少等的秒数比它来回多跑的秒数多出这么多，才让它走开</summary>
        public double YieldGainSeconds { get; set; } = 10;

        /// <summary>同一层出入库都有活时按份额轮流派车，"入库:出库"，如 "1:1"、"2:1"；只有一边有活时全给它。空 = 只按下单先后</summary>
        public string InOutRatio { get; set; } = "1:1";
    }

    /// <summary>
    /// 站台取放货（Kernel:Port 节）。检测规则所有站台共用：每一项不写设备号，按车要去的站台自动补上（写法见 Domain.Device 的 SendCheck）；
    /// 按任务是取货还是放货选规则，和站台是单向还是双向无关。某条线特殊时，在 T_DEVICE_ROUTE.ROUTE_CHECK 里填那条边（写完整设备号），填了就代替这里的
    /// </summary>
    public sealed class PortOptions
    {
        /// <summary>派车去站台取货之前查；空 = 不查</summary>
        public string PickCheck { get; set; } = "D;I";

        /// <summary>车驮着货进站台口之前查；空 = 不查</summary>
        public string DropCheck { get; set; } = "D-;I;L-";

        /// <summary>每个出库口同时最多几台车在途（派车起算，放完为止），超出的单先不派；0 = 不限</summary>
        public int MaxOutboundPerPort { get; set; } = 2;
    }

    /// <summary>
    /// shk：业务桥接参数（Kernel:Bridge 节）：作用逻辑：桥接独立于内核定时拍循环运行（读写业务库不拖慢内核 Pump）【迁移方案§2.3.12 E-3】
    /// </summary>
    public sealed class BridgeOptions
    {
        /// <summary>shk：桥接循环间隔（毫秒）：跟进作业进度、原地取放、确认取放 / 充电到桩</summary>
        public int TickMs { get; set; } = 500;

        /// <summary>shk：整表扫描 rms_tasks 的间隔（毫秒）：入池、取消 / 改车、行被删</summary>
        public int ScanMs { get; set; } = 1000;

        /// <summary>shk：原地取 / 放失败（车未停稳、离线、回执不明等）后的重试间隔（毫秒）</summary>
        public int ServiceRetryMs { get; set; } = 3000;

        /// <summary>shk：同一条告警的最短重复间隔（秒），防止刷屏</summary>
        public int WarnRepeatSec { get; set; } = 60;
    }

    /// <summary>shk：投影参数（Kernel:Projection 节）：内核车况写回旧表的合并周期；作用逻辑：投影独立于内核拍循环，写库慢不拖内核【迁移方案§2.3.12 E-4】</summary>
    public sealed class ProjectionOptions
    {
        /// <summary>shk：是否启用投影（默认启用；关掉后旧界面看不到内核车）</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>shk：合并写周期（毫秒，与旧 MonitorHub 推送节流一致）</summary>
        public int PeriodMs { get; set; } = 500;
    }

    public sealed class KernelOptions
    {
        /// <summary>运行模式，默认 Off：未配置时主程序行为与迁移前完全一致</summary>
        public KernelMode Mode { get; set; } = KernelMode.Off;

        /// <summary>场地标识（v0.4 各表的 site_id）</summary>
        public string SiteId { get; set; } = "SXC";

        /// <summary>定时拍间隔（毫秒），KernelBackground 按它驱动 Pump</summary>
        public int TickMs { get; set; } = 1000;

        /// <summary>设备端口限时（毫秒），写入 KernelConfig.DevicePortTimeoutMs</summary>
        public int DevicePortTimeoutMs { get; set; } = 2000;

        /// <summary>落库限时（毫秒），写入 KernelConfig.StoreTimeoutMs</summary>
        public int StoreTimeoutMs { get; set; } = 5000;

        /// <summary>掉线自动恢复：true = 掉线、故障或重启后，车报空闲且停稳就按上报位置自动登记并恢复调度（人工转的维护除外）；写入 KernelConfig.AutoRecoverOnReconnect</summary>
        public bool AutoRecoverOnReconnect { get; set; } = false;

        /// <summary>定位中且掉线超过多少拍转维护（原 KernelConfig 默认 300）；0 = 不转。AutoRecoverOnReconnect = true 时强制按 0 处理</summary>
        public int OfflineMaintenanceTicks { get; set; } = 300;

        /// <summary>重启后全场最多等几拍再开始派车：没上报的车照旧占着自己的格，不拖住别的车；写入 KernelConfig.RecoveryTimeoutTicks，0 = 不等</summary>
        public int RecoveryTimeoutTicks { get; set; } = 2;

        /// <summary>连续多少毫秒收不到车的心跳判离线（TCP 适配器用）</summary>
        public int VehicleOfflineMs { get; set; } = 3000;

        /// <summary>shk：地图转换与场地规则（appsettings 的 Kernel:Map 节）；启动时按它发布 / 沿用地图；作用逻辑：宿主与验收用同一份配置，代码不写位置数据【迁移方案§2.3.12 E-1】</summary>
        public SiteMapOptions Map { get; set; } = new();

        /// <summary>shk：车辆网关参数（Kernel:Gateway 节）；启动时复制一份，Shadow 由 Mode 决定，不读配置里的 Shadow【迁移方案§2.3.12 E-1】</summary>
        public Vehicles.VehicleGatewayOptions Gateway { get; set; } = new();

        // Galaxis 车型参数（Kernel:Galaxis 节）已随车型迁到 RCS.Domain.Device（GalaxisOptions，由 Startup 绑定），内核不再持有具体车型配置（2026-12-09）

        /// <summary>shk：自动登记新车：库里没有、但链路里有的车，收到第一条有效位置时按车自报的格登记进内核；作用逻辑：首次上线不用逐台人工登记，位置以车载码板为准（false = 只能人工登记）【迁移方案§2.3.12 E-1】</summary>
        public bool AutoRegisterVehicles { get; set; } = true;

        /// <summary>shk：Active 的充电策略配置（Kernel:Charging 节）【迁移方案§2.3.12 E-3】</summary>
        public ChargingOptions Charging { get; set; } = new();

        /// <summary>派车参数（Active）</summary>
        public DispatchOptions Dispatch { get; set; } = new();

        /// <summary>站台取放货检测、出口在途车数</summary>
        public PortOptions Port { get; set; } = new();

        /// <summary>避让系数（选停点的代价）</summary>
        public EvasionConfig Evasion { get; set; } = new();

        /// <summary>换层参数（每层车数上限、自动调车）</summary>
        public LayerOptions Layer { get; set; } = new();

        /// <summary>shk：业务桥接参数（Kernel:Bridge 节）【迁移方案§2.3.12 E-3】</summary>
        public BridgeOptions Bridge { get; set; } = new();

        /// <summary>shk：投影参数（Kernel:Projection 节）【迁移方案§2.3.12 E-4】</summary>
        public ProjectionOptions Projection { get; set; } = new();

        /// <summary>shk：启动失败后的重试间隔（秒，0 = 不重试）；作用逻辑：开机时库 / 网络暂不可用不至于让内核永久不起，失败期间内核不挂载、旧系统不受影响【迁移方案§2.3.12 E-1】</summary>
        public int StartRetrySec { get; set; } = 10;
    }
}
