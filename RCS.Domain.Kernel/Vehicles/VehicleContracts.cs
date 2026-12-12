using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Vehicles;

// shk：线 D 车辆网关的协议无关契约：链路（收发帧）、车型编解码（帧 ↔ 规范化状态 / 命令）、提升机乘梯端口、网关参数。
// shk：执行语义（切段、问许可、先库后发、重发、取消、停稳证据、上报事件）只写一份在 VehicleExecutor；以后料箱车 / S7 车另写 Link + Codec 即可【迁移方案§2.3.11 第二节】

/// <summary>
/// shk：车辆链路：按内核车号收发整帧。实现只负责传输（Galaxis = 包一层 GalaxisTcpConnection；测试 = 内存链路 / TCP 模拟车），不解释帧内容。
/// shk：FrameReceived / Disconnected 可在任意线程触发，网关只把它们投进该车邮箱就返回【迁移方案§2.3.11 第二节】
/// </summary>
public interface IVehicleLink {
    /// <summary>shk：发一帧给车；车未连接时抛异常（执行器按"没发出去"处理，回执超时后同号重发）</summary>
    Task SendAsync(int rmsId, byte[] frame, CancellationToken ct = default);
    /// <summary>shk：收到一帧完整帧（已过帧格式校验）</summary>
    event Action<int, byte[]>? FrameReceived;
    /// <summary>shk：该车连接断开</summary>
    event Action<int>? Disconnected;
}

/// <summary>shk：车回报的任务结果（规范化）。Galaxis：0 成功、1 收到、2 重复（视同收到）、3 异常、4 定位异常申请自恢复、其它 = 异常</summary>
public enum VehicleTaskResult { Success, Received, Duplicate, Error, Relocate }

/// <summary>shk：车的运行状态（规范化）。Galaxis carStatus：1 就绪、2 任务中、3 充电中、4 管制（手动静止）、5 异常、6 手动移动</summary>
public enum VehicleRunState { Ready, Busy, Charging, Manual, Fault, ManualMoving, Unknown }

/// <summary>
/// shk：一帧状态的规范化结果。Cell = 条码解出的实时格（全局格号；没扫到码 / 地图上没有为 null）；LogicalCell = 逻辑坐标（任务起点，完成后为终点）；
/// shk：Moving = 车自报在动（行驶方向非 0）；Load / Battery 为 null 表示本帧不可用（如电量读取失败报 0）；PalletRaised = 顶升在上位（null = 不可用）；
/// shk：PalletFault = 顶升机构异常（Galaxis palletStatus 2）；Faults = 故障码（Galaxis 为"字节 × 8 + 位 + 1"）；Seq = 报文号（0 = 任务回执帧）【迁移方案§2.3.11 第三节】
/// </summary>
public sealed record VehicleStatus(
    int Seq, int TaskNo, VehicleTaskResult TaskResult, int? Cell, int? LogicalCell,
    VehicleRunState Run, bool Moving, LoadState? Load, bool? PalletRaised, bool PalletFault, double? Battery,
    IReadOnlyList<int> Faults, int RawTaskResult, int RawCarStatus,
    // shk：只提示的告警码（如电量低、需保养），不当停车故障、只记日志（D-10）
    IReadOnlyList<int>? Notices = null);

/// <summary>shk：下发命令种类：行驶一条直线、顶升（取）、放下（放）、设置坐标（换层到位）、急停、自恢复</summary>
public enum VehicleCommandKind { Move, PickUp, DropOff, SetPosition, EmergencyStop, SelfRecover }

/// <summary>
/// shk：一条规范化下发命令（格号都是内核全局格号）。Loaded = 车当前是否载货（Galaxis 行驶帧的 hasRack）；BackMm = 自恢复回退距离（毫米）【迁移方案§2.3.11 第四节】
/// </summary>
public sealed record VehicleCommand(VehicleCommandKind Kind, int TaskNo, int FromCell, int ToCell, TravelAxis Axis, bool Loaded, int BackMm = 0);

/// <summary>
/// shk：原地取 / 放货（顶升 / 放下）的结果：Ok = 车报完成且停稳、顶升到位（取）/ 落下（放）；否则 Reason 说明（车忙 / 离线 / 车报异常 / 回执不明等）【迁移方案§2.3.12 E-3】
/// </summary>
public sealed record VehicleServiceResult(bool Ok, string Reason);

/// <summary>shk：编码结果：整帧 + 告警（如 seer 不一致按插值兜底）</summary>
public sealed record EncodedCommand(byte[] Frame, IReadOnlyList<string> Warnings);

/// <summary>
/// shk：车型编解码（纯函数，协议细节只在实现里）：状态帧 → 规范化状态；规范化命令 → 下发帧；任务号循环规则。
/// </summary>
public interface IVehicleCodec {
    /// <summary>shk：协议名（审计 / 日志用）</summary>
    string Protocol { get; }
    /// <summary>shk：解析一帧；不是状态帧（长度 / 类型不符）返回 null</summary>
    VehicleStatus? Decode(byte[] frame);
    /// <summary>shk：编码命令；字段越界 / 段不合协议抛 InvalidOperationException</summary>
    Task<EncodedCommand> EncodeAsync(int rmsId, VehicleCommand command);
    /// <summary>shk：下一任务号（与上一次不同、在协议范围内循环）</summary>
    int NextTaskNo(int previous);
    /// <summary>shk：告警码说明（日志 / 故障消息用，D-10）</summary>
    string Describe(int code) => code.ToString();
}

