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
    /// 作业库：状态怎么变由 JobStateMachine 判断，变完立刻写库，写成功才对外发布这一张单（认领例外：马上发布，没写完时单和车都先算被占）。
    /// 每张单一次只写一份，各写各的。返回的任务到写库有结果才完成，没有等待时限（多久算失败由 SQL 限时定）：拿着锁的调用方不能等它，见 FollowUps。读的是已发布的快照，不加锁，也不等写库。一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentJobStore(IBackgroundWorkUnit<IKernelJobRepository> uow, KernelOptions options) : IPersistentJobStore
    {
        private readonly string _site = options.SiteId;
        private readonly object _lock = new();                                             // 改内存、发序号用，不跨写库
        private readonly Dictionary<string, Task> _saving = new(StringComparer.Ordinal);   // 正在写库的作业
        private readonly Dictionary<string, Task> _records = new(StringComparer.Ordinal);  // 各作业最近一次充电记录的写，先后排队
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

        /// <summary>写库每条 SQL 的上限（秒），0 = 不限</summary>
        private int TimeoutSeconds => (int)Math.Ceiling(Math.Max(0, options.StoreTimeoutMs) / 1000.0);

        /// <summary>开连接是同步的，整个放到线程池；卡住的到点报错</summary>
        private Task<T> WriteAsync<T>(Func<IKernelJobRepository, Task<T>> work) => Task.Run(() => uow.Execute(repo =>
        {
            repo.SetCommandTimeout(TimeoutSeconds);
            return work(repo);
        }, replayable: true));   // 可能与定时归档撞上死锁，自动重放

        // ==================== 加载 ====================

        public async Task<int> LoadAsync()
        {
            var (rows, maxSeq) = await uow.Execute(async repo =>
            (
                await repo.GetActiveJobsAsync(_site).ConfigureAwait(false),
                await repo.GetMaxOutboxSeqAsync(_site).ConfigureAwait(false)
            )).ConfigureAwait(false);
            lock (_lock)
            {
                var mem = new JobStateMachine(_site);
                foreach (var r in rows)
                {
                    bool cancelled = r.status == "Cancelled";   // 业务行还在，由桥接接着取消
                    if (cancelled && Map is { } map && !(map.HasLayer(r.pickup_layer) && map.HasLayer(r.dropoff_layer))) continue;   // 换图前的
                    var job = FromRow(r);
                    if (cancelled) job.StatusSinceTick = TickOf(DateTime.UtcNow);   // 从现在算，取消做完前不会当成早就结束的清掉
                    job.LostSinceTick = null;   // “连着两次查不到请求”重启后重新数，不拿停机前的那次凑数
                    mem.Restore(job);
                    mem.Publish(r.job_id);
                }
                _mem = mem;
                _outboxSeq = maxSeq;
            }
            return rows.Count(r => r.status != "Cancelled");
        }

        public async Task<IReadOnlyDictionary<int, int>> LoadChargeCountsAsync()
        {
            var since = DateTime.UtcNow.AddDays(-90);
            var ends = await uow.Execute(repo => repo.GetChargeEndsAsync(_site, since)).ConfigureAwait(false);
            return ends.GroupBy(e => e.RmsId).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.EndUtc).TakeWhile(e => !(e.Soc >= 100)).Count(e => e.Finished));
        }

        // ==================== 读（已发布的快照） ====================

        public IReadOnlyList<JobRecord> All() => _mem.AllSnapshot();

        public JobRecord? Get(string jobId) => _mem.GetSnapshot(jobId);

        public bool IsSaving(string jobId) { lock (_lock) return _saving.ContainsKey(jobId); }

        public Task WhenSavedAsync(string jobId) { lock (_lock) return _saving.TryGetValue(jobId, out var save) ? Task.WhenAny(save) : Task.CompletedTask; }

        public async Task<IReadOnlyList<string>> DrainAsync()
        {
            List<(string What, Task Write)> left;
            lock (_lock) left = [.. _saving.Select(x => ($"作业 {x.Key}", x.Value)), .. _records.Select(x => ($"作业 {x.Key} 的充电记录", x.Value))];
            var failed = new List<string>();
            foreach (var (what, write) in left)
            {
                try
                {
                    await write.ConfigureAwait(false);
                    if (write is Task<string?> { Result: not null }) failed.Add(what);
                }
                catch { failed.Add(what); }
            }
            return failed;
        }

        // ==================== 写 ====================

        public async Task AddAsync(JobRecord job)
        {
            Task save;
            lock (_lock)
            {
                if (_saving.ContainsKey(job.JobId)) throw new TimeoutException($"作业 {job.JobId} 还在写库");
                var before = _mem.GetWorking(job.JobId);
                _mem.Add(job);
                var after = _mem.GetWorking(job.JobId)!;
                _saving[job.JobId] = save = Task.Run(() => InsertAsync(before, after));
            }
            await save.ConfigureAwait(false);
        }

        private async Task InsertAsync(JobRecord? before, JobRecord after)
        {
            JobRecord? result = before;
            try
            {
                result = await WriteAsync(async repo =>
                {
                    var now = DateTime.UtcNow;
                    var job = after.Clone();
                    var old = await repo.GetJobForUpdateAsync(_site, job.JobId).ConfigureAwait(false);
                    if (old == null)
                    {
                        // 旧作业已转历史：认领版本接着往上加，不会撞上旧认领的关闭记录
                        job.ClaimVersion = Math.Max(job.ClaimVersion, await repo.GetArchivedClaimVersionAsync(_site, job.JobId).ConfigureAwait(false));
                        await repo.InsertJobAsync(ToRow(job, now)).ConfigureAwait(false);
                    }
                    else if (old.status is "Completed" or "Cancelled")
                    {
                        // 重启后内存里没有旧作业，认领版本以库里的为准接着往上加
                        job.ClaimVersion = old.claim_version;
                        await repo.OverwriteFinishedJobAsync(ToRow(job, now)).ConfigureAwait(false);
                    }
                    else if (old.status == "New")
                    {
                        // 以前建过、没派过车，内存里却没有（写成了、回复丢了）：可能是同号的上一张单，内容以这次的为准
                        job.ClaimVersion = old.claim_version;
                        if (!await repo.TryUpdateJobVersionAsync(ToRow(job, now), old.job_version).ConfigureAwait(false)) throw new InvalidOperationException($"作业 {job.JobId} 刚在库里被改动");
                    }
                    else
                    {
                        throw new InvalidOperationException($"作业 {job.JobId} 在库里已存在且未结束（{old.status}）");
                    }
                    return job;
                }).ConfigureAwait(false);
            }
            catch
            {
                // 可能其实写成了、只是回复丢了：重读这一行，就是这次建的按写成算
                if (await ReadBackAsync(after.JobId).ConfigureAwait(false) is not { Status: JobStatus.New } saved || !SameOrder(saved, after)) throw;
                result = saved;
            }
            finally { Settle(after.JobId, result); }
        }

        /// <summary>是不是同一张单（库里的时间只存到毫秒）</summary>
        private static bool SameOrder(JobRecord a, JobRecord b) =>
            (a.Pickup.CellIdx, a.Dropoff.CellIdx) == (b.Pickup.CellIdx, b.Dropoff.CellIdx) && Math.Abs((a.OrderTimeUtc - b.OrderTimeUtc).TotalMilliseconds) <= 1;

        /// <summary>这张单写完了：内存定成 job（为空 = 没建成），发布，放开给下一次改动</summary>
        private void Settle(string jobId, JobRecord? job)
        {
            lock (_lock)
            {
                if (job is null) _mem.Remove(jobId); else _mem.Restore(job);
                _mem.Publish(jobId);
                _saving.Remove(jobId);
            }
        }

        public async Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick)
        {
            ClaimResult? claim = null;
            string? why = await ChangeAsync(jobId, () => (claim = _mem.TryClaim(jobId, expectedVersion, rmsId, nowTick)).Success ? null : claim.Reason, publish: true).ConfigureAwait(false);
            return why == null ? claim! : new ClaimResult(false, why);
        }

        private const string Refused = "现在的状态不能这样改";

        public async Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null) =>
            await ChangeAsync(jobId, () => _mem.Transition(jobId, claimVersion, from, to, nowTick, mutate) ? null : Refused).ConfigureAwait(false) == null;

        public async Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason) =>
            await ChangeAsync(jobId, () => _mem.ReleaseToPool(jobId, claimVersion, nowTick, reason) ? null : Refused).ConfigureAwait(false) == null;

        public async Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick) =>
            await ChangeAsync(jobId, () => _mem.Complete(jobId, claimVersion, nowTick) ? null : Refused).ConfigureAwait(false) == null;

        /// <summary>改一张单并写库。返回没成的原因（不能改的马上返回；没写进库），null = 写成了。publish = 改完马上发布，不等写成</summary>
        private async Task<string?> ChangeAsync(string jobId, Func<string?> change, bool publish = false)
        {
            Task<string?> save;
            lock (_lock)
            {
                if (_saving.ContainsKey(jobId)) return "上一次改动还在写库";
                if (_mem.GetWorking(jobId) is not { } before) return "作业不存在";
                if (change() is { } why) return why;
                var after = _mem.GetWorking(jobId)!;
                // 序号在这里发：同一张单的先后和改动一致；没写成就空着
                var now = DateTime.UtcNow;
                var outbox = _mem.DrainOutbox().Select(e => ToOutboxRow(++_outboxSeq, e, now)).ToList();
                if (publish) _mem.Publish(jobId);
                _saving[jobId] = save = Task.Run(() => CommitAsync(before, after, outbox));
            }
            return await save.ConfigureAwait(false);
        }

        // 充电记录不影响调度，不在这里限时；同一张单的开始、结束先后排队
        public Task ChargeStartedAsync(JobRecord job, double? soc) =>
            RecordAsync(job.JobId, repo => repo.InsertChargeAsync(_site, job.JobId, job.ClaimedBy ?? 0, job.ChargerCode, DateTime.UtcNow, Percent(soc)));

        public Task ChargeEndedAsync(string jobId, double? soc, bool finished) =>
            RecordAsync(jobId, repo => repo.EndChargeAsync(_site, jobId, DateTime.UtcNow, Percent(soc), finished));

        private async Task RecordAsync(string jobId, Func<IKernelJobRepository, Task> write)
        {
            Task mine;
            lock (_lock)
            {
                var prev = _records.GetValueOrDefault(jobId) ?? Task.CompletedTask;
                _records[jobId] = mine = Task.Run(async () =>
                {
                    await Task.WhenAny(prev).ConfigureAwait(false);
                    await WriteAsync(async repo => { await write(repo).ConfigureAwait(false); return true; }).ConfigureAwait(false);
                });
            }
            try { await mine.ConfigureAwait(false); }
            finally { lock (_lock) if (_records.GetValueOrDefault(jobId) == mine) _records.Remove(jobId); }
        }

        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => uow.Execute(repo => repo.AddEvasionStatsAsync(_site, day, rows));

        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => uow.Execute(repo => repo.SetEvasionAdviceAsync(_site, day, rows));

        public async Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) =>
            await uow.Execute(repo => repo.GetEvasionStatsAsync(_site, since)).ConfigureAwait(false);

        private static int? Percent(double? soc) => soc is double s ? (int)Math.Round(Math.Clamp(s, 0, 100)) : null;

        public Task AppendOutboxAsync(OutboxEvent e)
        {
            OutboxMsgModel row;
            lock (_lock) row = ToOutboxRow(++_outboxSeq, e, DateTime.UtcNow);
            return WriteAsync(async repo => { await repo.InsertOutboxAsync(row).ConfigureAwait(false); return true; });
        }

        // ==================== 提交 / 回滚 ====================

        /// <summary>写一张单的改动，写完发布；没写成改回原样。返回没写成的原因</summary>
        private async Task<string?> CommitAsync(JobRecord before, JobRecord after, List<OutboxMsgModel> outbox)
        {
            string? error = null;
            var result = after;
            try
            {
                var row = ToRow(after, DateTime.UtcNow);
                await WriteAsync(async repo =>
                {
                    bool ok = await repo.TryUpdateJobVersionAsync(row, before.Version).ConfigureAwait(false);
                    if (!ok) throw new InvalidOperationException($"作业 {before.JobId} 库里版本已不是 {before.Version}（并发写或库被改动）");
                    if (outbox.Count > 0)
                        await repo.InsertOutboxBatchAsync(outbox).ConfigureAwait(false);
                    return true;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 可能其实写成了、只是回复丢了（断网、超时）：重读这一行，和内存对不上就以库为准，否则以后每次写都会版本不符
                var saved = await ReadBackAsync(before.JobId).ConfigureAwait(false);
                result = saved is not null && saved.Version != before.Version ? saved : before;
                if (!KeyOf(result).Equals(KeyOf(after))) error = "没写进库：" + ex.GetBaseException().Message;
            }
            Settle(before.JobId, result);
            return error;
        }

        /// <summary>重读库里的作业；读不到（库还没恢复）返回 null，下一次写时再对</summary>
        private async Task<JobRecord?> ReadBackAsync(string jobId)
        {
            KernelJobModel? row;
            try { row = await WriteAsync(repo => repo.GetJobForUpdateAsync(_site, jobId)).ConfigureAwait(false); }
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
