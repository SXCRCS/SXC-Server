using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

// 内核结构化审计事件（占用收回、换路线、路线状态迁移、收尾滞留）。占用只在四种证据下缩小，每一次换路线、每一条停稳证据的采信 / 不采信、
// 每一次收尾滞留告警 / 转故障都留一条可回放的结构化记录（不依赖告警文本），业务 / 执行器 / 验收按字段读取。

/// <summary>审计事件基类：Seq = 内核内单调序号（全场地），Tick / Utc = 发生时刻，RmsId = 车号</summary>
public abstract record KernelAuditEvent(long Seq, int Tick, DateTime Utc, int RmsId);

/// <summary>
/// 覆盖式重发（换路线）成功落库后发出：
/// RequestId 沿用同一请求号（重规划 / 临时退让 / 续程不换号）；OldConfirmedStep / OldGrantedStep = 替换瞬间旧路线水位；
/// ResidualKept = 旧路线已许可未走完的部分是否转成了残余占用（"除此之外一切都不缩小"表：覆盖式重发不缩小）；
/// EtaInvalidated = 终点或计划到达拍变了，业务按请求号 / 提交版本重新跟踪，不得把旧路线的 Completed 当新路线完成
/// </summary>
public sealed record RouteReplaced(long Seq, int Tick, DateTime Utc, int RmsId,
    string? RequestId, string OldRouteId, string NewRouteId, long CommitVersion, bool EtaInvalidated,
    RoutePurpose NewPurpose, int OldConfirmedStep, int OldGrantedStep, bool ResidualKept, string Label)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);

/// <summary>一条停稳证据（失败 / 拒绝 / 取消进度上的停稳步）被内核如何处理</summary>
public enum StopEvidenceOutcome {
    Legalized,      // 采信：车实际停下的位置合法化为“停步”，占用收缩到该步，路线结束（收回规则②）
    NotTrusted,     // 不采信（有附加冻结格 / 残余未走完 / 未带停稳步）：占用不变，转收尾中，等证据或人工登记
    OutOfRange,     // 停稳步越出 [已确认, 已许可]：不钳位，转故障，占用不变
    Stale,          // 迟到：车已在新路线上确认前进，旧路线的停稳步不再有意义，丢弃（只记审计）
}

/// <summary>
/// 停稳证据处理记录。StopRouteId = 证据所属路线（当前 / 残余 / 已被替换的旧路线）；
/// StopCell = 停稳步对应的格（无停稳步 / 越界为 null）；EndedRouteId = 因此直接结束的当前路线；
/// OccupiedBefore / OccupiedAfter = 处理前后的执行期占用（验收据此核对“只缩不增、缩到停稳位置”）；Requeued = 是否从停稳位姿重新排队到原终点
/// </summary>
public sealed record StopEvidenceHandled(long Seq, int Tick, DateTime Utc, int RmsId,
    string StopRouteId, KernelTaskStatus Status, int? StopStep, int? StopCell, StopEvidenceOutcome Outcome,
    string? EndedRouteId, IReadOnlyList<int> OccupiedBefore, IReadOnlyList<int> OccupiedAfter, bool Requeued, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);

/// <summary>
/// 收尾滞留：收尾中一直没有停稳证据也不动。
/// Faulted = false：超过 ClosingStallTicks，告警并要求适配层补报停稳步（内核发一次取消要证据）；
/// Faulted = true：再超 ClosingFaultTicks，车转故障、占用冻结，只能人工登记位置
/// </summary>
public sealed record ClosingStalled(long Seq, int Tick, DateTime Utc, int RmsId,
    string RouteId, int ClosingSinceTick, IReadOnlyList<int> Occupied, bool Faulted, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);

/// <summary>
/// 落库写失败：What = 写的是什么（位置组 / 附加冻结格 / 结束路线…），Sync = 同步写还是异步写，
/// Error = 异常信息，Action = 内核的处置（同步写失败进 PersistFault 冻结按拍对账；异步写失败同步补写）
/// </summary>
public sealed record PersistWriteFailed(long Seq, int Tick, DateTime Utc, int RmsId,
    string What, bool Sync, string Error, string Action)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);

/// <summary>
/// 车辆状态迁移审计：生命周期或在线性的每一次变化（经唯一迁移入口）都发一条。
/// From / To 是对外投影状态；FromLife / ToLife 是生命周期维；Online 为迁移后的在线性
/// </summary>
public sealed record VehicleStateChanged(long Seq, int Tick, DateTime Utc, int RmsId,
    VehicleState From, VehicleState To, VehicleLife FromLife, VehicleLife ToLife, bool Online,
    VehicleStateCause Cause, string Detail,
    string? Operator = null)   // 人工迁移的操作人（追责）
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);

/// <summary>车辆状态相关请求被拒（状态与占用都不变）的类别</summary>
public enum StateRejectKind {
    IllegalTransition,     // 表外迁移（实现缺陷：拒绝 + 告警 + 审计，不抛异常打断单写者循环）
    ManualPrecondition,    // 人工操作前置条件不满足（非故障 / 维护车退出、带附加冻结格退出、登记格不合法 / 被占 / 已隔离、已有待确认登记）
    InvalidateNotConfirmed // 人工登记的"作废全部命令"得不到确认（调用抛错、确认失败、确认超时）
}

/// <summary>
/// 车辆状态请求被拒审计（非法迁移、/人工前置条件）。
/// ToLife = 请求的目标生命周期（人工登记 / 退出为定位中）；Operator = 人工操作人（自动迁移为空）
/// </summary>
public sealed record VehicleStateRejected(long Seq, int Tick, DateTime Utc, int RmsId,
    VehicleLife FromLife, VehicleLife ToLife, VehicleStateCause Cause, StateRejectKind Kind, string Reason, string? Operator = null)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);
