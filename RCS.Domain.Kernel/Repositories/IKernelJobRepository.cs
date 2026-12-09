namespace Kean.Domain.Kernel.Repositories;

/// <summary>内核作业与出箱持久化仓储接口（对应 kernel_job / outbox_msg）</summary>
public interface IKernelJobRepository
{
    Task<List<KernelJobRowModel>> GetActiveJobsAsync(string siteId);
    Task<List<OutboxMsgRowModel>> GetPendingOutboxAsync(string siteId);
    Task<long> GetMaxOutboxSeqAsync(string siteId);
    Task<KernelJobRowModel?> GetJobForUpdateAsync(string siteId, string jobId);
    Task InsertJobAsync(KernelJobRowModel model);
    Task OverwriteFinishedJobAsync(KernelJobRowModel model);
    Task<bool> TryUpdateJobVersionAsync(KernelJobRowModel model, long expectedVersion);
    Task InsertOutboxAsync(OutboxMsgRowModel model);
    Task InsertOutboxBatchAsync(IReadOnlyList<OutboxMsgRowModel> models);
    Task MarkOutboxPublishedAsync(string siteId, IReadOnlyList<Guid> outboxIds, DateTime publishedAtUtc);
}
