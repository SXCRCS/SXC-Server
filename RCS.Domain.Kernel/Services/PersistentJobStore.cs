using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 作业库：状态怎么变由 JobStateMachine 判断，变完立刻写库，写成功才对外发布。
    /// 读的是已发布的快照，不加锁，也不等写库。一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentJobStore(IBackgroundWorkUnit<IKernelJobRepository> uow, KernelOptions options) : IPersistentJobStore
    {
        private readonly string _site = options.SiteId;
        private readonly SemaphoreSlim _tx = new(1, 1);
        private JobStateMachine _mem = new(options.SiteId);
        private long _outboxSeq;
        private Func<int, DateTime>? _utcOfTick;
        private Func<DateTime, int>? _tickOfUtc;

        public SiteMap? Map { get; private set; }

        /// <summary>绑定本会话的地图，只能绑一次；地图、拍号换算、内存作业和出箱序号都只属于本会话</summary>
        public void Bind(SiteMap map)
        {
            if (Map != null) throw new InvalidOperationException("作业库已绑定过会话，不能重复绑定");
            Map = map;
        }

        public void BindClock(Func<int, DateTime> utcOfTick, Func<DateTime, int> tickOfUtc)
        {
            _utcOfTick = utcOfTick ?? throw new ArgumentNullException(nameof(utcOfTick));
            _tickOfUtc = tickOfUtc ?? throw new ArgumentNullException(nameof(tickOfUtc));
        }

        private DateTime TimeOf(int tick) => (_utcOfTick ?? throw new InvalidOperationException("作业库未绑定拍号换算（BindClock）"))(tick);
        private DateTime? TimeOf(int? tick) => tick is int t ? TimeOf(t) : null;
        private int TickOf(DateTime utc) => (_tickOfUtc ?? throw new InvalidOperationException("作业库未绑定拍号换算（BindClock）"))(Utc(utc));
        private int? TickOf(DateTime? utc) => utc is DateTime u ? TickOf(u) : null;

        /// <summary>写操作一个一个来</summary>
        private async Task<T> LockedAsync<T>(Func<Task<T>> work)
        {
            await _tx.WaitAsync().ConfigureAwait(false);
            try
            {
                return await work().ConfigureAwait(false);
            }
            finally
            {
                _tx.Release();
            }
        }

        // ==================== 加载 ====================

        public Task<int> LoadAsync() => LockedAsync(async () =>
        {
            var (rows, maxSeq) = await uow.Execute(async repo =>
            (
                await repo.GetActiveJobsAsync(_site).ConfigureAwait(false),
                await repo.GetMaxOutboxSeqAsync(_site).ConfigureAwait(false)
            )).ConfigureAwait(false);
            var mem = new JobStateMachine(_site);
            foreach (var r in rows) mem.Restore(FromRow(r));
            mem.PublishSnapshot();
            _mem = mem;
            _outboxSeq = maxSeq;
            return rows.Count;
        });

        public async Task<IReadOnlyDictionary<int, int>> LoadChargeCountsAsync()
        {
            var since = DateTime.UtcNow.AddDays(-90);
            var rows = await uow.Execute(repo => repo.GetCompletedChargingJobsAsync(_site, since)).ConfigureAwait(false);
            return rows.Where(r => r.claimed_by != null).GroupBy(r => r.claimed_by!.Value).ToDictionary(g => g.Key,
                g => g.OrderByDescending(r => r.updated_at_utc).TakeWhile(r => !JobRules.IsFullChargeJob(r.job_id)).Count());
        }

        // ==================== 读（已发布的快照） ====================

        public IReadOnlyList<JobRecord> All() => _mem.AllSnapshot();

        public JobRecord? Get(string jobId) => _mem.GetSnapshot(jobId);

        // ==================== 写（写库成功后再发布快照） ====================

        public Task AddAsync(JobRecord job) => LockedAsync(async () =>
        {
            var before = _mem.GetWorking(job.JobId);
            _mem.Add(job);
            var after = _mem.GetWorking(job.JobId)!;
            try
            {
                var now = DateTime.UtcNow;
                await uow.Execute(async repo =>
                {
                    var old = await repo.GetJobForUpdateAsync(_site, after.JobId).ConfigureAwait(false);
                    if (old == null)
                    {
                        // 旧作业已转历史：认领版本接着往上加，不会撞上旧认领的关闭记录
                        after.ClaimVersion = Math.Max(after.ClaimVersion, await repo.GetArchivedClaimVersionAsync(_site, after.JobId).ConfigureAwait(false));
                        await repo.InsertJobAsync(ToRow(after, now)).ConfigureAwait(false);
                    }
                    else if (old.status is "Completed" or "Cancelled")
                    {
                        // 重启后内存里没有旧作业，认领版本以库里的为准接着往上加
                        after.ClaimVersion = old.claim_version;
                        await repo.OverwriteFinishedJobAsync(ToRow(after, now)).ConfigureAwait(false);
                    }
                    else if (old.status == "New")
                    {
                        after = FromRow(old);   // 上次建作业其实写成了，只是回复丢了：接着用库里那条
                    }
                    else
                    {
                        throw new InvalidOperationException($"作业 {after.JobId} 在库里已存在且未结束（{old.status}）");
                    }
                }, replayable: true).ConfigureAwait(false);   // 可能与定时归档撞上死锁，自动重放
                _mem.Restore(after);
                _mem.PublishSnapshot();
                return true;
            }
            catch
            {
                if (before == null) _mem.Remove(job.JobId); else _mem.Restore(before);
                throw;
            }
        });

        public Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick) => LockedAsync(async () =>
        {
            var before = _mem.GetWorking(jobId);
            var r = _mem.TryClaim(jobId, expectedVersion, rmsId, nowTick);
            if (!r.Success || before == null) return r;
            var err = await CommitAsync(before).ConfigureAwait(false);
            return err == null ? r : new ClaimResult(false, $"认领落库失败：{err}");
        });

        public Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null) =>
            ChangeAsync(jobId, () => _mem.Transition(jobId, claimVersion, from, to, nowTick, mutate));

        public Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason) =>
            ChangeAsync(jobId, () => _mem.ReleaseToPool(jobId, claimVersion, nowTick, reason));

        public Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick) =>
            ChangeAsync(jobId, () => _mem.Complete(jobId, claimVersion, nowTick));

        /// <summary>改一条作业并写库；作业不在内存、状态不允许改、写库失败都返回 false</summary>
        private Task<bool> ChangeAsync(string jobId, Func<bool> change) => LockedAsync(async () =>
        {
            var before = _mem.GetWorking(jobId);
            return before != null && change() && await CommitAsync(before).ConfigureAwait(false) == null;
        });

        public Task ChargeStartedAsync(JobRecord job, double? soc) =>
            uow.Execute(repo => repo.InsertChargeAsync(_site, job.JobId, job.ClaimedBy ?? 0, job.ChargerCode, DateTime.UtcNow, Percent(soc)));

        public Task ChargeEndedAsync(string jobId, double? soc) =>
            uow.Execute(repo => repo.EndChargeAsync(_site, jobId, DateTime.UtcNow, Percent(soc)));

        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => uow.Execute(repo => repo.AddEvasionStatsAsync(_site, day, rows));

        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => uow.Execute(repo => repo.SetEvasionAdviceAsync(_site, day, rows));

        public async Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) =>
            await uow.Execute(repo => repo.GetEvasionStatsAsync(_site, since)).ConfigureAwait(false);

        private static int? Percent(double? soc) => soc is double s ? (int)Math.Round(Math.Clamp(s, 0, 100)) : null;

        public Task AppendOutboxAsync(OutboxEvent e) => LockedAsync(async () =>
        {
            var row = ToOutboxRow(_outboxSeq + 1, e, DateTime.UtcNow);
            await uow.Execute(repo => repo.InsertOutboxAsync(row)).ConfigureAwait(false);
            return _outboxSeq = row.seq;
        });

        // ==================== 提交 / 回滚 ====================

        private async Task<string?> CommitAsync(JobRecord before)
        {
            var events = _mem.DrainOutbox();
            var after = _mem.GetWorking(before.JobId)!;
            long seq = _outboxSeq;
            try
            {
                var now = DateTime.UtcNow;
                var row = ToRow(after, now);
                var outboxes = events.Select((e, i) => ToOutboxRow(seq + i + 1, e, now)).ToList();
                await uow.Execute(async repo =>
                {
                    bool ok = await repo.TryUpdateJobVersionAsync(row, before.Version).ConfigureAwait(false);
                    if (!ok) throw new InvalidOperationException($"作业 {before.JobId} 库里版本已不是 {before.Version}（并发写或库被改动）");
                    if (outboxes.Count > 0)
                        await repo.InsertOutboxBatchAsync(outboxes).ConfigureAwait(false);
                }, replayable: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 可能其实写成了、只是回复丢了（断网、超时）：重读这一行，和内存对不上就以库为准，否则以后每次写都会版本不符
                var saved = await ReadBackAsync(before.JobId).ConfigureAwait(false);
                bool changed = saved is not null && saved.Version != before.Version;
                _mem.Restore(changed ? saved! : before);
                if (changed) _mem.PublishSnapshot();
                if (!changed || !KeyOf(saved!).Equals(KeyOf(after))) return ex.GetBaseException().Message;
            }
            _outboxSeq = seq + events.Count;
            _mem.PublishSnapshot();
            return null;
        }

        /// <summary>重读库里的作业；读不到（库还没恢复）返回 null，下一次写时再对</summary>
        private async Task<JobRecord?> ReadBackAsync(string jobId)
        {
            KernelJobModel? row;
            try { row = await uow.Execute(repo => repo.GetJobForUpdateAsync(_site, jobId)).ConfigureAwait(false); }
            catch { return null; }
            return row == null ? null : FromRow(row);
        }

        /// <summary>两条作业记录是不是同一次写的结果</summary>
        private static object KeyOf(JobRecord j) => (j.Version, j.Status, j.ClaimVersion, j.Segment, j.ClaimedBy, j.RequestId, j.Priority, j.Dropoff.CellIdx);

        // ==================== 行映射 ====================

        private static string? Axes(IReadOnlyList<TravelAxis>? axes) => axes == null ? null : string.Join(",", axes.Select(a => ((int)a).ToString()));
        private static IReadOnlyList<TravelAxis>? Axes(string? s) =>
            string.IsNullOrEmpty(s) ? null : s.Split(',').Select(x => (TravelAxis)int.Parse(x)).ToArray();

        // 这一列内核不用，但表里不能为空，固定写这个值
        private const string NoRequirement = """{"LoadKg":0,"ForkKind":null}""";

        private KernelJobModel ToRow(JobRecord j, DateTime now) => new KernelJobModel()
        {
            site_id = _site,
            job_id = j.JobId,
            kind = j.Kind.ToString(),
            status = j.Status.ToString(),
            active = JobRules.IsActive(j.Status),
            priority = j.Priority,
            order_time_utc = Utc(j.OrderTimeUtc),
            pickup_layer = j.Pickup.Layer,
            pickup_cell_idx = Map.Local(j.Pickup.CellIdx),
            pickup_axes = Axes(j.Pickup.AllowedAxes),
            dropoff_layer = j.Dropoff.Layer,
            dropoff_cell_idx = Map.Local(j.Dropoff.CellIdx),
            dropoff_axes = Axes(j.Dropoff.AllowedAxes),
            requirement_json = NoRequirement,
            charger_code = j.ChargerCode,
            abortable = j.Abortable,
            preconditions_met = j.PreconditionsMet,
            job_version = j.Version,
            claim_version = j.ClaimVersion,
            segment = j.Segment,
            claimed_by = j.ClaimedBy,
            request_id = j.RequestId,
            status_since_utc = TimeOf(j.StatusSinceTick),
            queued_since_utc = TimeOf(j.QueuedSinceTick),
            unknown_since_utc = TimeOf(j.UnknownSinceTick),
            lost_since_utc = TimeOf(j.LostSinceTick),
            created_at_utc = now,
            updated_at_utc = now,
        };

        private OutboxMsgModel ToOutboxRow(long seq, OutboxEvent e, DateTime now) => new OutboxMsgModel()
        {
            outbox_id = Guid.NewGuid(),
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
                Kind = Parse<IntentKind>(r.kind),
                Pickup = new PoseGoal(r.pickup_layer, Map.Global(r.pickup_layer, r.pickup_cell_idx), Axes(r.pickup_axes)),
                Dropoff = new PoseGoal(r.dropoff_layer, Map.Global(r.dropoff_layer, r.dropoff_cell_idx), Axes(r.dropoff_axes)),
                Priority = r.priority,
                OrderTimeUtc = Utc(r.order_time_utc),
                ChargerCode = r.charger_code,
                Abortable = r.abortable,
                PreconditionsMet = r.preconditions_met,
            };
            return JobRecord.Rehydrate(
                def,
                Parse<JobStatus>(r.status),
                r.job_version,
                r.claim_version,
                r.segment,
                r.claimed_by,
                r.request_id,
                TickOf(r.status_since_utc) ?? 0,
                TickOf(r.queued_since_utc),
                TickOf(r.unknown_since_utc),
                TickOf(r.lost_since_utc));
        }
    }
}
