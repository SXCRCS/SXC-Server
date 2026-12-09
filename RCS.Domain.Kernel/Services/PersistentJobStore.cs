using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 调度内核作业库的写穿存储服务（IPersistentJobStore + IJobStore + IMapBoundStore）：
/// 复用 InMemoryJobStore 的锁内判定与状态迁移语义，每次变更同步经 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 写穿至 IKernelJobRepository。
/// </summary>
public sealed class PersistentJobStore(IBackgroundWorkUnit uow, KernelOptions options) : IPersistentJobStore, IMapBoundStore
{
    private readonly string _site = options.SiteId;
    private readonly object _tx = new();
    private InMemoryJobStore _mem = new(options.SiteId);
    private readonly List<(Guid Id, OutboxEvent Event)> _pending = new();
    private long _outboxSeq;
    private Func<int, DateTime>? _utcOfTick;
    private Func<DateTime, int>? _tickOfUtc;

    public SiteMap? Map { get; private set; }

    public void BindMap(SiteMap map, long buildId, long configVersion) => Map = map;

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

    public int Load()
    {
        lock (_tx)
        {
            List<KernelJobRowModel> rows = null!;
            List<OutboxMsgRowModel> outbox = null!;
            long maxSeq = 0;
            uow.ExecuteSync(async sp =>
            {
                var repo = sp.GetRequiredService<IKernelJobRepository>();
                rows = await repo.GetActiveJobsAsync(_site).ConfigureAwait(false);
                outbox = await repo.GetPendingOutboxAsync(_site).ConfigureAwait(false);
                maxSeq = await repo.GetMaxOutboxSeqAsync(_site).ConfigureAwait(false);
            });
            var mem = new InMemoryJobStore(_site);
            foreach (var r in rows) mem.Restore(FromRow(r));
            _mem = mem;
            _pending.Clear();
            foreach (var o in outbox) _pending.Add((o.OutboxId, FromOutbox(o)));
            _outboxSeq = maxSeq;
            return rows.Count;
        }
    }

    // ==================== 读（内存镜像） ====================

    public IReadOnlyList<JobRecord> All() { lock (_tx) return _mem.All(); }

    public JobRecord? Get(string jobId) { lock (_tx) return _mem.Get(jobId); }

    public IReadOnlyDictionary<string, int> PortRemaining() { lock (_tx) return _mem.PortRemaining(); }

    // ==================== 写（写穿） ====================

    public void Add(JobRecord job)
    {
        lock (_tx)
        {
            _mem.Add(job);
            var after = _mem.Get(job.JobId)!;
            try
            {
                var now = DateTime.UtcNow;
                var row = ToRow(after, now);
                uow.ExecuteSync(async sp =>
                {
                    var repo = sp.GetRequiredService<IKernelJobRepository>();
                    var status = (await repo.GetJobForUpdateAsync(_site, after.JobId).ConfigureAwait(false))?.Status;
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
                });
            }
            catch
            {
                _mem.Remove(job.JobId);
                throw;
            }
        }
    }

    public ClaimResult TryClaim(string jobId, long expectedVersion, int rmsId, int nowTick)
    {
        lock (_tx)
        {
            var before = _mem.Get(jobId);
            var r = _mem.TryClaim(jobId, expectedVersion, rmsId, nowTick);
            if (!r.Success || before == null) return r;
            var err = Commit(before);
            return err == null ? r : new ClaimResult(false, $"认领落库失败：{err}");
        }
    }

    public bool Transition(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null)
    {
        lock (_tx)
        {
            var before = _mem.Get(jobId);
            return before != null && _mem.Transition(jobId, claimVersion, from, to, nowTick, mutate) && Commit(before) == null;
        }
    }

    public bool ReleaseToPool(string jobId, long claimVersion, int nowTick, string reason)
    {
        lock (_tx)
        {
            var before = _mem.Get(jobId);
            return before != null && _mem.ReleaseToPool(jobId, claimVersion, nowTick, reason) && Commit(before) == null;
        }
    }

