using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Vehicles;

// shk：线 D 车辆网关的协议无关契约：链路（收发帧）、车型编解码（帧 ↔ 规范化状态 / 命令）、提升机换层服务与换层指令组台账、网关参数。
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
    IReadOnlyList<int>? Notices = null,
    // 车上方有没有货（不管托板高低；空车停在货位下方也报有货）；null = 车型不报
    bool? GoodsAbove = null);

/// <summary>shk：下发命令种类：行驶一条直线、顶升（取）、放下（放）、设置坐标（换层到位）、急停、自恢复</summary>
public enum VehicleCommandKind { Move, PickUp, DropOff, SetPosition, EmergencyStop, SelfRecover }

/// <summary>
/// shk：一条规范化下发命令（格号都是内核全局格号）。Loaded = 是否按载货行驶（送货路线一律是；Galaxis 行驶帧的 hasRack）；BackMm = 自恢复回退距离（毫米）【迁移方案§2.3.11 第四节】
/// </summary>
public sealed record VehicleCommand(VehicleCommandKind Kind, int TaskNo, int FromCell, int ToCell, TravelAxis Axis, bool Loaded, int BackMm = 0);

/// <summary>
/// shk：原地取 / 放货（顶升 / 放下）的结果：Ok = 车报完成且停稳、顶升到位（取）/ 落下（放）；否则 Reason 说明（车忙 / 离线 / 车报异常 / 回执不明等）【迁移方案§2.3.12 E-3】
/// Empty = 顶升做完了但没有顶到货（空顶，车照样报成功）；
/// NeedManual = 指令发出后没有做完、结果不明，或车况不对，不能自动重试，要人到现场处理（false 的失败是没发出去，稍后可重试）
/// </summary>
public sealed record VehicleServiceResult(bool Ok, string Reason, bool Empty = false, bool NeedManual = false);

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
/// <summary>shk：提升机换层单步结果：Ok = 写成功 / 条件满足；否则 Reason 说明，Fault = 提升机故障码（0 = 不是提升机故障：没配置、写失败、被取消等）</summary>
public sealed record LiftStepResult(bool Ok, string? Reason = null, int Fault = 0);

/// <summary>
/// shk：提升机换层服务（2026-12-18 换层重构，替换原 ILiftPort）：无状态单步操作，由基础设施的 LiftService 实现（唯一写提升机 DB1 的地方）。
/// shk：liftId = 内核提升机编号（Kernel 提升机清单的 Id）；layer = 内核地图层号。换层的先后顺序由内核路线决定，服务不记进度。
/// shk：等待类单步没有超时，只随 ct 取消结束；提升机报故障时立即返回故障（执行器标故障、报警，稍后再等）。设计见 docs/提升机换层重构设计.md 第五节
/// </summary>
public interface ILiftService {
    /// <summary>shk：取车：命令 2、任务号、起始层层间线设备号，再头写 1</summary>
    Task<LiftStepResult> SendPickupAsync(int liftId, int layer, int taskNo, CancellationToken ct = default);
    /// <summary>shk：等进车：取车完成则头写 2 应答；再等进车门控（空闲 + .0 无物 + .1 到位 + .2 允许进车）</summary>
    Task<LiftStepResult> WaitEntryReadyAsync(int liftId, int taskNo, CancellationToken ct = default);
    /// <summary>shk：进车完成并送车：确认 .0 有物，写字节 8 = 5，再写送车命令（3、任务号、目标层层间线设备号）、头写 1</summary>
    Task<LiftStepResult> EntryDoneAndSendAsync(int liftId, int toLayer, int taskNo, CancellationToken ct = default);
    /// <summary>shk：等出车：送车完成则头写 2 应答；再等出车门控（.1 到位 + .3 允许出车）</summary>
    Task<LiftStepResult> WaitExitReadyAsync(int liftId, int taskNo, CancellationToken ct = default);
    /// <summary>shk：出车完成：只写字节 9 = 6（提升机解锁；取消 / 结束换层也用它）</summary>
    Task<LiftStepResult> ExitDoneAsync(int liftId, CancellationToken ct = default);
    /// <summary>shk：读一次提升机当前任务号（DB2）：重启后判断重启前的取车 / 送车命令 PLC 收到没有</summary>
    Task<LiftTaskNoResult> ReadTaskNoAsync(int liftId, CancellationToken ct = default);
}

