#nullable enable
using AutoMapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// 内核作业与出箱持久化仓储（对应 kernel_job / outbox_msg）
    /// </summary>
    public sealed class KernelJobRepository(IMapper mapper, IDefaultDb database, KernelOptions options) : IKernelJobRepository
    {
        private static readonly List<string> FinishedStatuses = ["Completed", "Cancelled"];
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);

        private IDefaultDb Db()
        {
            database.CommandTimeout = _timeoutSec;
            return database;
        }

        public async Task<List<KernelJobRowModel>> GetActiveJobsAsync(string siteId)
        {
            var rows = await Db().From<kernel_job>()
                .Where(j => j.site_id == siteId && j.status != "Completed" && j.status != "Cancelled")
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<KernelJobRowModel>>(rows);
        }

        public async Task<List<OutboxMsgRowModel>> GetPendingOutboxAsync(string siteId)
        {
            var rows = await Db().From<outbox_msg>()
                .Where(o => o.site_id == siteId && o.aggregate_type == "Job" && o.published_at_utc == null)
                .OrderBy(o => o.seq, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<OutboxMsgRowModel>>(rows);
        }

        public async Task<long> GetMaxOutboxSeqAsync(string siteId)
        {
            var latest = await Db().From<outbox_msg>()
                .Where(o => o.site_id == siteId)
                .OrderBy(o => o.seq, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return latest?.seq ?? 0L;
        }

        public async Task<KernelJobRowModel?> GetJobForUpdateAsync(string siteId, string jobId)
        {
            var row = await Db().From<kernel_job>()
                .Lock(Lock.UHoldLock)
                .Where(j => j.site_id == siteId && j.job_id == jobId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<KernelJobRowModel?>(row);
        }

        public async Task InsertJobAsync(KernelJobRowModel model)
        {
            await Db().From<kernel_job>()
                .Add(mapper.Map<kernel_job>(model))
                .ConfigureAwait(false);
        }

        public async Task OverwriteFinishedJobAsync(KernelJobRowModel model)
        {
            var entity = mapper.Map<kernel_job>(model);
            string site = entity.site_id;
            string id = entity.job_id;
            var parameters = BuildJobUpdateParameters(entity, includeCreatedAt: true);

            await Db().From<kernel_job>()
                .Where(j => j.site_id == site && j.job_id == id && FinishedStatuses.Contains(j.status))
                .Update(parameters)
                .ConfigureAwait(false);
        }

        public async Task<bool> TryUpdateJobVersionAsync(KernelJobRowModel model, long expectedVersion)
        {
            var entity = mapper.Map<kernel_job>(model);
            string site = entity.site_id;
            string id = entity.job_id;
            var parameters = BuildJobUpdateParameters(entity, includeCreatedAt: false);

            int affected = await Db().From<kernel_job>()
                .Where(j => j.site_id == site && j.job_id == id && j.job_version == expectedVersion)
                .Update(parameters)
                .ConfigureAwait(false);
            return affected == 1;
        }

        public async Task InsertOutboxAsync(OutboxMsgRowModel model)
        {
            await Db().From<outbox_msg>()
                .Add(mapper.Map<outbox_msg>(model))
                .ConfigureAwait(false);
        }

        public async Task InsertOutboxBatchAsync(IReadOnlyList<OutboxMsgRowModel> models)
        {
            if (models.Count == 0) return;

            await Db().From<outbox_msg>()
                .AddRange(mapper.Map<List<outbox_msg>>(models))
                .ConfigureAwait(false);
        }

        public async Task MarkOutboxPublishedAsync(string siteId, IReadOnlyList<Guid> outboxIds, DateTime publishedAtUtc)
        {
            if (outboxIds.Count == 0) return;

            var db = Db();
            List<Guid> ids = outboxIds.ToList();
            DateTime now = publishedAtUtc;
            var rows = (await db.From<outbox_msg>()
                .Where(o => o.site_id == siteId && ids.Contains(o.outbox_id))
                .Select()
                .ConfigureAwait(false)).ToList();
            foreach (var row in rows)
            {
                row.published_at_utc = now;
                row.version += 1;
                row.updated_at_utc = now;
                await db.From<outbox_msg>()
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
