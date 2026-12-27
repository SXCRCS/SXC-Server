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

        public void SetCommandTimeout(int seconds) => database.CommandTimeout = seconds;

        public async Task<List<KernelJobModel>> GetActiveJobsAsync(string siteId)
        {
            var rows = (await database.From<kernel_job>()
                .Where(j => j.site_id == siteId && j.status != "Completed" && j.status != "Cancelled")
                .Select()
                .ConfigureAwait(false)).ToList();
            var active = rows.Select(j => j.job_id).ToHashSet(StringComparer.Ordinal);
            var bound = (await database.From<rms_tasks>().Where(t => t.job_id != null).Select(t => new { t.job_id }).ConfigureAwait(false))
                .Select(t => (string)t.job_id).Where(id => !active.Contains(id)).Distinct().ToList();
            foreach (var part in bound.Chunk(1000))
            {
                var ended = (await database.From<kernel_job>().Where(j => j.site_id == siteId && part.Contains(j.job_id)).Select().ConfigureAwait(false)).ToList();
                // 已经转历史的：任务号会循环使用，同号取最近的一条
                var rest = part.Except(ended.Select(j => j.job_id)).ToList();
                if (rest.Count > 0)
                    ended.AddRange((await database.From<kernel_job_his>().Where(j => j.site_id == siteId && rest.Contains(j.job_id)).Select().ConfigureAwait(false))
                        .GroupBy(j => j.job_id).Select(g => g.OrderByDescending(j => j.claim_version).ThenByDescending(j => j.created_at_utc).First()));
                rows.AddRange(ended.Where(j => j.status == "Cancelled"));
            }
            return mapper.Map<List<KernelJobModel>>(rows.AsUtc());
        }

        public async Task<List<Domain.Kernel.Repositories.ChargeEnd>> GetChargeEndsAsync(string siteId, DateTime sinceUtc)
        {
            var rows = await database.From<vehicle_charge>()
                .Where(c => c.site_id == siteId && c.end_utc != null && c.end_utc >= sinceUtc)
                .Select()
                .ConfigureAwait(false);
            return rows.Select(c => new Domain.Kernel.Repositories.ChargeEnd(c.rms_id, c.end_utc.Value, c.finished, c.end_soc)).ToList();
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

        public async Task EndChargeAsync(string siteId, string jobId, DateTime endUtc, int? soc, bool finished)
        {
            await database.From<vehicle_charge>()
                .Where(c => c.site_id == siteId && c.job_id == jobId && c.end_utc == null)
                .Update(new { end_utc = endUtc, end_soc = soc, finished })
                .ConfigureAwait(false);
        }

        private async Task<Dictionary<(int, bool), evasion_stat>> EvasionStatsOfAsync(string siteId, DateTime day) =>
            (await database.From<evasion_stat>().Where(e => e.site_id == siteId && e.stat_date == day).Select().ConfigureAwait(false)).ToDictionary(e => (e.segment_cell, e.one_way));

        private Task AddEvasionRowAsync(string siteId, SegmentDay x) => database.From<evasion_stat>().Add(new()
        {
            site_id = siteId, stat_date = x.Day, segment_cell = x.Stat.Segment, one_way = x.OneWay, from_code = x.From, to_code = x.To,
            evades = x.Stat.Evades, delay_seconds = x.Stat.DelaySeconds, head_on = x.Stat.HeadOn, no_spot = x.Stat.NoSpot,
            forward_count = x.Stat.Forward, backward_count = x.Stat.Backward, hold_seconds = x.Stat.HoldSeconds, queue_seconds = x.Stat.QueueSeconds, advice = x.Advice
        });

        public async Task AddEvasionStatsAsync(string siteId, DateTime day, IReadOnlyList<SegmentDay> rows)
        {
            var today = await EvasionStatsOfAsync(siteId, day).ConfigureAwait(false);
            foreach (var x in rows)
            {
                var s = x.Stat;
                if (!today.TryGetValue((s.Segment, x.OneWay), out var old))
                {
                    await AddEvasionRowAsync(siteId, x).ConfigureAwait(false);
                    continue;
                }
                long id = old.stat_id;
                await database.From<evasion_stat>().Where(e => e.stat_id == id).Update(new
                {
                    evades = old.evades + s.Evades, delay_seconds = old.delay_seconds + s.DelaySeconds, head_on = old.head_on + s.HeadOn, no_spot = old.no_spot + s.NoSpot,
                    forward_count = old.forward_count + s.Forward, backward_count = old.backward_count + s.Backward,
                    hold_seconds = old.hold_seconds + s.HoldSeconds, queue_seconds = old.queue_seconds + s.QueueSeconds
                }).ConfigureAwait(false);
            }
        }

        public async Task SetEvasionAdviceAsync(string siteId, DateTime day, IReadOnlyList<SegmentDay> rows)
        {
            var today = await EvasionStatsOfAsync(siteId, day).ConfigureAwait(false);
            var want = rows.ToDictionary(x => (x.Stat.Segment, x.OneWay));
            foreach (var (key, x) in want)
                if (!today.ContainsKey(key)) await AddEvasionRowAsync(siteId, x).ConfigureAwait(false);
            foreach (var (key, old) in today)
            {
                string advice = want.TryGetValue(key, out var x) ? x.Advice : null;
                if (old.advice == advice) continue;
                long id = old.stat_id;
                await database.From<evasion_stat>().Where(e => e.stat_id == id).Update(new { advice }).ConfigureAwait(false);
            }
        }

        public async Task<IReadOnlyList<SegmentDay>> GetEvasionStatsAsync(string siteId, DateTime since)
        {
            var rows = await database.From<evasion_stat>().Where(e => e.site_id == siteId && e.stat_date >= since).Select().ConfigureAwait(false);
            return rows.Select(e => new SegmentDay(e.stat_date, new SegmentStat(e.segment_cell, e.evades, e.delay_seconds, e.head_on, e.forward_count, e.backward_count, e.no_spot, e.hold_seconds, e.queue_seconds), e.one_way, e.from_code, e.to_code, e.advice)).ToList();
        }

        public async Task<long> GetMaxOutboxSeqAsync(string siteId)
        {
            var latest = await database.From<outbox_msg>()
                .Where(o => o.site_id == siteId)
                .OrderBy(o => o.seq, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            var archived = await database.From<outbox_msg_his>()
                .Where(o => o.site_id == siteId)
                .OrderBy(o => o.seq, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return Math.Max(latest?.seq ?? 0L, archived?.seq ?? 0L);
        }

        public async Task<int> ArchiveOutboxAsync(string siteId, DateTime createdBeforeUtc, int batch)
        {
            var rows = (await database.From<outbox_msg>()
                .Where(o => o.site_id == siteId && o.created_at_utc < createdBeforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).ToList();
            if (rows.Count == 0) return 0;

            var ids = rows.Select(o => o.outbox_id).ToList();
            await database.From<outbox_msg_his>().AddRange(mapper.Map<List<outbox_msg_his>>(rows)).ConfigureAwait(false);
            await database.From<outbox_msg>().Where(o => ids.Contains(o.outbox_id)).Delete().ConfigureAwait(false);
            return rows.Count;
        }

        public async Task<KernelJobModel> GetJobForUpdateAsync(string siteId, string jobId)
        {
            var row = await database.From<kernel_job>()
                .Lock(Lock.Ulock)   // 不锁空档，别的单建作业不用等；同一张单的写在作业库里排队，不会重复插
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

        public async Task<long> GetArchivedClaimVersionAsync(string siteId, string jobId)
        {
            var row = await database.From<kernel_job_his>()
                .Where(j => j.site_id == siteId && j.job_id == jobId)
                .OrderBy(j => j.claim_version, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return row?.claim_version ?? 0L;
        }

        public async Task OverwriteFinishedJobAsync(KernelJobModel model)
        {
            var entity = mapper.Map<kernel_job>(model);
            string site = entity.site_id;
            string id = entity.job_id;
            var parameters = BuildJobUpdateParameters(entity, includeCreatedAt: true);

            var old = await database.From<kernel_job>()
                .Where(j => j.site_id == site && j.job_id == id)
                .Single()
                .ConfigureAwait(false);
            await database.From<kernel_job_his>().Add(mapper.Map<kernel_job_his>(old)).ConfigureAwait(false);
            await database.From<kernel_job>()
                .Where(j => j.site_id == site && j.job_id == id && FinishedStatuses.Contains(j.status))
                .Update(parameters)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// 作业、行走请求、认领关闭记录在同一个事务里处理，事务由命令总线的工作单元提供。
        /// 还有行走请求没结束、认领没关闭的作业不迁，挑的时候就排除，攒多了也不挡后面的；判断口径与内核重启时加载未完请求的一致（GetOpenMoveRequestsAsync）。
        /// </summary>
        public async Task<int> ArchiveFinishedAsync(string siteId, DateTime updatedBeforeUtc, int batch)
        {
            var open = (await database.From<move_request, claim_fence>()
                .Join(Join.Left, (m, f) => m.site_id == f.site_id && m.job_id == f.job_id && m.claim_version == f.claim_version)
                .Where((m, f) => m.site_id == siteId && m.job_id != null && (m.state == "Admitted" || f.job_id == null))
                .Select((m, f) => new { m.job_id })
                .ConfigureAwait(false)).Select(r => (string)r.job_id).Distinct().ToList();
            // 加更新锁：归档期间同号的新作业要等这次提交完才能写，不会被误删
            var jobs = (await database.From<kernel_job>()
                .Lock(Lock.Ulock)
                .Where(j => j.site_id == siteId && FinishedStatuses.Contains(j.status) && j.updated_at_utc < updatedBeforeUtc && !open.Contains(j.job_id))
                .OrderBy(j => j.updated_at_utc, Order.Ascending)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).ToList();
            var ids = jobs.Select(j => j.job_id).ToList();

            // 作业的行走请求，加上没有作业号的（人工移车、避让）
            var moves = (await database.From<move_request>()
                .Where(m => m.site_id == siteId && ids.Contains(m.job_id))
                .Select()
                .ConfigureAwait(false)).ToList();
            var loose = (await database.From<move_request>()
                .Where(m => m.site_id == siteId && m.job_id == null && m.state != "Admitted" && m.updated_at_utc < updatedBeforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).ToList();
            // 认领关闭记录先删：内核启动读库时先锁它、再读行走请求，顺序反过来会互相等
            if (ids.Count > 0) await database.From<claim_fence>().Where(f => f.site_id == siteId && ids.Contains(f.job_id)).Delete().ConfigureAwait(false);
            foreach (var part in moves.Concat(loose).Chunk(1000))
            {
                var requests = part.Select(m => m.request_id).ToList();
                await database.From<move_request_his>().Where(m => m.site_id == siteId && requests.Contains(m.request_id)).Delete().ConfigureAwait(false);
                await database.From<move_request_his>().AddRange(mapper.Map<List<move_request_his>>(part)).ConfigureAwait(false);
                await database.From<move_request>().Where(m => m.site_id == siteId && requests.Contains(m.request_id)).Delete().ConfigureAwait(false);
            }
            if (jobs.Count > 0)
            {
                await database.From<kernel_job_his>().AddRange(mapper.Map<List<kernel_job_his>>(jobs)).ConfigureAwait(false);
                await database.From<kernel_job>().Where(j => j.site_id == siteId && ids.Contains(j.job_id)).Delete().ConfigureAwait(false);
            }
            if (jobs.Count + loose.Count > 0) logger.LogDebug("内核作业归档 {Jobs} 个，行走请求 {Moves} 条", jobs.Count, moves.Count + loose.Count);
            return jobs.Count + loose.Count;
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