    public bool Complete(string jobId, long claimVersion, int nowTick)
    {
        lock (_tx)
        {
            var before = _mem.Get(jobId);
            return before != null && _mem.Complete(jobId, claimVersion, nowTick) && Commit(before) == null;
        }
    }

    public void AppendOutbox(OutboxEvent e)
    {
        lock (_tx)
        {
            var id = Guid.NewGuid();
            long seq = _outboxSeq + 1;
            var now = DateTime.UtcNow;
            var row = ToOutboxRow(id, seq, e, now);
            uow.ExecuteSync(sp => sp.GetRequiredService<IKernelJobRepository>().InsertOutboxAsync(row));
            _outboxSeq = seq;
            _pending.Add((id, e));
        }
    }

    public IReadOnlyList<OutboxEvent> DrainOutbox()
    {
        lock (_tx)
        {
            if (_pending.Count == 0) return Array.Empty<OutboxEvent>();
            var ids = _pending.Select(p => p.Id).ToList();
            try
            {
                var now = DateTime.UtcNow;
                uow.ExecuteSync(sp => sp.GetRequiredService<IKernelJobRepository>().MarkOutboxPublishedAsync(_site, ids, now));
            }
            catch
            {
                return Array.Empty<OutboxEvent>();
            }
            var r = _pending.Select(p => p.Event).ToList();
            _pending.Clear();
            return r;
        }
    }

    // ==================== 提交 / 回滚 ====================

    private string? Commit(JobRecord before)
    {
        var events = _mem.DrainOutbox();
        var after = _mem.Get(before.JobId)!;
        var ids = events.Select(_ => Guid.NewGuid()).ToList();
        long seq = _outboxSeq;
        try
        {
            var now = DateTime.UtcNow;
            var row = ToRow(after, now);
            var outboxes = new List<OutboxMsgRowModel>(events.Count);
            for (int i = 0; i < events.Count; i++)
                outboxes.Add(ToOutboxRow(ids[i], seq + i + 1, events[i], now));
            uow.ExecuteSync(async sp =>
            {
                var repo = sp.GetRequiredService<IKernelJobRepository>();
                bool ok = await repo.TryUpdateJobVersionAsync(row, before.Version).ConfigureAwait(false);
                if (!ok) throw new InvalidOperationException($"作业 {before.JobId} 库里版本已不是 {before.Version}（并发写或库被改动）");
                if (outboxes.Count > 0)
                    await repo.InsertOutboxBatchAsync(outboxes).ConfigureAwait(false);
            });
        }
        catch (Exception ex)
        {
            _mem.Restore(before);
            return ex.GetBaseException().Message;
        }
        _outboxSeq = seq + events.Count;
        for (int i = 0; i < events.Count; i++) _pending.Add((ids[i], events[i]));
        return null;
    }

    // ==================== 行映射 ====================

    private int Local(int cell) => Map?.LocalOf(cell) ?? cell;
    private int Global(int layer, int local) => Map?.GlobalOf(layer, local) ?? local;

    private static string? Axes(IReadOnlyList<TravelAxis>? axes) => axes == null ? null : string.Join(",", axes.Select(a => ((int)a).ToString()));
    private static IReadOnlyList<TravelAxis>? Axes(string? s) =>
        string.IsNullOrEmpty(s) ? null : s.Split(',').Select(x => (TravelAxis)int.Parse(x)).ToArray();

