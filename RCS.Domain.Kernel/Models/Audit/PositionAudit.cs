using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
// shk：迁自 kernel-demo Scheduling.Contracts/PositionAudit.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Models，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Models;

// yzc: 【章节6.3-Shk-位置事件】§6.3 位置事件契约第二轮（E-9）：排序键、排序基准与位置事件结构化审计。
// yzc: 新旧判定只有一个口径——排序键与该车排序基准比较（§6.3.2 F1）；基准随位置组原子落库（§8.6），重启随位置组恢复。

/// <summary>
/// yzc: 【章节6.3-Shk-位置事件】排序键 / 排序基准：Epoch = 序号会话号（车型声明 HasSeqEpoch 时才有值），Seq = 设备序号，DeviceUtc = 设备时间。
/// yzc: 作为“事件的排序键”时只含车型声明过的字段（F0 规范化后）；作为“车的排序基准”时是已见事件的最大值（序号按会话内、时间单调取大）。
/// yzc: 主维度 = 序号（车型声明 HasMonotonicSequence）否则设备时间；主维度未知时退回设备时间比较（兼容口径清零后）
/// </summary>
public sealed record PositionOrderKey(int? Epoch, long? Seq, DateTime? DeviceUtc) {
    public static readonly PositionOrderKey Empty = new(null, null, null);
    public bool IsEmpty => Epoch == null && Seq == null && DeviceUtc == null;
    public override string ToString() =>
        $"({(Epoch is int e ? $"会话{e}," : "")}{(Seq is long s ? $"序号{s}" : "无序号")},{(DeviceUtc is DateTime t ? t.ToString("HH:mm:ss.fff") : "无时间")})";
}

/// <summary>yzc: 【章节6.3-Shk-位置事件】位置事件的非常规处理结果（正常推进 / 原地不记审计，推进的证据是位置组落库）</summary>
public enum PositionEventOutcome {
    ContractViolation,      // yzc: F0 违约：缺车型声明的排序字段（序号 / 会话号 / 设备时间之主维度）→ 丢弃
    OrderInconsistent,      // yzc: F1 序号证明更新、设备时间却早于基准（设备时钟或序号实现有错）→ 按序号采信，只记违约
    OrderRegressed,         // yzc: F1 排序键 ≤ 基准（序号回退 / 设备时间更旧 / 会话号更小）→ 丢弃
    OrderRegressionStreak,  // yzc: F1 连续回退达附录 A #37 阈值（疑似设备重启未加会话号 / 设备时钟回拨）→ Critical 一次
    EndedRoute,             // yzc: F3 已结束路线的事件 → 丢弃
    Stale,                  // yzc: 定位 = 迟到（只在已走区 / 歧义且不能证明更新）→ 丢弃
    OutOfRange,             // yzc: 作业中 × 窗外 = 越界 → 故障
    Inconsistent,           // yzc: 空闲 / 定位中 × 窗外 = 不自洽 → 维护
    SelfConsistent,         // yzc: 定位中 / 离线 × 原地 / 推进 = 自洽 → 可调度
    MonitorOnly,            // yzc: 故障 / 维护车的有效确认：只进监控（窗外时另发 Warning：人工处置态车辆位置变化）
    CompletedStepAccepted,  // yzc: §6.3.5 已完成步通过校验，推进 c / rc
    CompletedStepRejected,  // yzc: §6.3.5 已完成步不在 (c, g] 或跨格 → 不采信
}

/// <summary>
/// yzc: 【章节6.3-Shk-位置事件】位置事件（及已完成步）处理审计。Key = 事件排序键（规范化后），BasisBefore = 处理前的排序基准；
/// yzc: State = 处理前的车辆对外状态；ConfirmedBefore / ConfirmedAfter = 处理前后当前路线已确认步（无路线 -1）；
/// yzc: Count = 该车同类结果的累计次数（现场按它聚合，不必逐条看）；Detail = 人读说明（不作判定依据）
/// </summary>
public sealed record PositionEventHandled(long Seq, int Tick, DateTime Utc, int RmsId,
    PositionEventOutcome Outcome, int? Cell, string? RouteId, PositionOrderKey Key, PositionOrderKey BasisBefore,
    VehicleState State, int ConfirmedBefore, int ConfirmedAfter, long Count, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);
