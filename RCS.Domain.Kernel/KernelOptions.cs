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
using Microsoft.Extensions.Configuration;
namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 内核运行模式
    /// Off = 不启动内核（默认，旧调度照常）；Shadow = 只接收上报、建模、判许可，不下发；Active = 内核接管调度（旧作业按开关门控）
    /// </summary>
    public enum KernelMode
    {
        Off,
        Shadow,
        Active,
    }

    /// <summary>
    /// 内核配置（对应 appsettings 的 Kernel 节，绑定在线 E 的宿主里做）
    /// 内核算法参数在 KernelConfig 里，用代码里的缺省值加 KernelConfig.ForProduction，只有这里列出的几项能配；site_config 表里的内核参数、避让参数两列固定是 {}，没人读，改了不起作用
    /// </summary>
    /// <summary>
    /// Active 的充电策略配置（Kernel:Charging 节）：充电位取地图里的充电格（Kernel:Map:ChargerDicts，即旧字典 AllChargingPositions），桩名 = 格码、进桩方向 Cross；
    /// 作用逻辑：Active 下旧 AutoBattey 被门控跳过，由内核充电策略接管（用户 2026-12-08 确认 一并做）。阈值按旧行为取默认：
    /// 触发线 = 旧字典"不分配任务的电量"（未配按 30）、满电结束 95（旧代码写死）、一桩一车不排队（旧行为）；容量 / 保底 / 安全系数无旧来源，取内核默认，待现场标定
    /// </summary>
    public sealed class ChargingOptions
    {
        /// <summary>是否启用内核充电（Active 有效；Shadow 不派车）</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>触发充电的电量百分比（空闲车 SoC ≤ 该值去充）；不配 = 读旧字典 ChargeThresholdDict，字典也没有 = 30</summary>
        public double? ChargeThreshold { get; set; }

        /// <summary>触发线取值的旧字典键（sys_dict_data.code）</summary>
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

        /// <summary>正常充完多少次都没到 100%，下一次强制充到 100% 才能工作，只强制这一次，充到 100% 次数清零（被任务叫走的不计次）；0 = 不强制</summary>
        public int ForceFullEvery { get; set; } = 10;

        /// <summary>充电评估周期（秒），独立于派车</summary>
        public double EvalPeriodSeconds { get; set; } = 5;

        /// <summary>换桩（本层没有空桩时）：来车低于低电量保护线，桩上的车到这个电量（%）就让出来</summary>
        public double SwapUrgentSoc { get; set; } = 45;

        /// <summary>换桩：来车低于低电量线，桩上的车到这个电量（%）、又充够 SwapMinMinutes 分钟才让；强制充满的只让给低于保护线的车</summary>
        public double SwapSoc { get; set; } = 60;
        public double SwapMinMinutes { get; set; } = 10;

        /// <summary>每桩排队上限（旧系统一桩一车 = 0）</summary>
        public int MaxQueueLength { get; set; } = 0;

        /// <summary>电池有效容量（Wh，待现场标定）</summary>
        public double EffectiveCapacityWh { get; set; } = 2000;

        /// <summary>保底能量（Wh，待现场标定）</summary>
        public double ReserveWh { get; set; } = 50;

        /// <summary>能耗安全系数（&gt; 1，待现场标定）</summary>
        public double SafetyFactor { get; set; } = 1.2;

        /// <summary>电量遥测过期秒数（过期按电量未知，不派充电）</summary>
        public double MaxTelemetryAgeSec { get; set; } = 120;

        /// <summary>同一车充电建议冷却（拍）</summary>
        public int CooldownTicks { get; set; } = 60;
    }

    /// <summary>换层参数（Kernel:Layer 节）：每层车数上限、什么时候从别的层叫车、自动调车。改完重启内核生效</summary>
    public sealed class LayerOptions
    {
        /// <summary>没单独写上限的层最多几台车；0 = 不限（不要用：单子先下的那一层会把车全叫过去，别的层没车干活）。调高只在单子集中在一两层时有好处，单子分散时反而少做，见 docs/审查/避让和路线评审.md 第 6 节第 8 条</summary>
        public int DefaultMaxVehicles { get; set; } = 2;

        /// <summary>每层最多几台车：层号 → 台数，如 { "1": 3, "2": 2 }；没写的层按 DefaultMaxVehicles。派车、跨层充电、自动调车都不超过它，人工换层不受限</summary>
        public Dictionary<string, int> MaxVehicles { get; set; } = new();

        /// <summary>保留层：层号列表，可以写多层，如 [1, 3]。这几层一直要有 1 台车：最后 1 台不会被别的层的单、自动调车、跨层充电叫走，没车了自动补 1 台；人工换层、移车不受限。
        /// 写了就以它为准，[] = 没有保留层；不写 = 沿用旧字典 reservedVehicleLayer</summary>
        public List<int>? ReservedLayers { get; set; }

        /// <summary>一层有单没车，连续这么久还没等到车，就从有 2 台以上车的层叫一台，不管那边忙不忙；不能小于 DebounceSeconds</summary>
        public int NoCarWaitSeconds { get; set; } = 600;

        /// <summary>自动调车的评估周期（秒）</summary>
        public int EvalPeriodSeconds { get; set; } = 20;

        /// <summary>防抖：某层连续缺车这么久，才从别的层叫车（派车跨层叫车、自动调车共用）</summary>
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

        /// <summary>空闲车占住任务起终点、停在轨道或站台上时，自动移走</summary>
        public bool YieldIdleBlockers { get; set; } = true;

        /// <summary>驮着货等的车挡住别的任务时，来车少等的秒数比它来回多跑的秒数多出这么多，才让它走开</summary>
        public double YieldGainSeconds { get; set; } = 10;

        /// <summary>同一层入库、出库、移库都有活时按份额轮流派车，"入库:出库:移库"，如 "1:1:1"、"2:1:1"；没活的那种不留车。只写两项 = 移库不参与。空 = 只按下单先后</summary>
        public string InOutRatio { get; set; } = "1:1:1";
    }

    /// <summary>
    /// 站台取放货（Kernel:Port 节）。检测规则所有站台共用：每一项不写设备号，按车要去的站台自动补上（写法见 Domain.Device 的 SendCheck）；
    /// 按任务是取货还是放货选规则，和站台是单向还是双向无关。某条线特殊时，在 T_DEVICE_ROUTE.ROUTE_CHECK 里填那条边（写完整设备号），填了就代替这里的
    /// </summary>
    public sealed class PortOptions
    {
        /// <summary>派车去站台取货之前查：有货、空闲、允许四向车取货（4.2）；空 = 不查</summary>
        public string PickCheck { get; set; } = "D;I;D.4.2";

        /// <summary>车驮着货送去站台，出发之前和开进层间线之前各查一次：没货、空闲、没有逻辑有货、允许四向车放货（4.3）；空 = 不查</summary>
        public string DropCheck { get; set; } = "D-;I;L-;D.4.3";

        /// <summary>每个出库口同时最多几台车在途（派车起算，放完为止），超出的单先不派；0 = 不限</summary>
        public int MaxOutboundPerPort { get; set; } = 2;
    }

    /// <summary>
    /// 业务桥接参数（Kernel:Bridge 节）：作用逻辑：桥接独立于内核定时拍循环运行（读写业务库不拖慢内核 Pump）
    /// </summary>
    public sealed class BridgeOptions
    {
        /// <summary>桥接循环间隔（毫秒）：跟进作业进度、原地取放、确认取放 / 充电到桩</summary>
        public int TickMs { get; set; } = 500;

        /// <summary>整表扫描 rms_tasks 的间隔（毫秒）：入池、取消 / 改车、行被删</summary>
        public int ScanMs { get; set; } = 1000;

        /// <summary>原地取 / 放失败（车未停稳、离线、回执不明等）后的重试间隔（毫秒）</summary>
        public int ServiceRetryMs { get; set; } = 3000;

        /// <summary>同一条告警的最短重复间隔（秒），防止刷屏</summary>
        public int WarnRepeatSec { get; set; } = 60;
    }

    /// <summary>投影参数（Kernel:Projection 节）：内核车况写回旧表的合并周期；作用逻辑：投影独立于内核拍循环，写库慢不拖内核</summary>
    public sealed class ProjectionOptions
    {
        /// <summary>是否启用投影（默认启用；关掉后旧界面看不到内核车）</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>合并写周期（毫秒，与旧 MonitorHub 推送节流一致）</summary>
        public int PeriodMs { get; set; } = 500;
    }

    public sealed class KernelOptions
    {
        /// <summary>运行模式，默认 Off：未配置时主程序行为与迁移前完全一致</summary>
        public KernelMode Mode { get; set; } = KernelMode.Off;

        /// <summary>场地标识</summary>
        public string SiteId { get; set; } = "SXC";

        /// <summary>定时拍间隔（毫秒），KernelBackground 按它驱动 Pump</summary>
        public int TickMs { get; set; } = 1000;

        /// <summary>设备端口限时（毫秒），写入 KernelConfig.DevicePortTimeoutMs</summary>
        public int DevicePortTimeoutMs { get; set; } = 2000;

        /// <summary>内核每条 SQL 限时（毫秒）：取写权、启动读库、写库、写审计和告警都按它，写入 KernelConfig.StoreTimeoutMs；0 = 不限</summary>
        public int StoreTimeoutMs { get; set; } = 5000;

        /// <summary>掉线自动恢复：true = 掉线、故障或重启后，车报空闲且停稳就按上报位置自动登记并恢复调度（人工转的维护除外）；写入 KernelConfig.AutoRecoverOnReconnect</summary>
        public bool AutoRecoverOnReconnect { get; set; } = false;

        /// <summary>定位中且掉线超过多少拍转维护（缺省 300）；0 = 不转。AutoRecoverOnReconnect = true 时强制按 0 处理</summary>
        public int OfflineMaintenanceTicks { get; set; } = 300;

        /// <summary>重启后全场最多等几拍再开始派车：没上报的车照旧占着自己的格，不拖住别的车；写入 KernelConfig.RecoveryTimeoutTicks，0 = 不等</summary>
        public int RecoveryTimeoutTicks { get; set; } = 2;

        /// <summary>内核历史表（kernel_job_his、move_request_his、outbox_msg_his、kernel_audit_his、device_task_his）保留多少天，超过的每天清一次、永久删除；0 = 不清</summary>
        public int HistoryKeepDays { get; set; } = 90;

        /// <summary>连续多少毫秒收不到车的心跳判离线（TCP 适配器用）</summary>
        public int VehicleOfflineMs { get; set; } = 3000;

        /// <summary>地图转换与场地规则（appsettings 的 Kernel:Map 节）；启动时按它发布 / 沿用地图；作用逻辑：宿主与验收用同一份配置，代码不写位置数据</summary>
        public SiteMapOptions Map { get; set; } = new();

        /// <summary>车辆网关参数（Kernel:Gateway 节）；启动时复制一份，Shadow 由 Mode 决定，不读配置里的 Shadow</summary>
        public Vehicles.VehicleGatewayOptions Gateway { get; set; } = new();

        // Galaxis 车型参数（Kernel:Galaxis 节）已随车型迁到 RCS.Domain.Device（GalaxisOptions，由 Startup 绑定），内核不再持有具体车型配置（2026-12-09）

        /// <summary>自动登记新车：库里没有、但链路里有的车，收到第一条有效位置时按车自报的格登记进内核；作用逻辑：首次上线不用逐台人工登记，位置以车载码板为准（false = 只能人工登记）</summary>
        public bool AutoRegisterVehicles { get; set; } = true;

        /// <summary>Active 的充电策略配置（Kernel:Charging 节）</summary>
        public ChargingOptions Charging { get; set; } = new();

        /// <summary>派车参数（Active）</summary>
        public DispatchOptions Dispatch { get; set; } = new();

        /// <summary>站台取放货检测、出口在途车数</summary>
        public PortOptions Port { get; set; } = new();

        /// <summary>避让系数（选停点的代价）</summary>
        public EvasionConfig Evasion { get; set; } = new();

        /// <summary>换层参数（每层车数上限、自动调车）</summary>
        public LayerOptions Layer { get; set; } = new();

        /// <summary>业务桥接参数（Kernel:Bridge 节）</summary>
        public BridgeOptions Bridge { get; set; } = new();

        /// <summary>投影参数（Kernel:Projection 节）</summary>
        public ProjectionOptions Projection { get; set; } = new();

        /// <summary>启动失败后的重试间隔（秒，0 = 不重试）；作用逻辑：开机时库 / 网络暂不可用不至于让内核永久不起，失败期间内核不挂载、旧系统不受影响</summary>
        public int StartRetrySec { get; set; } = 10;

        /// <summary>绑定以后补一处：系统读配置时把 [] 当成没写，而保留层写 [] 是“没有保留层”、没写才沿用旧字典，要从原始配置（Kernel 节）里分清</summary>
        public KernelOptions KeepEmptyList(IConfiguration kernel)
        {
            if (Layer.ReservedLayers is null && kernel.GetSection("Layer").GetChildren().Any(x => x.Key.Equals(nameof(LayerOptions.ReservedLayers), StringComparison.OrdinalIgnoreCase) && x.Value is null))
                Layer.ReservedLayers = [];
            return this;
        }
    }
}