    private KernelJobRowModel ToRow(JobRecord j, DateTime now) => new()
    {
        SiteId = _site,
        JobId = j.JobId,
        Kind = j.Kind.ToString(),
        Status = j.Status.ToString(),
        Active = InMemoryJobStore.IsActive(j.Status),
        Priority = j.Priority,
        OrderTimeUtc = DateTime.SpecifyKind(j.OrderTimeUtc, DateTimeKind.Utc),
        PickupLayer = j.Pickup.Layer,
        PickupCellIdx = Local(j.Pickup.CellIdx),
        PickupAxes = Axes(j.Pickup.AllowedAxes),
        DropoffLayer = j.Dropoff.Layer,
        DropoffCellIdx = Local(j.Dropoff.CellIdx),
        DropoffAxes = Axes(j.Dropoff.AllowedAxes),
        RequirementJson = JsonSerializer.Serialize(j.Requirement ?? new JobRequirement()),
        ServicePointKey = j.ServicePointKey,
        PortKey = j.PortKey,
        LaneJson = j.Lane == null ? null : JsonSerializer.Serialize(j.Lane),
        ChargerCode = j.ChargerCode,
        Abortable = j.Abortable,
        PreconditionsMet = j.PreconditionsMet,
        DeadlineUtc = Utc(j.DeadlineTick),
        JobVersion = j.Version,
        ClaimVersion = j.ClaimVersion,
        Segment = j.Segment,
        ClaimedBy = j.ClaimedBy,
        RequestId = j.RequestId,
        StatusSinceUtc = Utc(j.StatusSinceTick),
        QueuedSinceUtc = Utc(j.QueuedSinceTick),
        UnknownSinceUtc = Utc(j.UnknownSinceTick),
        LostSinceUtc = Utc(j.LostSinceTick),
        CreatedAtUtc = now,
        UpdatedAtUtc = now,
    };

    private OutboxMsgRowModel ToOutboxRow(Guid id, long seq, OutboxEvent e, DateTime now) => new()
    {
        OutboxId = id,
        SiteId = _site,
        AggregateType = "Job",
        AggregateId = e.JobId,
        EventType = e.Kind,
        PayloadJson = JsonSerializer.Serialize(new { e.ClaimVersion, e.RmsId, e.RequestId, e.Detail }),
        Seq = seq,
        CreatedAtUtc = now,
        PublishedAtUtc = null,
        NextRetryUtc = null,
        RetryCount = 0,
        Version = 1,
        UpdatedAtUtc = now,
    };

    private JobRecord FromRow(KernelJobRowModel r)
    {
        var def = new JobRecord
        {
            JobId = r.JobId,
            Kind = Enum.Parse<IntentKind>(r.Kind),
            Pickup = new PoseGoal(r.PickupLayer, Global(r.PickupLayer, r.PickupCellIdx), Axes(r.PickupAxes)),
            Dropoff = new PoseGoal(r.DropoffLayer, Global(r.DropoffLayer, r.DropoffCellIdx), Axes(r.DropoffAxes)),
            Priority = r.Priority,
            OrderTimeUtc = DateTime.SpecifyKind(r.OrderTimeUtc, DateTimeKind.Utc),
            DeadlineTick = Tick(r.DeadlineUtc),
            Requirement = JsonSerializer.Deserialize<JobRequirement>(r.RequirementJson) ?? new JobRequirement(),
            ServicePointKey = r.ServicePointKey,
            PortKey = r.PortKey,
            Lane = string.IsNullOrEmpty(r.LaneJson) ? null : JsonSerializer.Deserialize<JobLaneRef>(r.LaneJson),
            ChargerCode = r.ChargerCode,
            Abortable = r.Abortable,
            PreconditionsMet = r.PreconditionsMet,
        };
        return JobRecord.Rehydrate(
            def,
            Enum.Parse<JobStatus>(r.Status),
            r.JobVersion,
            r.ClaimVersion,
            r.Segment,
            r.ClaimedBy,
            r.RequestId,
            Tick(r.StatusSinceUtc) ?? 0,
            Tick(r.QueuedSinceUtc),
            Tick(r.UnknownSinceUtc),
            Tick(r.LostSinceUtc));
    }

    private static OutboxEvent FromOutbox(OutboxMsgRowModel o)
    {
        using var doc = JsonDocument.Parse(o.PayloadJson);
        var p = doc.RootElement;
        long cv = p.TryGetProperty("ClaimVersion", out var a) ? a.GetInt64() : 0;
        int? rms = p.TryGetProperty("RmsId", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetInt32() : null;
        string? req = p.TryGetProperty("RequestId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        string detail = p.TryGetProperty("Detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
        return new OutboxEvent(o.EventType, o.AggregateId, cv, rms, req, detail);
    }
}
