using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;

namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 作业存储端口。写进库才算数，各张单各写各的；返回的任务到写库有结果才完成（true = 写成，false = 不能改或没写成，建作业没写成抛错），写不成改回原样。
/// 没写完的这张单先不能再改（IsSaving）。拿着锁时不要直接等，用 FollowUps 接着做
/// </summary>
public interface IJobStore
{
    /// <summary>这张单上一次改动还在写库</summary>
    bool IsSaving(string jobId) => false;
    /// <summary>等这张单正在写的那次有结果（写成、没写成都算）</summary>
    Task WhenSavedAsync(string jobId) => Task.CompletedTask;
    Task AddAsync(JobRecord job);
    IReadOnlyList<JobRecord> All();
    JobRecord? Get(string jobId);
    Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick);
    Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null);
    Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason);
    Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick);
    Task AppendOutboxAsync(OutboxEvent e);
    /// <summary>记一次充电的开始（到桩）：起始时间与电量，供充电统计；不落库的实现不记</summary>
    Task ChargeStartedAsync(JobRecord job, double? soc) => Task.CompletedTask;
    /// <summary>记一次充电的结束：结束时间与电量；finished = 正常充完，被叫走、换桩、取消等是 false</summary>
    Task ChargeEndedAsync(string jobId, double? soc, bool finished) => Task.CompletedTask;
    /// <summary>把这一天新增的避让统计加到对应路段上</summary>
    Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows);
    /// <summary>更新这一天各路段的建议：不在 rows 里的清掉</summary>
    Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows);
    /// <summary>从 since 这天起的避让统计</summary>
    Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since);
}

/// <summary>持久化写穿作业存储端口</summary>
public interface IPersistentJobStore : IJobStore
{
    void BindClock(Func<int, DateTime> utcOfTick, Func<DateTime, int> tickOfUtc);
    Task<int> LoadAsync();
    /// <summary>各车上次充到 100% 之后正常充完的次数（从充电记录统计，重启不丢）；被任务叫走 / 取消的不计</summary>
    Task<IReadOnlyDictionary<int, int>> LoadChargeCountsAsync();
    /// <summary>停机：等在写的都有结果；返回没写成的作业、充电记录</summary>
    Task<IReadOnlyList<string>> DrainAsync();
}
