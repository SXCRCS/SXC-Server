using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
// shk：迁自 kernel-demo Scheduling.Contracts/Ports.cs（第 3-52 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Connections，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Connections;

// yzc: v0.7 三个端口 + 时钟 + 持久化接口（方案 §2.4、§14.2，修复方案 T1/T11/T12）

/// <summary>
/// Kernel → 适配层：下发 Route（覆盖式语义，RouteId 是关联键）
/// shk：生产契约——本端口的方法在内核单写者循环线程上被调用，实现必须"只入每车发送队列就返回"，不得等待设备 ACK / 回执 / 完成；
/// shk：车的接收与执行结果一律走 IVehicleEventPort 上报。理由：若在这里等 ACK，而 ACK 帧排在被阻塞的同车上报线程后面，循环与上报互等，全场卡死。
/// shk：内核另按 KernelConfig.DevicePortTimeoutMs 兜底限时（超时按结果未知处理），并把 ct 传给实现，超时后实现应尽快放弃【迁移方案§5-C-1 / §3.3.3】
/// </summary>
public interface IVehicleCommandPort {
    Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default);
    // yzc: v0.7 取消带 CancelMode（立即停 / 走完当前段），不支持 InstantStop 的车由适配层降级
    Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default);
    // yzc: 【章节9.4-Shk-死锁与活性】完成滞留（L5）：要求适配层补报当前路线终态 / 停稳步；默认实现无副作用，不实现的适配层不受影响
    Task RequestStatusReportAsync(int rmsId, CancellationToken ct = default) => Task.CompletedTask;
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 §8.13 ②′：作废该车全部路线、许可与推送并停车（人工登记位置前）。与 CancelRouteAsync（停在许可末端、回报停稳步）语义不同。
    // yzc: 车型声明 AsyncInvalidateAck：返回只代表已发出，结果以 IVehicleEventPort.CommandsInvalidated（同一 requestId）为准；
    // yzc: 未声明：返回即确认已作废、抛异常即未确认。默认实现 = 立即取消（兼容旧适配层，适用于作废在本地完成的适配层）
    Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) => CancelRouteAsync(rmsId, CancelMode.Immediate, ct);
}

/// <summary>
/// 适配层 → Kernel：上报事件。
/// yzc: v0.7 共六个事件，新增 Online；内核订阅后只把事件投递进单写者队列（方案 §13），
/// yzc: 不在适配层线程里改内核状态，订阅者异常也不会抛回适配层。
/// </summary>
public interface IVehicleEventPort {
    event Action<VehiclePositionEvent>? PositionChanged;
    event Action<VehicleTaskProgress>? TaskProgress;
    event Action<VehicleFaulted>? Faulted;
    event Action<VehicleOffline>? Offline;
    event Action<VehicleOnline>? Online;
    event Action<VehicleTelemetry>? Telemetry;
    // yzc: 【章节8.3-Shk-车辆状态机】E-10 §8.13 ②′：作废全部命令的异步确认（只有声明 AsyncInvalidateAck 的车型需要发）。
    // yzc: 默认实现为空访问器：不声明该能力的适配层不必实现，已有实现类不受影响
    event Action<VehicleCommandsInvalidated>? CommandsInvalidated { add { } remove { } }
    // 车空闲证据：成立期间约每秒报一次，内核据此自动解除故障 / 收尾 / 重启待续；默认空访问器，不实现的适配层不受影响
    event Action<VehicleIdleConfirmed>? IdleConfirmed { add { } remove { } }
    // shk：换层结束（已写出车完成 6、车已离开层间线）：内核据此释放提升机租约；默认空访问器
    event Action<VehicleLiftReleased>? LiftReleased { add { } remove { } }
    // shk：重启后接着换层：请内核从车的实际位置重新算路；默认空访问器
    event Action<VehicleLiftResume>? LiftResume { add { } remove { } }
}

/// <summary>
/// Kernel → 适配层：段许可门控（第三个端口，方案 §8.7A）。
/// yzc: v0.7 按步序请求 [fromStep, toStep]（同一格在 Route 中出现多次时无歧义），不再传格序列；
/// yzc: 内核签发前同步落库 GrantedStep，所以是毫秒级而不是微秒级。
/// </summary>
public interface ISegmentPermitPort {
    // yzc: 编排层 #5：补取消令牌。调用方超时 / 取消只表示它不再等结果，不等于已批许可被撤销——重试时按同一路线号与已许可水位幂等对账
    Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default);

    // yzc: 阻塞解除或预放行时内核主动推送，适配层收到可直接下发，无需再问
    event Action<PermitPush>? PermitAvailable;
}

