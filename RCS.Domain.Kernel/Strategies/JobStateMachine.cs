using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Kean.Domain.Kernel.Strategies;

/// <summary>
/// 作业状态通用纯规则（取代策略 / 持久化代码对测试类 InMemoryJobStore 静态方法的耦合）。
/// </summary>
public static class JobRules
{
    /// <summary>活动认领 = 已认领且未完成 / 未回池（含 Closing / ManualRequired：关闭未确认前保留认领）</summary>
    public static bool IsActive(JobStatus s) => s is not (JobStatus.New or JobStatus.Completed or JobStatus.Cancelled);

    /// <summary>已结束：完成或作废</summary>
    public static bool IsFinished(JobStatus s) => s is JobStatus.Completed or JobStatus.Cancelled;

    // 充电作业号前缀：强制充满（充到 100% 才结束、期间不可被任务叫走）与普通充电按前缀区分，充电次数也据此从作业表统计
    public const string ChargePrefix = "CHG-";
    public const string FullChargePrefix = "CHG-F-";
    public static bool IsFullChargeJob(string? jobId) => jobId?.StartsWith(FullChargePrefix, StringComparison.Ordinal) == true;

    /// <summary>按场地、作业号、段号与认领版本生成确定性段请求号</summary>
    public static string RequestIdOf(string siteId, string jobId, int segment, long claimVersion) =>
        $"{siteId}:{jobId}:S{segment}:C{claimVersion}";
}

/// <summary>
/// 作业状态机核心（纯内存校验、CAS 迁移与无锁只读快照）：
/// 供 PersistentJobStore（生产写穿镜像）与 InMemoryJobStore（仿真/测试）共用，消除生产对测试实现的耦合。
/// 写路径由调用方串行化（如 lock）；读路径 All / Get / PortRemaining 读取已发布的不可变快照，完全无锁且不被 DB I/O 阻塞。
/// </summary>
public sealed class JobStateMachine
{
    private sealed record ReadSnapshot(
        Dictionary<string, JobRecord> ById,
        IReadOnlyList<JobRecord> Sorted,
        IReadOnlyDictionary<string, int> PortRemaining);

    private const int KeepFinishedTicks = 600;   // 已结束的作业在内存里留多少拍（1 拍 = 1 秒）：等业务行收完尾，过早清掉会把还没删的业务行当新单再派一次
    private readonly Dictionary<string, JobRecord> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _portCapacity;
    private readonly List<OutboxEvent> _outbox = new();
    private ReadSnapshot _snapshot;

