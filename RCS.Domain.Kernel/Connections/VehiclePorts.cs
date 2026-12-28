using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Connections;

// 三个端口 + 时钟 + 持久化接口

/// <summary>
/// Kernel → 适配层：下发 Route（覆盖式语义，RouteId 是关联键）
/// 生产契约——本端口的方法在内核单写者循环线程上被调用，实现必须"只入每车发送队列就返回"，不得等待设备 ACK / 回执 / 完成；
/// 车的接收与执行结果一律走 IVehicleEventPort 上报。理由：若在这里等 ACK，而 ACK 帧排在被阻塞的同车上报线程后面，循环与上报互等，全场卡死。
/// 内核另按 KernelConfig.DevicePortTimeoutMs 兜底限时（超时按结果未知处理），并把 ct 传给实现，超时后实现应尽快放弃
/// </summary>
public interface IVehicleCommandPort {
    Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default);
    // 取消带 CancelMode（立即停 / 走完当前段），不支持 InstantStop 的车由适配层降级
    Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default);
    // 完成滞留：要求适配层补报当前路线终态 / 停稳步；默认实现无副作用，不实现的适配层不受影响
    Task RequestStatusReportAsync(int rmsId, CancellationToken ct = default) => Task.CompletedTask;
    // ②′：作废该车全部路线、许可与推送并停车（人工登记位置前）。与 CancelRouteAsync（停在许可末端、回报停稳步）语义不同。
    // 车型声明 AsyncInvalidateAck：返回只代表已发出，结果以 IVehicleEventPort.CommandsInvalidated（同一 requestId）为准；
    // 未声明：返回即确认已作废、抛异常即未确认。默认实现 = 立即取消（兼容旧适配层，适用于作废在本地完成的适配层）
    // offlineByHand = 车不在线、是人登记的位置：车给不了确认，由人担保它不会再动，直接作废
    Task InvalidateCommandsAsync(int rmsId, string requestId, bool offlineByHand, CancellationToken ct = default) => CancelRouteAsync(rmsId, CancelMode.Immediate, ct);
}

/// <summary>
/// 适配层 → Kernel：上报事件。
/// 共六个事件，新增 Online；内核订阅后只把事件投递进单写者队列，
/// 不在适配层线程里改内核状态，订阅者异常也不会抛回适配层。
/// </summary>
public interface IVehicleEventPort {
    event Action<VehiclePositionEvent>? PositionChanged;
    event Action<VehicleTaskProgress>? TaskProgress;
    event Action<VehicleFaulted>? Faulted;
    event Action<VehicleOffline>? Offline;
    event Action<VehicleOnline>? Online;
    event Action<VehicleTelemetry>? Telemetry;
    // ②′：作废全部命令的异步确认（只有声明 AsyncInvalidateAck 的车型需要发）。
    // 默认实现为空访问器：不声明该能力的适配层不必实现，已有实现类不受影响
    event Action<VehicleCommandsInvalidated>? CommandsInvalidated { add { } remove { } }
    // 车空闲证据：成立期间约每秒报一次，内核据此自动解除故障 / 收尾 / 重启待续；默认空访问器，不实现的适配层不受影响
    event Action<VehicleIdleConfirmed>? IdleConfirmed { add { } remove { } }
    // 换层结束（车已离开层间线；写没写出车完成 6 见 VehicleExecutor.Lift）：内核据此释放提升机租约；默认空访问器
    event Action<VehicleLiftReleased>? LiftReleased { add { } remove { } }
    // 人工取消时这条路线还没叫过梯、以后也不叫了：内核可以直接取消它；默认空访问器
    event Action<VehicleLiftNotCalled>? LiftNotCalled { add { } remove { } }
    // 重启后接着换层：请内核从车的实际位置重新算路；默认空访问器
    event Action<VehicleLiftResume>? LiftResume { add { } remove { } }
}

/// <summary>
/// Kernel → 适配层：段许可门控（第三个端口，A）。
/// 按步序请求 [fromStep, toStep]（同一格在 Route 中出现多次时无歧义），不再传格序列；
/// 内核签发前同步落库 GrantedStep，所以是毫秒级而不是微秒级。
/// </summary>
public interface ISegmentPermitPort {
    // 补取消令牌。调用方超时 / 取消只表示它不再等结果，不等于已批许可被撤销——重试时按同一路线号与已许可水位幂等对账
    Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default);

    // 阻塞解除或预放行时内核主动推送，适配层收到可直接下发，无需再问
    event Action<PermitPush>? PermitAvailable;
}

