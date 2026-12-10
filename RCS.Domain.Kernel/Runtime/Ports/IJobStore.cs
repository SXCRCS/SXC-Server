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
    void Add(JobRecord job);
    IReadOnlyList<JobRecord> All();
    JobRecord? Get(string jobId);
    ClaimResult TryClaim(string jobId, long expectedVersion, int rmsId, int nowTick);
    bool Transition(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null);
    bool ReleaseToPool(string jobId, long claimVersion, int nowTick, string reason);
    bool Complete(string jobId, long claimVersion, int nowTick);
    IReadOnlyDictionary<string, int> PortRemaining();
    IReadOnlyList<OutboxEvent> DrainOutbox();
    void AppendOutbox(OutboxEvent e);
}

/// <summary>持久化写穿作业存储端口</summary>
public interface IPersistentJobStore : IJobStore
{
    void BindClock(Func<int, DateTime> utcOfTick, Func<DateTime, int> tickOfUtc);
    int Load();
}
