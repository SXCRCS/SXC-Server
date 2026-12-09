#nullable enable
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>内核作业与出箱持久化仓储接口（对应 kernel_job / outbox_msg）</summary>
public interface IKernelJobRepository
{
    Task<List<kernel_job>> GetActiveJobsAsync(string siteId);
    Task<List<outbox_msg>> GetPendingOutboxAsync(string siteId);
    Task<long> GetMaxOutboxSeqAsync(string siteId);
    Task<kernel_job?> GetJobForUpdateAsync(string siteId, string jobId);
    Task InsertJobAsync(kernel_job model);
    Task OverwriteFinishedJobAsync(kernel_job model);
    Task<bool> TryUpdateJobVersionAsync(kernel_job model, long expectedVersion);
    Task InsertOutboxAsync(outbox_msg model);
    Task InsertOutboxBatchAsync(IReadOnlyList<outbox_msg> models);
    Task MarkOutboxPublishedAsync(string siteId, IReadOnlyList<Guid> outboxIds, DateTime publishedAtUtc);
}