/// <summary>shk：提升机当前任务号读取结果：Ok = 读到；否则 Reason 说明</summary>
public sealed record LiftTaskNoResult(bool Ok, int TaskNo = 0, string? Reason = null);

/// <summary>shk：换层的 4 步（T_DEVICE_TASK 一组 4 行的顺序）</summary>
public enum LiftStep { Pickup = 0, Enter = 1, Send = 2, Exit = 3 }

/// <summary>shk：换层一步的状态（对应设备指令状态：等待 = Created、进行 = Running、完成 = Completed、故障 = Error）</summary>
public enum LiftStepState { Waiting, Running, Done, Fault }

/// <summary>shk：一次换层的设备指令组：组号（TASK_GROUP）、取车任务号、送车任务号（提升机协议任务号 1~1000）</summary>
public sealed record LiftTaskGroup(int Group, int PickupTaskNo, int SendTaskNo);

/// <summary>
/// shk：台账里还没结束的一组换层（重启后接着做，2026-12-18）：Steps 按 LiftStep 顺序放 4 步的状态；Order = 建组先后（大的新）。
/// shk：Waiting 的取车 / 送车行 = 命令还没写给 PLC（命令写成功后才标 Running）
/// </summary>
public sealed record LiftOpenGroup(int RmsId, int LiftId, int FromLayer, int ToLayer, LiftTaskGroup Group, IReadOnlyList<LiftStepState> Steps, long Order) {
    public LiftStepState StateOf(LiftStep step) => Steps[(int)step];
}

/// <summary>
/// shk：换层设备指令组台账（实现写旧设备指令表 T_DEVICE_TASK，一组 4 行：取车 → 车进提升机 → 送车 → 车出提升机；用户 2026-12-18 确认）。
/// shk：界面（任务中心）直接看；人工"重发 / 完成指令组 / 删除指令组"由设备域处理（转调提升机服务 / 内核结束换层）。
/// </summary>
public interface ILiftTaskLog {
    /// <summary>shk：建组：4 行，都为等待（取车 / 送车命令写给 PLC 成功后执行器才标进行中，重启后据此判断发没发过）；分配取车、送车任务号（1~1000，避开在用的）</summary>
    Task<LiftTaskGroup> CreateAsync(int rmsId, int liftId, int fromLayer, int toLayer, CancellationToken ct = default);
    /// <summary>shk：改一步的状态（note = 故障 / 说明，写进错误信息列）</summary>
    Task MarkAsync(LiftTaskGroup group, LiftStep step, LiftStepState state, string? note = null, CancellationToken ct = default);
    /// <summary>shk：换层结束（已写出车完成 6）：删除整组</summary>
    Task FinishAsync(LiftTaskGroup group, CancellationToken ct = default);
    /// <summary>shk：台账里全部还没结束的换层组，新的在前（重启后执行器按车号认领、接着做）；行不全或参数读不出的组不返回</summary>
    Task<IReadOnlyList<LiftOpenGroup>> LoadOpenAsync(CancellationToken ct = default);
}

/// <summary>
/// shk：车辆网关参数（对应 appsettings 的 Kernel:Gateway 节）。时间参数全部可配（用户确认 D-7）【迁移方案§2.3.11 D-7】
/// </summary>
public sealed class VehicleGatewayOptions {
    /// <summary>shk：发出任务后多久没收到"收到 / 重复"回执就用同一任务号重发（毫秒）</summary>
    public int AckTimeoutMs { get; set; } = 4000;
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
    /// <summary>shk：重启后认领了没做完的换层组、车停在轿厢外，等内核重新算路的最长时间（毫秒）：到时还没有路线就写 6 解锁、结束这组；车在轿厢里不自动结束，只告警</summary>
    public int LiftResumeWaitMs { get; set; } = 60000;
    /// <summary>shk：T6 无进展超时（毫秒）：任务已回执（Accepted）后车不动、不在任务中、也不报完成，超过这么久报故障、任务标结果不明交人工；0 = 不检查</summary>
    public int NoProgressMs { get; set; } = 20000;
}
