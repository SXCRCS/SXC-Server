using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Rules/RequestProgressRules.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Rules，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>yzc: 【章节12-Shk-策略模块】E-12 §12.5 请求进度阶段：在途 / 收尾中 / 已结束（未完成，带结束方式）/ 已完成（吸收态）</summary>
public enum RequestPhase { Active, Closing, Ended, Completed }

/// <summary>
/// yzc: 【章节12-Shk-策略模块】请求进度记录（由内核审计事件折叠而来，存网关日志的进度写组 W3）。
/// yzc: CommitVersion = 最近一条采信事件所属路线的提交版本（单调，旧路线迟到事件不回退）；LastSeq 只作诊断；
/// yzc: EndStatus / EndCause = 已结束时路线的终态与原因（失败 / 拒绝 / 已取消）；Requeued = 最近一次路线终态后内核是否已自动重排
/// </summary>
public sealed record RequestProgress(string RequestId, string? RouteId, long CommitVersion, long LastSeq, RequestPhase Phase,
    RouteStatus? EndStatus, RouteStateCause? EndCause, bool Requeued, bool CancelPending, RouteStatus? Intent, string Detail,
    RequestOutcome? Outcome = null);   // yzc: 【章节12-Shk-策略模块】E-13：内核 RequestEnded 给出的结局（非空 = 权威终态，吸收）

/// <summary>yzc: 【章节12-Shk-策略模块】事件游标：最后已消费事件的序号 + 拍 + UTC（拍与 UTC 用来识别内核重启后序号从头计）</summary>
public readonly record struct FeedCursor(long Seq, int Tick, DateTime Utc)
{
    public static FeedCursor Start => new(0, 0, default);
    public static FeedCursor Of(KernelAuditEvent e) => new(e.Seq, e.Tick, e.Utc);
}

/// <summary>yzc: 【章节12-Shk-策略模块】事件流检查：Ok = 连续；Gap = 环形缓冲已覆盖游标之后的事件（丢了一段）；Reset = 内核重启，序号从头计</summary>
public enum FeedCheck { Ok, Gap, Reset }

