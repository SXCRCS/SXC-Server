using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;

namespace Kean.Domain.Kernel.TaskFlow;

// 任务流是按请求/作业组织的只读投影，不是新的调度状态机。
public sealed record FlowStep(string Id, string Title, string State, DateTime? BeganAtUtc,
    DateTime? FinishedAtUtc, string? Reason, string Evidence);
public sealed record FlowEvent(DateTime AtUtc, string Type, string Message);
public sealed record GoalEstimate(int? Seconds, string Reason, string? Target);
public sealed record RecoveryOption(bool Allowed, string? Action, string Reason, string? Revision)
{
    public static RecoveryOption Deny(string reason) => new(false, null, reason, null);
}
public sealed record TaskFlowItem(string FlowId, string Scope, string Kind, string? JobId, string Status,
    int? AssignedVehicle, string? Source, string? Destination, string? CurrentCell, string? RouteId,
    int? ConfirmedStep, int? GrantedStep, int? LastStep, DateTime? UpdatedAtUtc, FlowStep[] Steps,
    KernelFloorBlock? Blocker, GoalEstimate Eta, FlowEvent[] Events, RecoveryOption Recovery,
    string? RequestId, string? ClaimVersion);
public sealed record FlowPage(string Mode, DateTime GeneratedAtUtc, IReadOnlyList<TaskFlowItem> Items);

// 仓库不暴露出箱写口，也不反序列化业务参数、恢复作业或确认消息。
public sealed record JobFact(long Seq, string Type, DateTime Utc, long Claim, int? Vehicle);
public sealed record MoveFact(string RequestId, int Vehicle, int Segment, string? RouteId,
    string State, string? Outcome, DateTime SubmittedUtc, DateTime UpdatedUtc);
public sealed record JobHistory(string Id, string Kind, string Status, int? Vehicle, long Claim,
    string? RequestId, string? Source, string? Destination, DateTime CreatedUtc,
    DateTime UpdatedUtc, DateTime? StatusUtc, JobFact[] Events, MoveFact[] Moves);
public interface IFlowHistory
{
    Task<IReadOnlyList<JobHistory>> ReadAsync(string site, int limit, CancellationToken stop);
}


internal sealed record ManualRow(MoveRequestRecord Move, RecoveryOption Recovery, string? WaitReason);
internal sealed record ManualSnapshot(SiteSnapshot Site, ManualRow[] Rows, double TickMs);
