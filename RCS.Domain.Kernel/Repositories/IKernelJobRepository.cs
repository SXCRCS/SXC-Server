using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Repositories
{
    /// <summary>内核作业与出箱持久化仓储接口（对应 kernel_job / outbox_msg）</summary>
    public interface IKernelJobRepository
    {
        Task<List<KernelJobModel>> GetActiveJobsAsync(string siteId);
        /// <summary>sinceUtc 之后正常完成的充电作业（充电次数统计用）</summary>
        Task<List<KernelJobModel>> GetCompletedChargingJobsAsync(string siteId, DateTime sinceUtc);
        /// <summary>避让统计加到这一天各路段的行上，没有就建一行</summary>
        Task AddEvasionStatsAsync(string siteId, DateTime day, IReadOnlyList<SegmentDay> rows);
        /// <summary>更新这一天各路段的建议，不在 rows 里的清掉</summary>
        Task SetEvasionAdviceAsync(string siteId, DateTime day, IReadOnlyList<SegmentDay> rows);
        Task<IReadOnlyList<SegmentDay>> GetEvasionStatsAsync(string siteId, DateTime since);
        Task InsertChargeAsync(string siteId, string jobId, int rmsId, string? chargerCode, DateTime startUtc, int? soc);
        Task EndChargeAsync(string siteId, string jobId, DateTime endUtc, int? soc);
        Task<List<OutboxMsgModel>> GetPendingOutboxAsync(string siteId);
        Task<long> GetMaxOutboxSeqAsync(string siteId);
        Task<KernelJobModel?> GetJobForUpdateAsync(string siteId, string jobId);
        Task InsertJobAsync(KernelJobModel model);
        Task OverwriteFinishedJobAsync(KernelJobModel model);
        Task<bool> TryUpdateJobVersionAsync(KernelJobModel model, long expectedVersion);
        Task InsertOutboxAsync(OutboxMsgModel model);
        Task InsertOutboxBatchAsync(IReadOnlyList<OutboxMsgModel> models);
        Task MarkOutboxPublishedAsync(string siteId, IReadOnlyList<Guid> outboxIds, DateTime publishedAtUtc);
    }
}
