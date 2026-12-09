namespace Kean.Domain.Kernel.Models;

/// <summary>yzc: 作业记录（可变状态只在存储锁内修改；对外只给不可变拷贝）。</summary>
public sealed class JobRecord
{
    public required string JobId { get; init; }
    public required IntentKind Kind { get; init; }
    public required PoseGoal Pickup { get; init; }
    public required PoseGoal Dropoff { get; init; }
    public int Priority { get; init; }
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

/// <summary>内核作业行领域模型（映射 kernel_job）</summary>
public sealed class KernelJobRowModel
{
    public string SiteId { get; set; } = "";
    public string JobId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    public bool Active { get; set; }
    public int Priority { get; set; }
    public DateTime OrderTimeUtc { get; set; }
    public int PickupLayer { get; set; }
    public int PickupCellIdx { get; set; }
    public string? PickupAxes { get; set; }
    public int DropoffLayer { get; set; }
    public int DropoffCellIdx { get; set; }
    public string? DropoffAxes { get; set; }
    public string RequirementJson { get; set; } = "{}";
    public string? ServicePointKey { get; set; }
    public string? PortKey { get; set; }
    public string? LaneJson { get; set; }
    public string? ChargerCode { get; set; }
    public bool Abortable { get; set; }
    public bool PreconditionsMet { get; set; }
    public DateTime? DeadlineUtc { get; set; }
    public long JobVersion { get; set; }
    public long ClaimVersion { get; set; }
    public int Segment { get; set; }
    public int? ClaimedBy { get; set; }
    public string? RequestId { get; set; }
    public DateTime? StatusSinceUtc { get; set; }
    public DateTime? QueuedSinceUtc { get; set; }
    public DateTime? UnknownSinceUtc { get; set; }
    public DateTime? LostSinceUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

/// <summary>业务事件出箱行领域模型（映射 outbox_msg）</summary>
public sealed class OutboxMsgRowModel
{
    public Guid OutboxId { get; set; }
    public string SiteId { get; set; } = "";
    public string AggregateType { get; set; } = "Job";
    public string AggregateId { get; set; } = "";
    public string EventType { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public long Seq { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public DateTime? NextRetryUtc { get; set; }
    public int RetryCount { get; set; }
    public long Version { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
