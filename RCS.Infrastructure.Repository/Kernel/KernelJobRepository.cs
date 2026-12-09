using Dapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using static Kean.Infrastructure.Repository.Kernel.KernelStoreMapping;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：调度内核作业库的数据库实现（IJobStore，线 E-2；2026-12-08 用户选定 kernel_job 表）：写穿 + 内存镜像。
    /// shk：① 判定语义完全复用 InMemoryJobStore（CAS 认领、每车唯一活动认领、服务点互斥、口票据、条件迁移、回池、完成），本类不重写一遍；
    /// shk：② 每次迁移在作业库锁内同步写库（一个短事务：kernel_job 按 job_version 条件更新 + outbox_msg 插入），写库失败把内存还原到迁移前并返回失败
    /// shk：（认领失败 = 本轮不派、下轮重试；新增作业失败上抛）；③ IJobStore 是同步接口、只在派车执行器线程调用（不在内核单写者线程上），同步写库不卡内核循环；
    /// shk：④ 格存 (层, 本层格号)，计时存 UTC（拍号原点每次启动重置）；⑤ 启动 Load 只取未结束作业与未消费出箱；
    /// shk：⑥ 充电作业号（CHG-车-拍-序号）跨重启可能与库里已结束的旧行同号：旧行已结束则整行覆盖，未结束则与内存一致按"已存在"拒绝【迁移方案§2.3.12 E-2】
    /// </summary>
    public sealed class KernelJobRepository(IServiceScopeFactory scopes, KernelOptions options) : IPersistentJobStore, IMapBoundStore
    {
        private readonly string _site = options.SiteId;
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);
        private readonly object _tx = new();
        private InMemoryJobStore _mem = new(options.SiteId);
        private readonly List<(Guid Id, OutboxEvent Event)> _pending = new();
        private long _outboxSeq;
        private Func<int, DateTime> _utcOfTick;
        private Func<DateTime, int> _tickOfUtc;

        /// <summary>shk：地图几何（全局格号 ↔ (层, 本层格号)）；null = 单层恒等换算</summary>
        public SiteMap Map { get; private set; }

        /// <summary>shk：绑定地图（IMapBoundStore）；作业只用几何【迁移方案§2.3.12 E-2】</summary>
        public void BindMap(SiteMap map, long buildId, long configVersion) => Map = map;

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IPersistentJobStore.BindClock 方法
         */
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

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IPersistentJobStore.Load 方法
         */
        public int Load()
        {
            lock (_tx)
            {
                List<kernel_job> rows = null;
                List<outbox_msg> outbox = null;
                long maxSeq = 0;
                Run((cn, tx) =>
                {
                    rows = cn.Query<kernel_job>(Cmd("SELECT * FROM dbo.kernel_job WHERE site_id = @s AND status NOT IN ('Completed', 'Cancelled')", new { s = _site }, tx)).ToList();
                    outbox = cn.Query<outbox_msg>(Cmd("SELECT * FROM dbo.outbox_msg WHERE site_id = @s AND aggregate_type = 'Job' AND published_at_utc IS NULL ORDER BY seq", new { s = _site }, tx)).ToList();
                    maxSeq = cn.ExecuteScalar<long>(Cmd("SELECT ISNULL(MAX(seq), 0) FROM dbo.outbox_msg WHERE site_id = @s", new { s = _site }, tx));
                });
                var mem = new InMemoryJobStore(_site);
                foreach (var r in rows) mem.Restore(FromRow(r));
                _mem = mem;
                _pending.Clear();
                foreach (var o in outbox) _pending.Add((o.outbox_id, FromOutbox(o)));
                _outboxSeq = maxSeq;
                return rows.Count;
            }
        }

        // ==================== 读（内存镜像） ====================

        public IReadOnlyList<JobRecord> All() { lock (_tx) return _mem.All(); }

        public JobRecord Get(string jobId) { lock (_tx) return _mem.Get(jobId); }

        public IReadOnlyDictionary<string, int> PortRemaining() { lock (_tx) return _mem.PortRemaining(); }

        // ==================== 写（写穿） ====================

        /// <summary>shk：新增作业：先进内存（重复照常抛异常），再写库；写库失败撤销内存并上抛【迁移方案§2.3.12 E-2】</summary>
        public void Add(JobRecord job)
        {
            lock (_tx)
            {
                _mem.Add(job);
                var after = _mem.Get(job.JobId);
                try
                {
                    Run((cn, tx) => Insert(cn, tx, after));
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
                if (!r.Success) return r;
                var err = Commit(before);
                return err == null ? r : new ClaimResult(false, $"认领落库失败：{err}");
            }
        }

        public bool Transition(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord> mutate = null)
        {
            lock (_tx)
            {
                var before = _mem.Get(jobId);
                return _mem.Transition(jobId, claimVersion, from, to, nowTick, mutate) && Commit(before) == null;
            }
        }

        public bool ReleaseToPool(string jobId, long claimVersion, int nowTick, string reason)
        {
            lock (_tx)
            {
                var before = _mem.Get(jobId);
                return _mem.ReleaseToPool(jobId, claimVersion, nowTick, reason) && Commit(before) == null;
            }
        }

        public bool Complete(string jobId, long claimVersion, int nowTick)
        {
            lock (_tx)
            {
                var before = _mem.Get(jobId);
                return _mem.Complete(jobId, claimVersion, nowTick) && Commit(before) == null;
            }
        }

        /// <summary>shk：追加业务事件：同步写出箱，写库失败上抛（事件不能悄悄丢）【迁移方案§2.3.12 E-2】</summary>
        public void AppendOutbox(OutboxEvent e)
        {
            lock (_tx)
            {
                var id = Guid.NewGuid();
                long seq = _outboxSeq + 1;
                Run((cn, tx) => InsertOutbox(cn, tx, id, seq, e));
                _outboxSeq = seq;
                _pending.Add((id, e));
            }
        }

        /// <summary>
        /// shk：取走待消费事件并在库里标记已消费；标记失败则本次不交出（留在待消费里下次再取），保证不丢（消费方按作业号 + 认领版本幂等）【迁移方案§2.3.12 E-2】
        /// </summary>
        public IReadOnlyList<OutboxEvent> DrainOutbox()
        {
            lock (_tx)
            {
                if (_pending.Count == 0) return Array.Empty<OutboxEvent>();
                var ids = _pending.Select(p => p.Id).ToList();
                try
                {
                    var now = DateTime.UtcNow;
                    Run((cn, tx) => cn.Execute(Cmd(
                        "UPDATE dbo.outbox_msg SET published_at_utc = @now, version = version + 1, updated_at_utc = @now WHERE site_id = @s AND outbox_id IN @ids",
                        new { s = _site, now, ids }, tx)));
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

        /// <summary>
        /// shk：内存迁移已成功后落库：kernel_job 按迁移前版本条件更新 + 本次产生的出箱事件，同一事务；
        /// shk：失败（异常或条件更新影响 0 行）→ 内存还原为迁移前、丢弃本次事件，返回原因；成功返回 null【迁移方案§2.3.12 E-2】
        /// </summary>
        private string Commit(JobRecord before)
        {
            var events = _mem.DrainOutbox();
            var after = _mem.Get(before.JobId);
            var ids = events.Select(_ => Guid.NewGuid()).ToList();
            long seq = _outboxSeq;
            try
            {
                Run((cn, tx) =>
                {
                    int n = cn.Execute(Cmd(UpdateSql, Row(after, before.Version), tx));
                    if (n != 1) throw new InvalidOperationException($"作业 {before.JobId} 库里版本已不是 {before.Version}（并发写或库被改动）");
                    for (int i = 0; i < events.Count; i++) InsertOutbox(cn, tx, ids[i], seq + i + 1, events[i]);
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

        /// <summary>shk：一次短事务：开作用域取 IDefaultDb（首次访问 Context 开事务），成功 Save 提交，异常 Flush 回滚后上抛</summary>
        private void Run(Action<IDbConnection, IDbTransaction> body)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
            try
            {
                var ctx = db.Context;
                body(ctx.Connection, ctx.Transaction);
                db.Save();
            }
            catch
            {
                db.Flush();
                throw;
            }
        }

        private CommandDefinition Cmd(string sql, object param, IDbTransaction tx) => new(sql, Args(param), tx, _timeoutSec);   // shk：DateTime 按 DateTime2 传

        // ==================== 行映射 ====================

        private const string Columns =
            "kind, status, active, priority, order_time_utc, pickup_layer, pickup_cell_idx, pickup_axes, dropoff_layer, dropoff_cell_idx, dropoff_axes, " +
            "requirement_json, service_point_key, port_key, lane_json, charger_code, abortable, preconditions_met, deadline_utc, job_version, claim_version, segment, " +
            "claimed_by, request_id, status_since_utc, queued_since_utc, unknown_since_utc, lost_since_utc";

        private static readonly string SetList = string.Join(", ", Columns.Split(',').Select(c => c.Trim()).Select(c => $"{c} = @{c}"));

        // shk：迁移：按迁移前版本条件更新（CAS）
        private static readonly string UpdateSql =
            $"UPDATE dbo.kernel_job SET {SetList}, updated_at_utc = @now WHERE site_id = @site_id AND job_id = @job_id AND job_version = @expected";

        // shk：同号重用：只覆盖已结束的旧行
        private static readonly string OverwriteSql =
            $"UPDATE dbo.kernel_job SET {SetList}, created_at_utc = @now, updated_at_utc = @now WHERE site_id = @site_id AND job_id = @job_id AND status IN ('Completed', 'Cancelled')";

        /// <summary>
        /// shk：新增：库里没有 → 插入；有且已结束（Completed / Cancelled）→ 整行覆盖（同号重用）；有且未结束 → 拒绝（内存里却没有，说明库被别的实例改过）
        /// </summary>
        private void Insert(IDbConnection cn, IDbTransaction tx, JobRecord j)
        {
            var row = Row(j, 0);
            var status = cn.ExecuteScalar<string>(Cmd(
                "SELECT status FROM dbo.kernel_job WITH (UPDLOCK, HOLDLOCK) WHERE site_id = @site_id AND job_id = @job_id", row, tx));
            if (status == null)
            {
                cn.Execute(Cmd($"INSERT INTO dbo.kernel_job (site_id, job_id, {Columns}, created_at_utc, updated_at_utc) " +
                               $"VALUES (@site_id, @job_id, {string.Join(", ", Columns.Split(',').Select(c => "@" + c.Trim()))}, @now, @now)", row, tx));
            }
            else if (status is "Completed" or "Cancelled")
            {
                cn.Execute(Cmd(OverwriteSql, row, tx));
            }
            else
            {
                throw new InvalidOperationException($"作业 {j.JobId} 在库里已存在且未结束（{status}）");
            }
        }

        private void InsertOutbox(IDbConnection cn, IDbTransaction tx, Guid id, long seq, OutboxEvent e)
        {
            var now = DateTime.UtcNow;
            var payload = JsonSerializer.Serialize(new { e.ClaimVersion, e.RmsId, e.RequestId, e.Detail });
            cn.Execute(Cmd(
                "INSERT INTO dbo.outbox_msg (outbox_id, site_id, aggregate_type, aggregate_id, event_type, payload_json, seq, created_at_utc, published_at_utc, next_retry_utc, retry_count, version, updated_at_utc) " +
                "VALUES (@id, @s, 'Job', @job, @kind, @payload, @seq, @now, NULL, NULL, 0, 1, @now)",
                new { id, s = _site, job = e.JobId, kind = e.Kind, payload, seq, now }, tx));
        }

        private int Local(int cell) => Map?.LocalOf(cell) ?? cell;
        private int Global(int layer, int local) => Map?.GlobalOf(layer, local) ?? local;

        private static string Axes(IReadOnlyList<TravelAxis> axes) => axes == null ? null : string.Join(",", axes.Select(a => ((int)a).ToString()));
        private static IReadOnlyList<TravelAxis> Axes(string s) =>
            string.IsNullOrEmpty(s) ? null : s.Split(',').Select(x => (TravelAxis)int.Parse(x)).ToArray();

        /// <summary>shk：作业 → 行参数（expected = 条件更新要求的库里版本）</summary>
        private object Row(JobRecord j, long expected) => new
        {
            site_id = _site, job_id = j.JobId, expected, now = DateTime.UtcNow,
            kind = j.Kind.ToString(), status = j.Status.ToString(), active = InMemoryJobStore.IsActive(j.Status),
            priority = j.Priority, order_time_utc = DateTime.SpecifyKind(j.OrderTimeUtc, DateTimeKind.Utc),
            pickup_layer = j.Pickup.Layer, pickup_cell_idx = Local(j.Pickup.CellIdx), pickup_axes = Axes(j.Pickup.AllowedAxes),
            dropoff_layer = j.Dropoff.Layer, dropoff_cell_idx = Local(j.Dropoff.CellIdx), dropoff_axes = Axes(j.Dropoff.AllowedAxes),
            requirement_json = JsonSerializer.Serialize(j.Requirement ?? new JobRequirement()),
            service_point_key = j.ServicePointKey, port_key = j.PortKey,
            lane_json = j.Lane == null ? null : JsonSerializer.Serialize(j.Lane),
            charger_code = j.ChargerCode, abortable = j.Abortable, preconditions_met = j.PreconditionsMet,
            deadline_utc = Utc(j.DeadlineTick), job_version = j.Version, claim_version = j.ClaimVersion, segment = j.Segment,
            claimed_by = j.ClaimedBy, request_id = j.RequestId,
            status_since_utc = (DateTime?)Utc(j.StatusSinceTick), queued_since_utc = Utc(j.QueuedSinceTick),
            unknown_since_utc = Utc(j.UnknownSinceTick), lost_since_utc = Utc(j.LostSinceTick),
        };

        /// <summary>shk：行 → 作业（定义字段 + 经 JobRecord.Rehydrate 还原状态字段）</summary>
        private JobRecord FromRow(kernel_job r)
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
            return JobRecord.Rehydrate(def, Enum.Parse<JobStatus>(r.status), r.job_version, r.claim_version, r.segment, r.claimed_by, r.request_id,
                Tick(r.status_since_utc) ?? 0, Tick(r.queued_since_utc), Tick(r.unknown_since_utc), Tick(r.lost_since_utc));
        }

        private static OutboxEvent FromOutbox(outbox_msg o)
        {
            using var doc = JsonDocument.Parse(o.payload_json);
            var p = doc.RootElement;
            long cv = p.TryGetProperty("ClaimVersion", out var a) ? a.GetInt64() : 0;
            int? rms = p.TryGetProperty("RmsId", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetInt32() : null;
            string req = p.TryGetProperty("RequestId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            string detail = p.TryGetProperty("Detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : "";
            return new OutboxEvent(o.event_type, o.aggregate_id, cv, rms, req, detail);
        }
    }
}