/// <summary>
/// yzc: 【章节12-Shk-策略模块】E-12 §12.5 请求进度规则（纯函数，单一真源）：进度"事件为主、快照为辅"。
/// yzc: · 事件给"怎么结束的"：RouteStateChanged（§10.6）给出路线的收尾中 / 失败 / 拒绝 / 已取消与原因；RequestEnded（E-13，内核请求生命周期唯一出口）给出请求的权威结局（完成 / 失败 / 拒绝 / 已取消 / 不可达 / 被覆盖）；
/// yzc: · 快照给"是否还活着"：车视图里该请求仍有路线 / 排队 / 续程 / 收尾，就仍在途——终态事件之后内核还可能续上（重排、续程），以活性为准；
/// yzc: · 没有事件（缺口 / 重启 / 旧数据）时退回原快照推断（Ended / NotFound），由执行器按对账期限兜底。
/// yzc: 策略不复刻内核 §10 状态机，只按 §10.6 映射表折叠内核发出的事实。
/// </summary>
public static class RequestProgressRules
{
    /// <summary>
    /// yzc: 折叠一条内核审计事件（与本请求无关的返回 prev）。性质：同一事件重复折叠结果不变（至少一次送达可重放）；
    /// yzc: 提交版本单调——旧路线（被覆盖 / 已替换）的迟到事件不回退进度；RequestEnded 为吸收态；
    /// yzc: 被覆盖（Superseded）、临时退让路线结束、已自动重排都不算请求结束（新路线 / 续程继承请求号，§10.6）
    /// </summary>
    public static RequestProgress? Fold(RequestProgress? prev, string requestId, KernelAuditEvent e)
    {
        switch (e)
        {
            // yzc: 【章节12-Shk-策略模块】E-13：内核请求生命周期唯一出口发的 RequestEnded 是权威终态（E-12 的 RequestFinished 并入，结局 = Completed），吸收态
            case RequestEnded f when f.RequestId == requestId:
            {
                if (prev?.Outcome is not null) return prev;
                var (phase, status) = f.Outcome switch
                {
                    RequestOutcome.Completed => (RequestPhase.Completed, (RouteStatus?)null),
                    RequestOutcome.Rejected => (RequestPhase.Ended, RouteStatus.Rejected),
                    RequestOutcome.Cancelled or RequestOutcome.Superseded => (RequestPhase.Ended, RouteStatus.Cancelled),
                    RequestOutcome.Failed or RequestOutcome.Unreachable => (RequestPhase.Ended, RouteStatus.Failed),
                    _ => (RequestPhase.Ended, (RouteStatus?)null),   // yzc: Dropped（内核实现缺陷）：结束方式不明，按推断（Ended）兜底
                };
                return new RequestProgress(requestId, f.RouteId ?? prev?.RouteId, prev?.CommitVersion ?? 0, f.Seq, phase,
                    status, prev?.EndCause, false, false, null, $"请求结束 {f.Outcome}：{f.Detail}", f.Outcome);
            }

            case RouteStateChanged r when r.RequestId == requestId:
            {
                if (prev?.Outcome is not null) return prev;                                // yzc: 请求已由内核出口结束（吸收），之后的路线事件只是同一事实
                if (prev is not null && r.CommitVersion < prev.CommitVersion) return prev; // yzc: 旧路线迟到事件，不回退
                if (prev is { Phase: RequestPhase.Ended } && r.CommitVersion == prev.CommitVersion) return prev;   // yzc: 同一路线已结束，终态吸收
                RequestPhase phase;
                RouteStatus? endStatus = null;
                RouteStateCause? endCause = null;
                switch (r.To)
                {
                    case RouteStatus.Closing:
                        phase = RequestPhase.Closing;
                        break;
                    case RouteStatus.Failed or RouteStatus.Rejected or RouteStatus.Cancelled
                        when r.Cause != RouteStateCause.Superseded && !r.Requeued && r.Purpose != RoutePurpose.TemporaryEvasion:
                        phase = RequestPhase.Ended;
                        endStatus = r.To;
                        endCause = r.Cause;
                        break;
                    default:
                        // yzc: 已规划 / 已下发 / 执行中；路线完成（请求结束只认 RequestEnded，临时退让完成后续程）；被覆盖 / 已重排 / 退让失败
                        phase = RequestPhase.Active;
                        break;
                }
                return new RequestProgress(requestId, r.RouteId, Math.Max(r.CommitVersion, prev?.CommitVersion ?? 0), r.Seq, phase,
                    endStatus, endCause, r.Requeued, r.CancelPending, r.Intent, $"{r.From}→{r.To}（{r.Cause}）{r.Detail}");
            }
            default:
                return prev;
        }
    }

    /// <summary>
    /// yzc: 分类（对外 RequestState）。顺序：完成（事件或快照 LastCompletedRequestId）→ 仍活着（按车视图：收尾 / 取消中 → Closing，
    /// yzc: 无路线有排队 → Queued，否则 Accepted）→ 已请求撤销 → Cancelled → 事件给出的结束方式 → 快照推断（Ended / NotFound）。
    /// yzc: 取消以停稳证据为准：撤销后车仍在收尾 / 路线仍在，报 Closing 不报 Cancelled；车先走完（取消未生效）报 Completed（§10.6，业务裁决）
    /// </summary>
    public static RequestState Classify(RequestProgress? p, VehicleView? v, string requestId, bool cancelRequested)
    {
        if (p?.Phase == RequestPhase.Completed || v?.LastCompletedRequestId == requestId) return RequestState.Completed;
        // yzc: 【章节12-Shk-策略模块】E-13：内核已按唯一出口结束该请求（RequestEnded）→ 权威终态，不再看快照活性；Dropped（内核实现缺陷）结束方式不明 → 推断 Ended
        if (p?.Outcome is RequestOutcome o)
            return o switch
            {
                RequestOutcome.Rejected => RequestState.Rejected,
                RequestOutcome.Cancelled or RequestOutcome.Superseded => RequestState.Cancelled,
                RequestOutcome.Failed or RequestOutcome.Unreachable => RequestState.Failed,
                _ => RequestState.Ended,
            };
        // yzc: 内核墓碑：快照里最近已结束的就是本请求（事件缺口时也能拿到权威结局）
        if (v?.LastEndedRequestId == requestId && v.LastEndedOutcome is RequestOutcome t && v.RequestId != requestId)
            return t switch
            {
                RequestOutcome.Completed => RequestState.Completed,
                RequestOutcome.Rejected => RequestState.Rejected,
                RequestOutcome.Cancelled or RequestOutcome.Superseded => RequestState.Cancelled,
                RequestOutcome.Failed or RequestOutcome.Unreachable => RequestState.Failed,
                _ => RequestState.Ended,
            };
        bool holds = v is not null && v.RequestId == requestId;
        bool live = holds && (v!.RouteId is not null || v.PendingGoal is not null || v.ContinuationGoal is not null || v.Closing);
        if (live)
        {
            if (v!.Closing || v.CancelPending || (cancelRequested && v.RouteId is not null)) return RequestState.Closing;
            if (v.RouteId is null && v.PendingGoal is not null) return RequestState.Queued;
            return RequestState.Accepted;
        }
        if (cancelRequested) return RequestState.Cancelled;
        if (p?.Phase == RequestPhase.Ended)
            return p.EndStatus switch
            {
                RouteStatus.Rejected => RequestState.Rejected,
                RouteStatus.Cancelled => RequestState.Cancelled,
                _ => RequestState.Failed,
            };
        // yzc: 没有终态事件：内核仍记着该请求却不再推进 → 推断 Ended；查不到 → NotFound（都不是确定终态，执行器按对账期限兜底）
        return holds ? RequestState.Ended : RequestState.NotFound;
    }