    public JobStateMachine(string siteId, IReadOnlyDictionary<string, int>? portCapacity = null)
    {
        SiteId = siteId;
        _portCapacity = portCapacity?.ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal)
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        _snapshot = BuildSnapshot();
    }

    public string SiteId { get; }

    /// <summary>无锁读取全部作业的副本（按 JobId 排序）；不被写穿 DB I/O 阻塞</summary>
    public IReadOnlyList<JobRecord> AllSnapshot()
    {
        var snap = Volatile.Read(ref _snapshot);
        var res = new List<JobRecord>(snap.Sorted.Count);
        foreach (var j in snap.Sorted) res.Add(j.Clone());
        return res;
    }

    /// <summary>无锁读取单条作业副本</summary>
    public JobRecord? GetSnapshot(string jobId)
    {
        var snap = Volatile.Read(ref _snapshot);
        return snap.ById.TryGetValue(jobId, out var j) ? j.Clone() : null;
    }

    /// <summary>无锁读取各口剩余票据</summary>
    public IReadOnlyDictionary<string, int> PortRemainingSnapshot() => Volatile.Read(ref _snapshot).PortRemaining;

    /// <summary>在写锁内直接读取当前工作态副本（用于落库前读取最新结果或保存回滚前状态）</summary>
    public JobRecord? GetWorking(string jobId) => _jobs.TryGetValue(jobId, out var j) ? j.Clone() : null;

    /// <summary>将当前工作态原子发布为新的只读快照（生产写穿仅在 DB 落库成功后调用，避免脏读）</summary>
    public void PublishSnapshot() => Volatile.Write(ref _snapshot, BuildSnapshot());

    private ReadSnapshot BuildSnapshot()
    {
        var byId = new Dictionary<string, JobRecord>(_jobs.Count, StringComparer.Ordinal);
        var sorted = new List<JobRecord>(_jobs.Count);
        foreach (var j in _jobs.Values)
        {
            var copy = j.Clone();
            byId[copy.JobId] = copy;
            sorted.Add(copy);
        }
        sorted.Sort((a, b) => string.CompareOrdinal(a.JobId, b.JobId));
        var ports = new Dictionary<string, int>(_portCapacity.Count, StringComparer.Ordinal);
        foreach (var (k, cap) in _portCapacity)
        {
            int used = 0;
            foreach (var j in _jobs.Values)
                if (j.PortKey == k && JobRules.IsActive(j.Status)) used++;
            ports[k] = cap - used;
        }
        return new ReadSnapshot(byId, sorted, ports);
    }

    /// <summary>加新作业。同号的旧作业已结束就替换（业务任务号会循环使用），认领版本接着旧的往上加，旧单的请求号和取放货指令不会被当成新单的</summary>
    public void Add(JobRecord job)
    {
        _jobs.TryGetValue(job.JobId, out var old);
        if (old is not null && !JobRules.IsFinished(old.Status)) throw new InvalidOperationException($"作业 {job.JobId} 已存在");
        var j = job.Clone();
        j.ClaimVersion = old?.ClaimVersion ?? 0;
        _jobs[job.JobId] = j;
    }

    public void Restore(JobRecord job) => _jobs[job.JobId] = job.Clone();

    public bool Remove(string jobId) => _jobs.Remove(jobId);

    public ClaimResult TryClaim(string jobId, long expectedVersion, int rmsId, int nowTick)
    {
        if (!_jobs.TryGetValue(jobId, out var j)) return new ClaimResult(false, "作业不存在");
        if (j.Status != JobStatus.New || j.Version != expectedVersion)
            return new ClaimResult(false, $"CAS 失败：Status={j.Status} Version={j.Version}≠{expectedVersion}");
        if (_jobs.Values.Any(o => o.ClaimedBy == rmsId && JobRules.IsActive(o.Status)))
            return new ClaimResult(false, $"车{rmsId} 已有活动认领（每车唯一活动意图）");
        if (j.ServicePointKey is not null && _jobs.Values.Any(o => o.JobId != jobId && o.ServicePointKey == j.ServicePointKey && JobRules.IsActive(o.Status)))
            return new ClaimResult(false, $"服务点 {j.ServicePointKey} 已被占用");
        if (j.PortKey is not null && _portCapacity.TryGetValue(j.PortKey, out var cap)
            && _jobs.Values.Count(o => o.PortKey == j.PortKey && JobRules.IsActive(o.Status)) >= cap)
            return new ClaimResult(false, $"口 {j.PortKey} 票据已满");

        j.Version++;
        j.ClaimVersion++;
        j.Segment = 1;
        j.Status = JobStatus.Claimed;
        j.ClaimedBy = rmsId;
        j.RequestId = JobRules.RequestIdOf(SiteId, jobId, 1, j.ClaimVersion);
        j.StatusSinceTick = nowTick;
        j.QueuedSinceTick = null;
        j.UnknownSinceTick = null;
        j.LostSinceTick = null;
        _outbox.Add(new OutboxEvent("JobClaimed", jobId, j.ClaimVersion, rmsId, j.RequestId, $"v{j.Version}"));
        // 结束满 10 分钟的清出内存（库里还在），否则每次读写都要复制全部历史作业
        foreach (var o in _jobs.Values.Where(o => JobRules.IsFinished(o.Status) && nowTick - o.StatusSinceTick > KeepFinishedTicks).ToList()) _jobs.Remove(o.JobId);
        return new ClaimResult(true, "ok", j.Version, j.ClaimVersion, j.RequestId);
    }

    public bool Transition(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null)
    {
        if (!_jobs.TryGetValue(jobId, out var j) || j.ClaimVersion != claimVersion || j.Status != from) return false;
        j.Status = to;
        j.Version++;
        j.StatusSinceTick = nowTick;
        mutate?.Invoke(j);
        _outbox.Add(new OutboxEvent($"Job{to}", jobId, claimVersion, j.ClaimedBy, j.RequestId, $"{from}->{to}"));
        return true;
    }

    public bool ReleaseToPool(string jobId, long claimVersion, int nowTick, string reason)
    {
        if (!_jobs.TryGetValue(jobId, out var j) || j.ClaimVersion != claimVersion || !JobRules.IsActive(j.Status)) return false;
        if (j.Status == JobStatus.PickedUp || (j.Kind == IntentKind.Transport && j.Segment == 2)) return false;
        var rms = j.ClaimedBy;
        j.Status = j.Kind == IntentKind.Transport ? JobStatus.New : JobStatus.Cancelled;
        j.Version++;
        j.ClaimedBy = null;
        j.RequestId = null;
        j.StatusSinceTick = nowTick;
        _outbox.Add(new OutboxEvent("JobReleased", jobId, claimVersion, rms, null, reason));
        return true;
    }

    public bool Complete(string jobId, long claimVersion, int nowTick)
    {
        if (!_jobs.TryGetValue(jobId, out var j) || j.ClaimVersion != claimVersion || !JobRules.IsActive(j.Status)) return false;
        j.Status = JobStatus.Completed;
        j.Version++;
        j.StatusSinceTick = nowTick;
        _outbox.Add(new OutboxEvent("JobCompleted", jobId, claimVersion, j.ClaimedBy, j.RequestId, ""));
        return true;
    }

    public void AppendOutbox(OutboxEvent e) => _outbox.Add(e);

    public IReadOnlyList<OutboxEvent> PeekOutbox() => _outbox.ToList();

    public IReadOnlyList<OutboxEvent> DrainOutbox()
    {
        var r = _outbox.ToList();
        _outbox.Clear();
        return r;
    }
}
