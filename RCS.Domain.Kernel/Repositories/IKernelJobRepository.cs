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
    /// <summary>一次已结束的充电：Finished = 正常充完，Soc = 结束时的电量</summary>
    public sealed record ChargeEnd(int RmsId, DateTime EndUtc, bool Finished, int? Soc);

    /// <summary>内核作业与出箱持久化仓储接口（对应 kernel_job / outbox_msg）</summary>
    public interface IKernelJobRepository
    {
        /// <summary>这个工作单元里之后每条 SQL 最多跑多少秒</summary>
        void SetCommandTimeout(int seconds);
        /// <summary>启动时要读的作业：没结束的，加上已作废、业务行却还在的（取消做到一半就停机了，要接着取消，不能当新单再派）</summary>
        Task<List<KernelJobModel>> GetActiveJobsAsync(string siteId);
        /// <summary>sinceUtc 之后结束的充电（充电次数统计用）</summary>
        Task<List<ChargeEnd>> GetChargeEndsAsync(string siteId, DateTime sinceUtc);
        /// <summary>避让统计加到这一天各路段的行上，没有就建一行</summary>
        Task AddEvasionStatsAsync(string siteId, DateTime day, IReadOnlyList<SegmentDay> rows);
        /// <summary>更新这一天各路段的建议，不在 rows 里的清掉</summary>
        Task SetEvasionAdviceAsync(string siteId, DateTime day, IReadOnlyList<SegmentDay> rows);
        Task<IReadOnlyList<SegmentDay>> GetEvasionStatsAsync(string siteId, DateTime since);
        Task InsertChargeAsync(string siteId, string jobId, int rmsId, string? chargerCode, DateTime startUtc, int? soc);
        Task EndChargeAsync(string siteId, string jobId, DateTime endUtc, int? soc, bool finished);
        Task<long> GetMaxOutboxSeqAsync(string siteId);
        Task<KernelJobModel?> GetJobForUpdateAsync(string siteId, string jobId);
        Task InsertJobAsync(KernelJobModel model);
        /// <summary>这个作业号在历史表里用到的最大认领版本，没有为 0</summary>
        Task<long> GetArchivedClaimVersionAsync(string siteId, string jobId);
        /// <summary>任务号重用：旧作业还没归档，先存进历史表再覆盖</summary>
        Task OverwriteFinishedJobAsync(KernelJobModel model);
        /// <summary>把已结束且最后更新早于 updatedBeforeUtc 的作业连同行走请求迁入历史表（一次最多 batch 个作业），返回迁移条数</summary>
        Task<int> ArchiveFinishedAsync(string siteId, DateTime updatedBeforeUtc, int batch);
        /// <summary>把 createdBeforeUtc 之前写的作业状态消息迁入历史表（只作记录，没有程序接收），返回迁移条数</summary>
        Task<int> ArchiveOutboxAsync(string siteId, DateTime createdBeforeUtc, int batch);
        Task<bool> TryUpdateJobVersionAsync(KernelJobModel model, long expectedVersion);
        Task InsertOutboxAsync(OutboxMsgModel model);
        Task InsertOutboxBatchAsync(IReadOnlyList<OutboxMsgModel> models);
    }
}
