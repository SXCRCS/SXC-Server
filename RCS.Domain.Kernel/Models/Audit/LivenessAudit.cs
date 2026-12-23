using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
// shk：迁自 kernel-demo Scheduling.Contracts/LivenessAudit.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Models，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Models;

/// <summary>堵车和完成滞留事件：互相堵成一圈 / 执行了一个办法 / 都让不开，交给派车层 / 完成滞留要终态 / 完成滞留转故障</summary>
public enum LivenessEventKind { JamDetected, JamResolved, JamUnsolved, FinishLinger, FinishTimeout }

/// <summary>堵车和完成滞留的审计。Members = 堵着的车 / 滞留的车；VictimRmsId = 执行办法的车（没有为 null）；基类要求的 RmsId 取 VictimRmsId，没有则取 Members 第一个</summary>
public sealed record LivenessEvent(long Seq, int Tick, DateTime Utc, LivenessEventKind Kind,
    IReadOnlyList<int> Members, int? VictimRmsId, string Detail)
    : KernelAuditEvent(Seq, Tick, Utc, VictimRmsId ?? (Members.Count > 0 ? Members[0] : 0));
