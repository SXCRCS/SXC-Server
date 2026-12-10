using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
// shk：迁自 kernel-demo Scheduling.Contracts/LivenessAudit.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Models，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Models;

// yzc: 【章节9.4-Shk-死锁与活性】§9 死锁与活性的结构化审计（L8 / L10）：环处置、挂起超时绕行、完成滞留都留一条可回放的结构化记录，不依赖告警文本

/// <summary>yzc: 【章节9.4-Shk-死锁与活性】活性事件种类：环首见 / 环已解除 / 本轮全员失败 / 环升级（首次全员失败，Critical）/ 挂起超时绕行成功 / 绕不开 / 完成滞留告警 / 完成滞留转故障</summary>
public enum LivenessEventKind { CycleDetected, CycleResolved, CycleAttemptFailed, CycleEscalated, HoldTimeoutDetour, HoldTimeoutStuck, FinishLinger, FinishTimeout }

/// <summary>
/// yzc: 【章节9.4-Shk-死锁与活性】活性审计事件。Members = 环成员 / 被挡车 / 滞留车（升序，可为空）；VictimRmsId = 牺牲车 / 绕行车（无则 null）；
/// yzc: Fingerprint = 环指纹（非环事件为 null）；Detail = 说明（含候选不合格原因、阈值与计时起点等）。
/// yzc: 基类要求的 RmsId 取 VictimRmsId，没有则取 Members 第一个，都没有为 0（环事件按 Members 看全貌，不要只看 RmsId）
/// </summary>
public sealed record LivenessEvent(long Seq, int Tick, DateTime Utc, LivenessEventKind Kind,
    IReadOnlyList<int> Members, int? VictimRmsId, string? Fingerprint, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, VictimRmsId ?? (Members.Count > 0 ? Members[0] : 0));
