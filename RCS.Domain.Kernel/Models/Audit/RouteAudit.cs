using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

// 路线状态的结构化审计 = 对外的"指令进度事件"：
// 路线状态的每一次变化（经唯一迁移入口）都发一条 RouteStateChanged；作业存储据它回写指令 / 作业状态（映射表见），
// 业务不再靠快照轮询 + LastCompletedRequestId 推断。表外迁移不执行，只发 RouteStateRejected（实现缺陷的证据）。

/// <summary>
/// 路线状态变化。From = 变化前状态（新路线初始化为 null）；To = 变化后状态；
/// Intent = 收尾中的收尾意图（失败 / 拒绝 / 已取消）；CancelPending = 变化后是否处于已请求取消；
/// Requeued = 终态后是否已从停稳 / 当前位置自动重新排队到原终点（作业仍在执行）；StopStep = 引起终态的停稳步（若有）；
/// RequestId / Purpose / CommitVersion = 路线所属请求、用途、提交版本（业务按请求号 + 提交版本幂等回写）
/// </summary>
public sealed record RouteStateChanged(long Seq, int Tick, DateTime Utc, int RmsId,
    string RouteId, string? RequestId, RoutePurpose Purpose, long CommitVersion,
    RouteStatus? From, RouteStatus To, RouteStateCause Cause, RouteStatus? Intent, bool CancelPending,
    bool Requeued, int? StopStep, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);

/// <summary>表外路线状态迁移被拒（状态与占用都不变）：From / To / Cause = 请求的迁移</summary>
public sealed record RouteStateRejected(long Seq, int Tick, DateTime Utc, int RmsId,
    string RouteId, RouteStatus From, RouteStatus To, RouteStateCause Cause, string Reason)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);


/// <summary>
/// 业务请求的结局（请求生命周期唯一出口 EndRequest 的取值）。
/// Completed = 在原目标完成；Failed / Rejected / Cancelled = 承载它的路线以该终态结束且内核不再续上（未重排、无续程）；
/// Unreachable = 车型静态图可证不可达（排队 / 续程放弃）；Superseded = 被同车新请求覆盖（新提交顶掉旧排队 / 旧路线）；
/// Dropped = 请求离开全部执行槽却没有任何写入点声明结局——实现缺陷（同时发 Critical 告警），消费方按推断处理
/// </summary>
public enum RequestOutcome { Completed, Failed, Rejected, Cancelled, Unreachable, Superseded, Dropped }

/// <summary>
/// 业务请求结束（的 RequestFinished 并入，Outcome = Completed）。请求离开全部执行槽
/// （活跃路线 / 排队 / 退让续程）时由唯一出口 EndRequest 发出，每个请求只发一次；同一次内核操作里先离开又回到槽里（如失败后自动重排）不算结束。
/// 出口在每次内核操作收尾统一发出：承载它的路线事件（RouteStateChanged）在前、请求结束在后，消费方按序折叠。
/// RouteId = 结束时所在路线（续程 / 排队里结束为 null）；Detail = 结局说明（声明方给出）
/// </summary>
public sealed record RequestEnded(long Seq, int Tick, DateTime Utc, int RmsId, string RequestId, RequestOutcome Outcome, string? RouteId, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, RmsId);
