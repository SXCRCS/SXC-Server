using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Kernel.Runtime;

/// <summary>作业存储端口</summary>
public interface IJobStore
{
    Task AddAsync(JobRecord job);
    IReadOnlyList<JobRecord> All();
    JobRecord? Get(string jobId);
    Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick);
    Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null);
    Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason);
    Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick);
    IReadOnlyDictionary<string, int> PortRemaining();
    Task<IReadOnlyList<OutboxEvent>> DrainOutboxAsync();
    Task AppendOutboxAsync(OutboxEvent e);
    /// <summary>记一次充电的开始（到桩）：起始时间与电量，供充电统计；不落库的实现不记</summary>
    Task ChargeStartedAsync(JobRecord job, double? soc) => Task.CompletedTask;
    /// <summary>记一次充电的正常结束：结束时间与电量</summary>
    Task ChargeEndedAsync(string jobId, double? soc) => Task.CompletedTask;
}

/// <summary>持久化写穿作业存储端口</summary>
public interface IPersistentJobStore : IJobStore
{
    void BindClock(Func<int, DateTime> utcOfTick, Func<DateTime, int> tickOfUtc);
    Task<int> LoadAsync();
    /// <summary>各车上次充到 100% 之后正常充完的次数（从作业表统计，重启不丢）；被任务叫走 / 取消的不计</summary>
    Task<IReadOnlyDictionary<int, int>> LoadChargeCountsAsync();
}
