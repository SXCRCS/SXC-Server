using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>内核里请求的事实 → 执行器看的请求状态（纯函数）</summary>
public static class RequestProgressRules
{
    /// <summary>请求的结局 → 状态；结束方式不明的按 Ended</summary>
    public static RequestState Of(RequestOutcome outcome) => outcome switch
    {
        RequestOutcome.Completed => RequestState.Completed,
        RequestOutcome.Rejected => RequestState.Rejected,
        RequestOutcome.Cancelled or RequestOutcome.Superseded => RequestState.Cancelled,
        RequestOutcome.Failed or RequestOutcome.Unreachable => RequestState.Failed,
        _ => RequestState.Ended,
    };

    /// <summary>
    /// 账本里还没有结局时按车辆视图判。顺序：完成 → 车上记着的最近结局 → 排在别的请求后面（Queued）→ 仍在做（收尾 / 取消中 → Closing，无路线有排队 → Queued，否则 Accepted）
    /// → 已请求撤销 → 推断（Ended / NotFound）。
    /// 取消以停稳证据为准：撤销后车仍在收尾 / 路线仍在，报 Closing 不报 Cancelled；车先走完（取消未生效）报 Completed（业务裁决）
    /// </summary>
    public static RequestState Classify(VehicleView? v, string requestId, bool cancelRequested)
    {
        if (v?.LastCompletedRequestId == requestId) return RequestState.Completed;
        if (v?.LastEndedRequestId == requestId && v.LastEndedOutcome is RequestOutcome t && v.RequestId != requestId) return Of(t);
        if (v?.NextRequestId == requestId) return RequestState.Queued;   // 还排在车上别的请求后面
        bool holds = v is not null && v.RequestId == requestId;
        bool live = holds && (v!.RouteId is not null || v.PendingGoal is not null || v.ContinuationGoal is not null || v.Closing);
        if (live)
        {
            if (v!.Closing || v.CancelPending || (cancelRequested && v.RouteId is not null)) return RequestState.Closing;
            if (v.RouteId is null && v.PendingGoal is not null) return RequestState.Queued;
            return RequestState.Accepted;
        }
        if (cancelRequested) return RequestState.Cancelled;
        // 内核仍记着该请求却不再推进 → 推断 Ended；查不到 → NotFound（都不是确定终态，执行器再确认一次兜底）
        return holds ? RequestState.Ended : RequestState.NotFound;
    }

    /// <summary>是否为事件确认的确定终态（执行器可当拍收尾，不用再确认，/ T6）</summary>
    public static bool IsConfirmedEnd(RequestState s) => s is RequestState.Failed or RequestState.Rejected or RequestState.Cancelled;
}