    /// <summary>yzc: 是否为事件确认的确定终态（执行器可当拍收尾，不等对账期限，§12.5 / T6）</summary>
    public static bool IsConfirmedEnd(RequestState s) => s is RequestState.Failed or RequestState.Rejected or RequestState.Cancelled;
}

/// <summary>
/// yzc: 【章节12-Shk-策略模块】E-12 §12.5 内核审计事件流的增量消费（纯函数）：网关（指令进度）与死锁监督（活性事件）共用。
/// yzc: 内核审计是内存环形缓冲（最近 1000 条，序号进程内递增，重启从头计），消费方按游标读，必须能识别缺口与重启
/// </summary>
public static class AuditFeed
{
    /// <summary>
    /// yzc: 事件流检查（审计按序号递增）：游标为起点或缓冲为空 → Ok；缓冲最大序号小于游标，或游标处事件的拍 / UTC 对不上 → Reset（内核重启序号从头计）；
    /// yzc: 缓冲最小序号 > 游标 + 1 → Gap（环形缓冲已覆盖，丢了一段，降级为快照推断并告警）
    /// </summary>
    public static FeedCheck Check(FeedCursor cur, IReadOnlyList<KernelAuditEvent> audit)
    {
        if (cur.Seq == 0 || audit.Count == 0) return FeedCheck.Ok;
        if (audit[^1].Seq < cur.Seq) return FeedCheck.Reset;
        if (audit[0].Seq > cur.Seq + 1) return FeedCheck.Gap;
        foreach (var e in audit)
        {
            if (e.Seq < cur.Seq) continue;
            if (e.Seq == cur.Seq && (e.Tick != cur.Tick || e.Utc != cur.Utc)) return FeedCheck.Reset;
            break;
        }
        return FeedCheck.Ok;
    }

    /// <summary>yzc: 本次应消费的事件：Reset 从头，其余取游标之后</summary>
    public static IEnumerable<KernelAuditEvent> Pending(FeedCursor cur, IReadOnlyList<KernelAuditEvent> audit, FeedCheck check) =>
        check == FeedCheck.Reset ? audit : audit.Where(e => e.Seq > cur.Seq);

    /// <summary>yzc: 一次增量读取：检查 + 待消费事件 + 新游标（无新事件时游标不变）</summary>
    public static (FeedCheck Check, IReadOnlyList<KernelAuditEvent> Events, FeedCursor Next) Read(FeedCursor cur, IReadOnlyList<KernelAuditEvent>? audit)
    {
        audit ??= Array.Empty<KernelAuditEvent>();
        var check = Check(cur, audit);
        var events = Pending(cur, audit, check).ToList();
        return (check, events, events.Count > 0 ? FeedCursor.Of(events[^1]) : cur);
    }
}
