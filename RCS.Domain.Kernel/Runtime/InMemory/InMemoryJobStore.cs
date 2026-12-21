using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 仿真与测试用内存作业库（纯内存包装 JobStateMachine，生产代码改用 PersistentJobStore + JobRules）。
/// </summary>
public sealed class InMemoryJobStore(string siteId, IReadOnlyDictionary<string, int>? portCapacity = null) : IJobStore
{
    private readonly object _tx = new();
    private readonly JobStateMachine _machine = new(siteId, portCapacity);

    public string SiteId => _machine.SiteId;

    public static bool IsActive(JobStatus s) => JobRules.IsActive(s);

    public static string RequestIdOf(string siteId, string jobId, int segment, long claimVersion) =>
        JobRules.RequestIdOf(siteId, jobId, segment, claimVersion);

    public Task AddAsync(JobRecord job)
    {
        lock (_tx) { _machine.Add(job); _machine.PublishSnapshot(); }
        return Task.CompletedTask;
    }

    public IReadOnlyList<JobRecord> All() => _machine.AllSnapshot();

    public JobRecord? Get(string jobId) => _machine.GetSnapshot(jobId);

    public void Restore(JobRecord job)
    {
        lock (_tx) { _machine.Restore(job); _machine.PublishSnapshot(); }
    }

    public bool Remove(string jobId)
    {
        lock (_tx) { bool ok = _machine.Remove(jobId); _machine.PublishSnapshot(); return ok; }
    }

    public Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick)
    {
        lock (_tx) { var r = _machine.TryClaim(jobId, expectedVersion, rmsId, nowTick); if (r.Success) _machine.PublishSnapshot(); return Task.FromResult(r); }
    }

    public Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null)
    {
        lock (_tx) { bool ok = _machine.Transition(jobId, claimVersion, from, to, nowTick, mutate); if (ok) _machine.PublishSnapshot(); return Task.FromResult(ok); }
    }

    public Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason)
    {
        lock (_tx) { bool ok = _machine.ReleaseToPool(jobId, claimVersion, nowTick, reason); if (ok) _machine.PublishSnapshot(); return Task.FromResult(ok); }
    }

    public Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick)
    {
        lock (_tx) { bool ok = _machine.Complete(jobId, claimVersion, nowTick); if (ok) _machine.PublishSnapshot(); return Task.FromResult(ok); }
    }

    private readonly List<SegmentDay> _evasions = new();
    public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) { lock (_tx) _evasions.AddRange(rows); return Task.CompletedTask; }
    public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows)
    {
        lock (_tx) { _evasions.RemoveAll(x => x.Day == day && x.Advice is not null); _evasions.AddRange(rows); }
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) { lock (_tx) return Task.FromResult<IReadOnlyList<SegmentDay>>(_evasions.Where(x => x.Day >= since).ToList()); }

    public IReadOnlyDictionary<string, int> PortRemaining() => _machine.PortRemainingSnapshot();

    public Task AppendOutboxAsync(OutboxEvent e) { lock (_tx) _machine.AppendOutbox(e); return Task.CompletedTask; }

    public IReadOnlyList<OutboxEvent> PeekOutbox() { lock (_tx) return _machine.PeekOutbox(); }

    public Task<IReadOnlyList<OutboxEvent>> DrainOutboxAsync() { lock (_tx) return Task.FromResult(_machine.DrainOutbox()); }
}
