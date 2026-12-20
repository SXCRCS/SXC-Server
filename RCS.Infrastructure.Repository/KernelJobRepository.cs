using AutoMapper;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 内核作业与出箱仓库
    /// </summary>
    public class KernelJobRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<KernelJobRepository> logger
    ) : Domain.Kernel.Repositories.IKernelJobRepository
    {
        private static readonly List<string> FinishedStatuses = ["Completed", "Cancelled"];
        public async Task<List<KernelJobModel>> GetActiveJobsAsync(string siteId)
        {
            var rows = await database.From<kernel_job>()
                .Where(j => j.site_id == siteId && j.status != "Completed" && j.status != "Cancelled")
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<KernelJobModel>>(rows.AsUtc());
        }

        public async Task<List<KernelJobModel>> GetCompletedChargingJobsAsync(string siteId, DateTime sinceUtc)
        {
            var rows = await database.From<kernel_job>()
                .Where(j => j.site_id == siteId && j.kind == "Charging" && j.status == "Completed" && j.updated_at_utc >= sinceUtc)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<KernelJobModel>>(rows.AsUtc());
        }

        public Task InsertChargeAsync(string siteId, string jobId, int rmsId, string chargerCode, DateTime startUtc, int? soc) =>
            database.From<vehicle_charge>()
                .Add(new()
                {
                    site_id = siteId,
                    job_id = jobId,
                    rms_id = rmsId,
                    charger_code = chargerCode,
                    start_utc = startUtc,
                    start_soc = soc
                });

        public async Task EndChargeAsync(string siteId, string jobId, DateTime endUtc, int? soc)
        {
            await database.From<vehicle_charge>()
                .Where(c => c.site_id == siteId && c.job_id == jobId && c.end_utc == null)
                .Update(new { end_utc = endUtc, end_soc = soc })
                .ConfigureAwait(false);
        }

        public async Task<List<OutboxMsgModel>> GetPendingOutboxAsync(string siteId)
        {
            var rows = await database.From<outbox_msg>()
                .Where(o => o.site_id == siteId && o.aggregate_type == "Job" && o.published_at_utc == null)
                .OrderBy(o => o.seq, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<OutboxMsgModel>>(rows.AsUtc());
        }

        public async Task<long> GetMaxOutboxSeqAsync(string siteId)
        {
            var latest = await database.From<outbox_msg>()
                .Where(o => o.site_id == siteId)
                .OrderBy(o => o.seq, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return latest?.seq ?? 0L;
        }

        public async Task<KernelJobModel> GetJobForUpdateAsync(string siteId, string jobId)
        {
            var row = await database.From<kernel_job>()
                .Lock(Lock.UHoldLock)
                .Where(j => j.site_id == siteId && j.job_id == jobId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<KernelJobModel>(row.AsUtc());
        }

        public async Task InsertJobAsync(KernelJobModel model)
        {
            logger.LogDebug("插入内核作业 {JobId}", model.job_id);
            await database.From<kernel_job>()
                .Add(mapper.Map<kernel_job>(model))
                .ConfigureAwait(false);
        }

        public async Task OverwriteFinishedJobAsync(KernelJobModel model)
        {
            var entity = mapper.Map<kernel_job>(model);
            string site = entity.site_id;
            string id = entity.job_id;
            var parameters = BuildJobUpdateParameters(entity, includeCreatedAt: true);

            await database.From<kernel_job>()
                .Where(j => j.site_id == site && j.job_id == id && FinishedStatuses.Contains(j.status))
                .Update(parameters)
                .ConfigureAwait(false);
        }

        public async Task<bool> TryUpdateJobVersionAsync(KernelJobModel model, long expectedVersion)
        {
            var entity = mapper.Map<kernel_job>(model);
            string site = entity.site_id;
            string id = entity.job_id;
            var parameters = BuildJobUpdateParameters(entity, includeCreatedAt: false);

            int affected = await database.From<kernel_job>()
                .Where(j => j.site_id == site && j.job_id == id && j.job_version == expectedVersion)
                .Update(parameters)
                .ConfigureAwait(false);
            return affected == 1;
        }

        public async Task InsertOutboxAsync(OutboxMsgModel model)
        {
            await database.From<outbox_msg>()
                .Add(mapper.Map<outbox_msg>(model))
                .ConfigureAwait(false);
        }

        public async Task InsertOutboxBatchAsync(IReadOnlyList<OutboxMsgModel> models)
        {
            if (models.Count == 0) return;

            await database.From<outbox_msg>()
                .AddRange(mapper.Map<List<outbox_msg>>(models))
                .ConfigureAwait(false);
        }

        public async Task MarkOutboxPublishedAsync(string siteId, IReadOnlyList<Guid> outboxIds, DateTime publishedAtUtc)
        {
            if (outboxIds.Count == 0) return;

            List<Guid> ids = outboxIds.ToList();
            DateTime now = publishedAtUtc;
            var rows = (await database.From<outbox_msg>()
                .Where(o => o.site_id == siteId && ids.Contains(o.outbox_id))
                .Select()
                .ConfigureAwait(false)).ToList();
            foreach (var row in rows)
            {
                row.published_at_utc = now;
                row.version += 1;
                row.updated_at_utc = now;
                await database.From<outbox_msg>()
                    .Update(row)
                    .ConfigureAwait(false);
            }
        }

        private static Parameters BuildJobUpdateParameters(kernel_job entity, bool includeCreatedAt)
        {
            var p = new Parameters();
            p.Add(nameof(kernel_job.kind), entity.kind);
            p.Add(nameof(kernel_job.status), entity.status);
            p.Add(nameof(kernel_job.active), entity.active);
            p.Add(nameof(kernel_job.priority), entity.priority);
            p.Add(nameof(kernel_job.order_time_utc), entity.order_time_utc);
            p.Add(nameof(kernel_job.pickup_layer), entity.pickup_layer);
            p.Add(nameof(kernel_job.pickup_cell_idx), entity.pickup_cell_idx);
            p.Add(nameof(kernel_job.pickup_axes), entity.pickup_axes);
            p.Add(nameof(kernel_job.dropoff_layer), entity.dropoff_layer);
            p.Add(nameof(kernel_job.dropoff_cell_idx), entity.dropoff_cell_idx);
            p.Add(nameof(kernel_job.dropoff_axes), entity.dropoff_axes);
            p.Add(nameof(kernel_job.requirement_json), entity.requirement_json);
            p.Add(nameof(kernel_job.service_point_key), entity.service_point_key);
            p.Add(nameof(kernel_job.port_key), entity.port_key);
            p.Add(nameof(kernel_job.lane_json), entity.lane_json);
            p.Add(nameof(kernel_job.charger_code), entity.charger_code);
            p.Add(nameof(kernel_job.abortable), entity.abortable);
            p.Add(nameof(kernel_job.preconditions_met), entity.preconditions_met);
            p.Add(nameof(kernel_job.deadline_utc), entity.deadline_utc);
            p.Add(nameof(kernel_job.job_version), entity.job_version);
            p.Add(nameof(kernel_job.claim_version), entity.claim_version);
            p.Add(nameof(kernel_job.segment), entity.segment);
            p.Add(nameof(kernel_job.claimed_by), entity.claimed_by);
            p.Add(nameof(kernel_job.request_id), entity.request_id);
            p.Add(nameof(kernel_job.status_since_utc), entity.status_since_utc);
            p.Add(nameof(kernel_job.queued_since_utc), entity.queued_since_utc);
            p.Add(nameof(kernel_job.unknown_since_utc), entity.unknown_since_utc);
            p.Add(nameof(kernel_job.lost_since_utc), entity.lost_since_utc);
            if (includeCreatedAt)
            {
                p.Add(nameof(kernel_job.created_at_utc), entity.created_at_utc);
            }
            p.Add(nameof(kernel_job.updated_at_utc), entity.updated_at_utc);
            return p;
        }
    }
}
