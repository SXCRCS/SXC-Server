using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 调度内核作业库的写穿存储服务（IPersistentJobStore + IJobStore + IMapBoundStore）：
    /// 基于 JobStateMachine 的校验 / 状态迁移语义写穿至 IKernelJobRepository；
    /// 读路径（All / Get / PortRemaining）读取已提交的不可变快照，完全无锁且不被 DB I/O 阻塞。Scoped：一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentJobStore(IBackgroundWorkUnit<IKernelJobRepository> uow, KernelOptions options) : IPersistentJobStore, IMapBoundStore
    {
        private readonly string _site = options.SiteId;
        private readonly SemaphoreSlim _tx = new(1, 1);
        private JobStateMachine _mem = new(options.SiteId);
        private readonly List<(Guid Id, OutboxEvent Event)> _pending = new();
        private long _outboxSeq;
        private Func<int, DateTime>? _utcOfTick;
        private Func<DateTime, int>? _tickOfUtc;

        public SiteMap? Map { get; private set; }

        /// <summary>shk：绑定本会话的地图，只能绑一次；地图、拍号换算、内存作业缓存与出箱都只属于本会话【TCP车辆链路补齐方案 T7】</summary>
        public void Bind(SiteMap map, long buildId, long configVersion)
        {
            if (Map != null) throw new InvalidOperationException("作业库已绑定过会话，不能重复绑定");
            Map = map;
        }

        public void BindClock(Func<int, DateTime> utcOfTick, Func<DateTime, int> tickOfUtc)
        {
            _utcOfTick = utcOfTick ?? throw new ArgumentNullException(nameof(utcOfTick));
            _tickOfUtc = tickOfUtc ?? throw new ArgumentNullException(nameof(tickOfUtc));
        }

        private DateTime Utc(int tick) => (_utcOfTick ?? throw new InvalidOperationException("作业库未绑定拍号换算（BindClock）"))(tick);
        private DateTime? Utc(int? tick) => tick is int t ? Utc(t) : null;
        private int Tick(DateTime utc) => (_tickOfUtc ?? throw new InvalidOperationException("作业库未绑定拍号换算（BindClock）"))(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
        private int? Tick(DateTime? utc) => utc is DateTime u ? Tick(u) : null;

        // ==================== 加载 ====================

        public async Task<int> LoadAsync()
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                List<KernelJobModel> rows = null!;
                List<OutboxMsgModel> outbox = null!;
                long maxSeq = 0;
                await uow.Execute(async repo =>
                {
                    rows = await repo.GetActiveJobsAsync(_site).ConfigureAwait(false);
                    outbox = await repo.GetPendingOutboxAsync(_site).ConfigureAwait(false);
                    maxSeq = await repo.GetMaxOutboxSeqAsync(_site).ConfigureAwait(false);
                }).ConfigureAwait(false);
                var mem = new JobStateMachine(_site);
                foreach (var r in rows) mem.Restore(FromRow(r));
                mem.PublishSnapshot();
                _mem = mem;
                _pending.Clear();
                foreach (var o in outbox) _pending.Add((o.outbox_id, FromOutbox(o)));
                _outboxSeq = maxSeq;
                return rows.Count;
            }
            finally
            {
                _tx.Release();
            }
        }

        public async Task<IReadOnlyDictionary<int, int>> LoadChargeCountsAsync()
        {
            List<KernelJobModel> rows = null!;
            var since = DateTime.UtcNow.AddDays(-90);
            await uow.Execute(async repo => rows = await repo.GetCompletedChargingJobsAsync(_site, since).ConfigureAwait(false)).ConfigureAwait(false);
            return rows.Where(r => r.claimed_by != null).GroupBy(r => r.claimed_by!.Value).ToDictionary(g => g.Key,
                g => g.OrderByDescending(r => r.updated_at_utc).TakeWhile(r => !JobRules.IsFullChargeJob(r.job_id)).Count());
        }

        // ==================== 读（无锁不可变快照，不被 DB 写穿阻塞） ====================

        public IReadOnlyList<JobRecord> All() => _mem.AllSnapshot();

        public JobRecord? Get(string jobId) => _mem.GetSnapshot(jobId);

        public IReadOnlyDictionary<string, int> PortRemaining() => _mem.PortRemainingSnapshot();

        // ==================== 写（写穿：DB 成功后再发布只读快照，避免脏读） ====================

        public async Task AddAsync(JobRecord job)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                _mem.Add(job);
                var after = _mem.GetWorking(job.JobId)!;
                try
                {
                    var now = DateTime.UtcNow;
                    var row = ToRow(after, now);
                    await uow.Execute(async repo =>
                    {
                        var status = (await repo.GetJobForUpdateAsync(_site, after.JobId).ConfigureAwait(false))?.status;
                        if (status == null)
                        {
                            await repo.InsertJobAsync(row).ConfigureAwait(false);
                        }
                        else if (status is "Completed" or "Cancelled")
                        {
                            await repo.OverwriteFinishedJobAsync(row).ConfigureAwait(false);
                        }
                        else
                        {
                            throw new InvalidOperationException($"作业 {after.JobId} 在库里已存在且未结束（{status}）");
                        }
                    }).ConfigureAwait(false);
                    _mem.PublishSnapshot();
                }
                catch
                {
                    _mem.Remove(job.JobId);
                    throw;
                }
            }
            finally
            {
                _tx.Release();
            }
        }

        public async Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                var before = _mem.GetWorking(jobId);
                var r = _mem.TryClaim(jobId, expectedVersion, rmsId, nowTick);
                if (!r.Success || before == null) return r;
                var err = await CommitAsync(before).ConfigureAwait(false);
                return err == null ? r : new ClaimResult(false, $"认领落库失败：{err}");
            }
            finally
            {
                _tx.Release();
            }
        }

        public async Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                var before = _mem.GetWorking(jobId);
                return before != null && _mem.Transition(jobId, claimVersion, from, to, nowTick, mutate)
                    && await CommitAsync(before).ConfigureAwait(false) == null;
            }
            finally
            {
                _tx.Release();
            }
        }

        public async Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                var before = _mem.GetWorking(jobId);
                return before != null && _mem.ReleaseToPool(jobId, claimVersion, nowTick, reason)
                    && await CommitAsync(before).ConfigureAwait(false) == null;
            }
            finally
            {
                _tx.Release();
            }
        }

        public async Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                var before = _mem.GetWorking(jobId);
                return before != null && _mem.Complete(jobId, claimVersion, nowTick)
                    && await CommitAsync(before).ConfigureAwait(false) == null;
            }
            finally
            {
                _tx.Release();
            }
        }

        public Task ChargeStartedAsync(JobRecord job, double? soc) =>
            uow.Execute(repo => repo.InsertChargeAsync(_site, job.JobId, job.ClaimedBy ?? 0, job.ChargerCode, DateTime.UtcNow, Percent(soc)));

        public Task ChargeEndedAsync(string jobId, double? soc) =>
            uow.Execute(repo => repo.EndChargeAsync(_site, jobId, DateTime.UtcNow, Percent(soc)));

        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => uow.Execute(repo => repo.AddEvasionStatsAsync(_site, day, rows));

        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => uow.Execute(repo => repo.SetEvasionAdviceAsync(_site, day, rows));

        public async Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) =>
            await uow.Execute(repo => repo.GetEvasionStatsAsync(_site, since)).ConfigureAwait(false);

        private static int? Percent(double? soc) => soc is double s ? (int)Math.Round(Math.Clamp(s, 0, 100)) : null;

        public async Task AppendOutboxAsync(OutboxEvent e)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                var id = Guid.NewGuid();
                long seq = _outboxSeq + 1;
                var now = DateTime.UtcNow;
                var row = ToOutboxRow(id, seq, e, now);
                await uow.Execute(repo => repo.InsertOutboxAsync(row)).ConfigureAwait(false);
                _outboxSeq = seq;
                _pending.Add((id, e));
            }
            finally
            {
                _tx.Release();
            }
        }

        public async Task<IReadOnlyList<OutboxEvent>> DrainOutboxAsync()
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_pending.Count == 0) return Array.Empty<OutboxEvent>();
                var ids = _pending.Select(p => p.Id).ToList();
                try
                {
                    var now = DateTime.UtcNow;
                    await uow.Execute(repo => repo.MarkOutboxPublishedAsync(_site, ids, now)).ConfigureAwait(false);
                }
                catch
                {
                    return Array.Empty<OutboxEvent>();
                }
                var r = _pending.Select(p => p.Event).ToList();
                _pending.Clear();
                return r;
            }
            finally
            {
                _tx.Release();
            }
        }

        // ==================== 提交 / 回滚 ====================

        private async Task<string?> CommitAsync(JobRecord before)
        {
            var events = _mem.DrainOutbox();
            var after = _mem.GetWorking(before.JobId)!;
            var ids = events.Select(_ => Guid.NewGuid()).ToList();
            long seq = _outboxSeq;
            try
            {
                var now = DateTime.UtcNow;
                var row = ToRow(after, now);
                var outboxes = new List<OutboxMsgModel>(events.Count);
                for (int i = 0; i < events.Count; i++)
                    outboxes.Add(ToOutboxRow(ids[i], seq + i + 1, events[i], now));
                await uow.Execute(async repo =>
                {
                    bool ok = await repo.TryUpdateJobVersionAsync(row, before.Version).ConfigureAwait(false);
                    if (!ok) throw new InvalidOperationException($"作业 {before.JobId} 库里版本已不是 {before.Version}（并发写或库被改动）");
                    if (outboxes.Count > 0)
                        await repo.InsertOutboxBatchAsync(outboxes).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _mem.Restore(before);
                return ex.GetBaseException().Message;
            }
            _outboxSeq = seq + events.Count;
            for (int i = 0; i < events.Count; i++) _pending.Add((ids[i], events[i]));
            _mem.PublishSnapshot();
            return null;
        }

        // ==================== 行映射 ====================

        private int Local(int cell) => Map?.LocalOf(cell) ?? cell;
        private int Global(int layer, int local) => Map?.GlobalOf(layer, local) ?? local;

        private static string? Axes(IReadOnlyList<TravelAxis>? axes) => axes == null ? null : string.Join(",", axes.Select(a => ((int)a).ToString()));
        private static IReadOnlyList<TravelAxis>? Axes(string? s) =>
            string.IsNullOrEmpty(s) ? null : s.Split(',').Select(x => (TravelAxis)int.Parse(x)).ToArray();

        private KernelJobModel ToRow(JobRecord j, DateTime now) => new KernelJobModel()
        {
            site_id = _site,
            job_id = j.JobId,
            kind = j.Kind.ToString(),
            status = j.Status.ToString(),
            active = JobRules.IsActive(j.Status),
            priority = j.Priority,
            order_time_utc = DateTime.SpecifyKind(j.OrderTimeUtc, DateTimeKind.Utc),
            pickup_layer = j.Pickup.Layer,
            pickup_cell_idx = Local(j.Pickup.CellIdx),
            pickup_axes = Axes(j.Pickup.AllowedAxes),
            dropoff_layer = j.Dropoff.Layer,
            dropoff_cell_idx = Local(j.Dropoff.CellIdx),
            dropoff_axes = Axes(j.Dropoff.AllowedAxes),
            requirement_json = JsonSerializer.Serialize(j.Requirement ?? new JobRequirement()),
            service_point_key = j.ServicePointKey,
            port_key = j.PortKey,
            lane_json = j.Lane == null ? null : JsonSerializer.Serialize(j.Lane),
            charger_code = j.ChargerCode,
            abortable = j.Abortable,
            preconditions_met = j.PreconditionsMet,
            deadline_utc = Utc(j.DeadlineTick),
            job_version = j.Version,
            claim_version = j.ClaimVersion,
            segment = j.Segment,
            claimed_by = j.ClaimedBy,
            request_id = j.RequestId,
            status_since_utc = Utc(j.StatusSinceTick),
            queued_since_utc = Utc(j.QueuedSinceTick),
            unknown_since_utc = Utc(j.UnknownSinceTick),
            lost_since_utc = Utc(j.LostSinceTick),
            created_at_utc = now,
            updated_at_utc = now,
        };

        private OutboxMsgModel ToOutboxRow(Guid id, long seq, OutboxEvent e, DateTime now) => new OutboxMsgModel()
        {
            outbox_id = id,
            site_id = _site,
            aggregate_type = "Job",
            aggregate_id = e.JobId,
            event_type = e.Kind,
            payload_json = JsonSerializer.Serialize(new { e.ClaimVersion, e.RmsId, e.RequestId, e.Detail }),
            seq = seq,
            created_at_utc = now,
            published_at_utc = null,
            next_retry_utc = null,
            retry_count = 0,
            version = 1,
            updated_at_utc = now,
        };

        private JobRecord FromRow(KernelJobModel r)
        {
            var def = new JobRecord
            {
                JobId = r.job_id,
                Kind = Enum.Parse<IntentKind>(r.kind),
                Pickup = new PoseGoal(r.pickup_layer, Global(r.pickup_layer, r.pickup_cell_idx), Axes(r.pickup_axes)),
                Dropoff = new PoseGoal(r.dropoff_layer, Global(r.dropoff_layer, r.dropoff_cell_idx), Axes(r.dropoff_axes)),
                Priority = r.priority,
                OrderTimeUtc = DateTime.SpecifyKind(r.order_time_utc, DateTimeKind.Utc),
                DeadlineTick = Tick(r.deadline_utc),
                Requirement = JsonSerializer.Deserialize<JobRequirement>(r.requirement_json) ?? new JobRequirement(),
                ServicePointKey = r.service_point_key,
                PortKey = r.port_key,
                Lane = string.IsNullOrEmpty(r.lane_json) ? null : JsonSerializer.Deserialize<JobLaneRef>(r.lane_json),
                ChargerCode = r.charger_code,
                Abortable = r.abortable,
                PreconditionsMet = r.preconditions_met,
            };
            return JobRecord.Rehydrate(
                def,
                Enum.Parse<JobStatus>(r.status),
                r.job_version,
                r.claim_version,
                r.segment,
                r.claimed_by,
                r.request_id,
                Tick(r.status_since_utc) ?? 0,
                Tick(r.queued_since_utc),
                Tick(r.unknown_since_utc),
                Tick(r.lost_since_utc));
        }

        private static OutboxEvent FromOutbox(OutboxMsgModel o)
        {
            using var doc = JsonDocument.Parse(o.payload_json);
            var p = doc.RootElement;
            long cv = p.TryGetProperty("ClaimVersion", out var a) ? a.GetInt64() : 0;
            int? rms = p.TryGetProperty("RmsId", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetInt32() : null;
            string? req = p.TryGetProperty("RequestId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            string detail = p.TryGetProperty("Detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
            return new OutboxEvent(o.event_type, o.aggregate_id, cv, rms, req, detail);
        }
    }
}