/// <summary>
/// shk：提升机乘梯端口（线 D 只留接口，由线 E 的提升机适配器实现；用户确认 D-8）。提升机不是 TCP 协议（走原来的 OPC UA，复用现有 ElevatorDriver），本接口与协议无关，
/// shk：TCP 网关不碰提升机通信（2026-12-07 用户明确，2026-12-10 再次确认）。一次换层 = 进梯许可 → 车驶入梯格 → 乘梯 → 发"设置坐标" → 车驶出 → 出梯完成，
/// shk：门控与旧程序一致（进车：层到位、梯内无货、允许进车；出车：层到位、允许出车；车离开后写出车完成）。层号 = 内核地图层号；liftId = Kernel:Map:Lifts 的 Id。
/// shk：未接入（网关里为 null）时换层段报失败并告警【迁移方案§2.3.11 D-8；TCP车辆链路补齐方案 L1】
/// </summary>
public interface ILiftPort {
    /// <summary>shk：进梯许可：叫梯到 layer 并等进车门控满足；true = 车可以驶入梯格，false / 异常 = 不能进（换层失败）；ct 取消 = 超时</summary>
    Task<bool> RequestEntryAsync(int rmsId, int liftId, int layer, CancellationToken ct = default);
    /// <summary>shk：乘梯：车已停在梯内 → 送到 toLayer 并等出车门控满足；true = 可以发"设置坐标"、车可驶出，false / 异常 = 乘梯失败；ct 取消 = 超时</summary>
    Task<bool> RideAsync(int rmsId, int liftId, int fromLayer, int toLayer, CancellationToken ct = default);
    /// <summary>shk：出梯完成：车已驶离梯格并停稳（或拿到许可后没进梯就放弃）→ 通知提升机（旧程序写出车完成 Flag6）并释放；失败只记日志</summary>
    Task ExitDoneAsync(int rmsId, int liftId, CancellationToken ct = default);
}

/// <summary>
/// shk：车辆网关参数（对应 appsettings 的 Kernel:Gateway 节）。时间参数全部可配（用户确认 D-7）【迁移方案§2.3.11 D-7】
/// </summary>
public sealed class VehicleGatewayOptions {
    /// <summary>shk：发出任务后多久没收到"收到 / 重复"回执就用同一任务号重发（毫秒）</summary>
    public int AckTimeoutMs { get; set; } = 3000;
    /// <summary>shk：最多重发次数；用尽仍无回执 → 任务标 Unknown、报故障，不自动换号再发</summary>
    public int MaxResend { get; set; } = 3;
    /// <summary>shk：连续多少毫秒收不到有效帧判离线</summary>
    public int OfflineMs { get; set; } = 3000;
    /// <summary>shk：停稳证据需要连续几帧（同一格、不在动、非任务中）</summary>
    public int SettleFrames { get; set; } = 2;
    /// <summary>空闲证据需要连续几帧停稳在同一格（不少于 SettleFrames）</summary>
    public int IdleFrames { get; set; } = 3;
    /// <summary>shk：停稳采样最小间隔（毫秒）：两帧周期状态帧间隔不足此值时后一帧不计入停稳帧数；0 = 不限（只按报文号 ≠ 0 计数）</summary>
    public int MinSettleIntervalMs { get; set; } = 0;
    /// <summary>shk：急停 / 失败后等停稳证据的最长时间（毫秒）；超时报"停稳步不明"，交人工登记</summary>
    public int StopEvidenceTimeoutMs { get; set; } = 30000;
    /// <summary>shk：许可问询没拿到推进时的重问间隔（毫秒）；内核有推送（PermitAvailable）时通常等不到这么久</summary>
    public int PermitRetryMs { get; set; } = 2000;
    /// <summary>shk：遥测至少每隔多少毫秒发一次（变化时立即发）</summary>
    public int TelemetryPeriodMs { get; set; } = 5000;
    /// <summary>shk：单条直线任务最多几格（0 = 不限）；超长直线在许可内的合法停点处切开【迁移方案§2.3.11 第四节】</summary>
    public int MaxSegmentCells { get; set; } = 0;
    /// <summary>shk：网关定时器间隔（毫秒）：驱动回执超时、离线判定、Wait 计时；0 = 不开定时器（测试里手动 TickAsync）</summary>
    public int TimerMs { get; set; } = 200;
    /// <summary>shk：Shadow 模式：只解码、上报事件，不发任务帧（DispatchRoute 只记录、回 Accepted）【迁移方案§2.3.11 第四节】</summary>
    public bool Shadow { get; set; }
    /// <summary>shk：单车邮箱积压告警阈值（项）：内核处理（写库 / 发帧）跟不上上报时告警，10 秒内同车只告警一次；0 = 不告警</summary>
    public int MailboxWarnDepth { get; set; } = 50;
    /// <summary>shk：T6 无进展超时（毫秒）：任务已回执（Accepted）后车不动、不在任务中、也不报完成，超过这么久报故障、任务标结果不明交人工；0 = 不检查</summary>
    public int NoProgressMs { get; set; } = 60000;
    /// <summary>shk：L2 进梯许可最长等待（毫秒）：叫梯 + 等进车门控；超时本条路线按换层失败结束；0 = 不限时</summary>
    public int LiftEntryTimeoutMs { get; set; } = 120000;
    /// <summary>shk：L2 乘梯最长等待（毫秒）：送到目标层 + 等出车门控；超时按乘梯失败进停车流程（车在梯内，提升机保持占用）；0 = 不限时</summary>
    public int LiftRideTimeoutMs { get; set; } = 180000;
}
