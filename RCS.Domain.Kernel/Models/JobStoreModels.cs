using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies;
namespace Kean.Domain.Kernel.Models;

/// <summary>yzc: 作业记录（可变状态只在存储锁内修改；对外只给不可变拷贝）。</summary>
public sealed class JobRecord
{
    public required string JobId { get; init; }
    public required IntentKind Kind { get; init; }
    public required PoseGoal Pickup { get; init; }
    public required PoseGoal Dropoff { get; set; }   // 人工可以改终点
    public int Priority { get; set; }   // 未认领时业务可以改
    public DateTime OrderTimeUtc { get; init; }
    public int? DeadlineTick { get; init; }
    public JobRequirement Requirement { get; init; } = new();
    public string? ServicePointKey { get; init; }
    public string? PortKey { get; init; }
    public JobLaneRef? Lane { get; init; }
    public string? ChargerCode { get; init; }
    public bool Abortable { get; init; }
    public bool PreconditionsMet { get; set; } = true;

    public JobStatus Status { get; internal set; } = JobStatus.New;
    public long Version { get; internal set; } = 1;
    public long ClaimVersion { get; internal set; }
    public int Segment { get; internal set; } = 1;
    public int? ClaimedBy { get; internal set; }
    public string? RequestId { get; internal set; }
    public int? QueuedSinceTick { get; internal set; }
    public int? UnknownSinceTick { get; internal set; }
    public int? LostSinceTick { get; internal set; }
    public int StatusSinceTick { get; internal set; }

    public JobRecord Clone() => (JobRecord)MemberwiseClone();

    public static JobRecord Rehydrate(JobRecord definition, JobStatus status, long version, long claimVersion, int segment, int? claimedBy,
                                      string? requestId, int statusSinceTick, int? queuedSinceTick, int? unknownSinceTick, int? lostSinceTick)
    {
        var j = definition.Clone();
        j.Status = status;
        j.Version = version;
        j.ClaimVersion = claimVersion;
        j.Segment = segment;
        j.ClaimedBy = claimedBy;
        j.RequestId = requestId;
        j.StatusSinceTick = statusSinceTick;
        j.QueuedSinceTick = queuedSinceTick;
        j.UnknownSinceTick = unknownSinceTick;
        j.LostSinceTick = lostSinceTick;
        return j;
    }
}

public sealed record ClaimResult(bool Success, string Reason, long NewVersion = 0, long ClaimVersion = 0, string? RequestId = null);

public sealed record OutboxEvent(string Kind, string JobId, long ClaimVersion, int? RmsId, string? RequestId, string Detail);

