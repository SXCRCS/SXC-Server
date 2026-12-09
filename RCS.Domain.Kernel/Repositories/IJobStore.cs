// shk：迁自 kernel-demo Scheduling.Strategies/Execution/JobStore.cs（第 5-61 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Repositories，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Repositories;

// yzc: 策略规格 §1.3 / §3.6 / §10 —— 业务作业存储（"车被分配了什么作业"的唯一真源）。
//      demo 用进程内实现模拟数据库事务：一把锁 = 一个可串行化事务；所有迁移都是条件更新（WHERE Status/Version/ClaimVersion）。
//      约束：作业 CAS 认领；(SiteId,RmsId) 每车唯一活动认领（唯一索引语义）；服务点/口容量票据；outbox。（派车期巷道作业令牌已按规格 §3.2/§13.3 否决删除，ST-25）
//      正式库实现须保持同一语义（唯一约束 + 条件事务），本类不是生产持久化。

/// <summary>yzc: 作业记录（可变状态只在存储锁内修改；对外只给不可变拷贝）。</summary>
public sealed class JobRecord
{
    public required string JobId { get; init; }
    public required IntentKind Kind { get; init; }
    public required PoseGoal Pickup { get; init; }
    public required PoseGoal Dropoff { get; init; }
    public int Priority { get; init; }
    public DateTime OrderTimeUtc { get; init; }        // yzc: 排序中键：重试/续派/重启都保留，不刷新
    public int? DeadlineTick { get; init; }
    public JobRequirement Requirement { get; init; } = new();
    public string? ServicePointKey { get; init; }
    public string? PortKey { get; init; }
    public JobLaneRef? Lane { get; init; }
    public string? ChargerCode { get; init; }
    public bool Abortable { get; init; }               // yzc: 业务声明可安全中止（死锁级3 AutoCancel 前提，未填默认不可）
    public bool PreconditionsMet { get; set; } = true;

    public JobStatus Status { get; internal set; } = JobStatus.New;
    public long Version { get; internal set; } = 1;    // yzc: 每次状态迁移单调递增
    public long ClaimVersion { get; internal set; }    // yzc: 每次重新认领单调递增，整次认领各段不变
    public int Segment { get; internal set; } = 1;
    public int? ClaimedBy { get; internal set; }
    public string? RequestId { get; internal set; }
    public int? QueuedSinceTick { get; internal set; }
    public int? UnknownSinceTick { get; internal set; }
    public int? LostSinceTick { get; internal set; }   // yzc: 已下发的请求在内核侧查不到 / 已结束未完成的起始拍（对账超时后收尾）
    public int StatusSinceTick { get; internal set; }

    public JobRecord Clone() => (JobRecord)MemberwiseClone();

    /// <summary>
    /// shk：按库里的状态重建作业记录（仓储专用）：以 definition 的定义字段为底，覆盖状态类字段（它们对外只读，只能经此入口或作业库迁移修改）。
    /// shk：作用逻辑：数据库作业库启动加载、写库失败回滚内存都要还原完整状态；不开放各字段的公开 setter，避免绕过作业库的锁与版本【迁移方案§2.3.12 E-2】
    /// </summary>
    public static JobRecord Rehydrate(JobRecord definition, JobStatus status, long version, long claimVersion, int segment, int? claimedBy,
                                      string? requestId, int statusSinceTick, int? queuedSinceTick, int? unknownSinceTick, int? lostSinceTick) {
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


public interface IJobStore
{
    void Add(JobRecord job);
    IReadOnlyList<JobRecord> All();
    JobRecord? Get(string jobId);
    ClaimResult TryClaim(string jobId, long expectedVersion, int rmsId, int nowTick);
    bool Transition(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null);
    bool ReleaseToPool(string jobId, long claimVersion, int nowTick, string reason);
    bool Complete(string jobId, long claimVersion, int nowTick);
    IReadOnlyDictionary<string, int> PortRemaining();
    IReadOnlyList<OutboxEvent> DrainOutbox();
    /// <summary>yzc: 【章节12-Shk-策略模块】追加业务事件（如 JobAbortedByDeadlock，规格 §6.4），与状态迁移同属作业存储 outbox。</summary>
    void AppendOutbox(OutboxEvent e);
}

/// <summary>
/// shk：落库的作业库（数据库实现 KernelJobRepository）：启动组装时先绑定拍号 ↔ UTC 换算（内核拍号原点每次启动重置，库里计时只能存 UTC），
/// shk：再从库加载未结束作业与未消费出箱；之后按 IJobStore 使用【迁移方案§2.3.12 E-2】
/// </summary>
public interface IPersistentJobStore : IJobStore
{
    /// <summary>shk：绑定拍号换算（取自内核 SiteRuntime.UtcOfTick / TickOfUtc）</summary>
    void BindClock(Func<int, DateTime> utcOfTick, Func<DateTime, int> tickOfUtc);

    /// <summary>shk：从库加载未结束作业（New 及活动认领）与未消费的出箱事件，替换内存镜像；返回加载的作业数</summary>
    int Load();
}

