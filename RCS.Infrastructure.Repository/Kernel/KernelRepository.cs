using Dapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static Kean.Infrastructure.Repository.Kernel.KernelStoreMapping;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：调度内核存储的数据库实现（IKernelStore，线 B）：整行单车快照 + 单一版本写入 vehicle_runtime，路线写 route / route_step（不可变），
    /// shk：排队 / 续程写 vehicle_intent（Active 槽流转），租约写 lease，操作回执写 kernel_operation，写权在 site_runtime。
    /// shk：实现要点（迁移方案 §2.3.5 / §2.3.8 第六节、v0.4 §10.1 / §10.2）：
    /// shk：① 内核是单例，本类注册为单例，每个写组用 IServiceScopeFactory 开一个作用域取 IDefaultDb：首次访问 Context 自动开事务，Save() 提交，异常 Flush() 回滚；
    /// shk：② 每个写事务开头 site_runtime WITH (UPDLOCK) 校验写权令牌，不是本实例的令牌抛 KernelWriterFencedException（旧实例 / 迟到异步写一律拒绝）；
    /// shk：③ 整行版本规则：快照版本 ≤ 库里版本整组忽略（同版本且操作号相同 = 重试，幂等；不同 = 拒绝）；
    /// shk：④ 同一辆车的写入按调用顺序串行（每车一条任务链），不同车可并行；固定加锁顺序 site_runtime → vehicle_runtime → route → vehicle_intent → lease → kernel_operation；
    /// shk：⑤ 每条 SQL 命令超时 = KernelOptions.StoreTimeoutMs；遇到死锁 1205 用同一操作号重试一次；⑥ 不回调内核【迁移方案§2.3.5】
    /// </summary>
    // shk：同时实现 IMapBoundStore：启动组装发布地图后经接口绑定几何与版本，领域层不认识本类【迁移方案§2.3.12 E-1】
    public sealed class KernelRepository(IServiceScopeFactory scopes, KernelOptions options) : IKernelStore, IMapBoundStore
    {
        private readonly string _site = options.SiteId;
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);
        private long _token;   // shk：本实例取得的写权令牌（0 = 尚未取得，写入一律拒绝）

        /// <summary>shk：当前地图（多层几何：全局格号 ↔ (层, 本层格号)，用户确认 M-2）；null = 单层恒等换算（线 B 行为）。由线 C 地图加载后设置【迁移方案§2.3.10】</summary>
        public SiteMap Map { get; set; }

        /// <summary>shk：地图 / 配置版本（线 C 地图加载接入前为 0，D-4）</summary>
        public long BuildId { get; set; }
        public long ConfigVersion { get; set; }

        /// <summary>shk：绑定地图与版本（IMapBoundStore）；作用逻辑：内核恢复读库前必须先有几何，否则多层格号换算错位【迁移方案§2.3.12 E-1】</summary>
        public void BindMap(SiteMap map, long buildId, long configVersion)
        {
            Map = map;
            BuildId = buildId;
            ConfigVersion = configVersion;
        }

        // ==================== 同车串行 ====================

        private readonly object _chainLock = new();
        private readonly Dictionary<int, Task> _tails = new();

        /// <summary>shk：同一辆车的写入按调用顺序串行：新任务接在该车上一条任务之后（前一条成败不影响后一条执行，结果各自返回）【迁移方案§2.3.5】</summary>
        private Task Enqueue(int rmsId, Func<Task> work)
        {
            lock (_chainLock)
            {
                var prev = _tails.TryGetValue(rmsId, out var t) ? t : Task.CompletedTask;
                var next = Chain(prev, work);
                _tails[rmsId] = next;
                return next;
            }
        }

        private static async Task Chain(Task prev, Func<Task> work)
        {
            try { await prev.ConfigureAwait(false); } catch { /* shk：前一条的失败已由它自己的调用方处理 */ }
            await work().ConfigureAwait(false);
        }

        // ==================== 事务骨架 ====================

        /// <summary>shk：一次事务：开作用域 → （可选）校验写权 → 执行 → 提交；死锁 1205 重试一次，其余异常回滚后上抛【迁移方案§3.1】</summary>
        private async Task<T> Tx<T>(Func<IDbConnection, IDbTransaction, Task<T>> body, bool fence = true)
        {
            for (int attempt = 0; ; attempt++)
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
                try
                {
                    var ctx = db.Context;
                    if (fence) await CheckFence(ctx.Connection, ctx.Transaction).ConfigureAwait(false);
                    var result = await body(ctx.Connection, ctx.Transaction).ConfigureAwait(false);
                    db.Save();
                    return result;
                }
                catch (SqlException ex) when (ex.Number == 1205 && attempt == 0)
                {
                    db.Flush();   // shk：死锁牺牲者：回滚后用同一操作号重试一次（kernel_operation 保证幂等）
                }
                catch
                {
                    db.Flush();
                    throw;
                }
            }
        }

        private Task Tx(Func<IDbConnection, IDbTransaction, Task> body, bool fence = true) =>
            Tx<bool>(async (c, t) => { await body(c, t).ConfigureAwait(false); return true; }, fence);

        private CommandDefinition Cmd(string sql, object param, IDbTransaction tx) => new(sql, Args(param), tx, _timeoutSec);   // shk：DateTime 按 DateTime2 传【迁移方案§2.3.5】

        /// <summary>shk：写权校验：site_runtime 行锁读令牌，与本实例令牌不一致即拒绝（fail-closed）【v0.4 §1.3】</summary>
        private async Task CheckFence(IDbConnection cn, IDbTransaction tx)
        {
            var token = await cn.ExecuteScalarAsync<long?>(Cmd(
                "SELECT fencing_token FROM dbo.site_runtime WITH (UPDLOCK, ROWLOCK) WHERE site_id = @s", new { s = _site }, tx)).ConfigureAwait(false);
            long mine = Interlocked.Read(ref _token);
            if (mine == 0 || token != mine)
                throw new KernelWriterFencedException($"场地 {_site} 写权令牌为 {token?.ToString() ?? "无"}，本实例持有 {mine}，拒绝写入");
        }

        // ==================== 写权 ====================

        /// <summary>
        /// shk：取写权：site_runtime 行锁下令牌加一（无行则插入令牌 1），运行态置 Recovering；结束上一纪元并追加 tick_epoch；
        /// shk：清理没有任何车引用的路线行（崩溃留下的孤儿；有引用者存活的保留，v0.4 §3.3）【v0.4 §3.1 / §10.4-1 / 迁移方案§2.3.8】
        /// </summary>
        public async Task<WriterGrant> AcquireWriterAsync(string writerInstanceId)
        {
            var now = DateTime.UtcNow;
            long token = await Tx(async (cn, tx) =>
            {
                var cur = await cn.ExecuteScalarAsync<long?>(Cmd(
                    "SELECT fencing_token FROM dbo.site_runtime WITH (UPDLOCK, HOLDLOCK) WHERE site_id = @s", new { s = _site }, tx)).ConfigureAwait(false);
                long t = (cur ?? 0) + 1;
                if (cur == null)
                    await cn.ExecuteAsync(Cmd(@"INSERT INTO dbo.site_runtime (site_id, writer_instance_id, fencing_token, writer_heartbeat_utc, paused, run_state,
                        build_id, config_version, active_epoch_id, version, updated_at_utc)
                        VALUES (@s, @w, @t, @now, 0, 'Recovering', @b, @c, 0, 1, @now)",
                        new { s = _site, w = writerInstanceId, t, now, b = BuildId, c = ConfigVersion }, tx)).ConfigureAwait(false);
                else
                    await cn.ExecuteAsync(Cmd(@"UPDATE dbo.site_runtime SET fencing_token = @t, writer_instance_id = @w, writer_heartbeat_utc = @now,
                        run_state = 'Recovering', build_id = @b, config_version = @c, version = version + 1, updated_at_utc = @now WHERE site_id = @s",
                        new { s = _site, w = writerInstanceId, t, now, b = BuildId, c = ConfigVersion }, tx)).ConfigureAwait(false);
                await cn.ExecuteAsync(Cmd(@"UPDATE dbo.tick_epoch SET ended_at_utc = @now WHERE site_id = @s AND ended_at_utc IS NULL",
                    new { s = _site, now }, tx)).ConfigureAwait(false);
                long epoch = await cn.ExecuteScalarAsync<long>(Cmd(@"INSERT INTO dbo.tick_epoch (site_id, writer_instance_id, fencing_token, startup_utc, tick_ms, build_id, config_version, note)
                    OUTPUT INSERTED.epoch_id VALUES (@s, @w, @t, @now, @ms, @b, @c, N'取得写权')",
                    new { s = _site, w = writerInstanceId, t, now, ms = (decimal)options.TickMs, b = BuildId, c = ConfigVersion }, tx)).ConfigureAwait(false);
                await cn.ExecuteAsync(Cmd("UPDATE dbo.site_runtime SET active_epoch_id = @e WHERE site_id = @s", new { s = _site, e = epoch }, tx)).ConfigureAwait(false);
                await cn.ExecuteAsync(Cmd(@"
                    DELETE st FROM dbo.route_step st WHERE st.site_id = @s AND NOT EXISTS (SELECT 1 FROM dbo.vehicle_runtime v WITH (UPDLOCK)
                        WHERE v.site_id = @s AND (v.current_route_id = st.route_id OR v.residual_route_id = st.route_id));
                    DELETE r FROM dbo.route r WHERE r.site_id = @s AND NOT EXISTS (SELECT 1 FROM dbo.vehicle_runtime v
                        WHERE v.site_id = @s AND (v.current_route_id = r.route_id OR v.residual_route_id = r.route_id));",
                    new { s = _site }, tx)).ConfigureAwait(false);
                return t;
            }, fence: false).ConfigureAwait(false);
            Interlocked.Exchange(ref _token, token);
            return new WriterGrant(token, writerInstanceId, now);
        }

        // ==================== 车辆写 ====================

        /// <summary>shk：唯一的车辆写入口：同车串行 → 一个事务内整行快照写【迁移方案§2.3.8】</summary>
        public Task SaveVehicleAsync(VehicleWrite write) =>
            Enqueue(write.RmsId, () => Tx((cn, tx) => WriteVehicle(cn, tx, write.Snapshot, write.Op, 0, write.DeleteRouteIds)));

        /// <summary>shk：路线提交写组：提交版本必须大于库里的（同号操作已写成 = 重试幂等），再整行快照写 + 删被覆盖旧路线（无人引用时）+ 回执【v0.4 §10.1】</summary>
        public Task CommitRouteGroupAsync(RouteCommitGroup g) =>
            Enqueue(g.RmsId, () => Tx(async (cn, tx) =>
            {
                var cur = await cn.ExecuteScalarAsync<long?>(Cmd(
                    "SELECT commit_version FROM dbo.vehicle_runtime WITH (UPDLOCK, ROWLOCK) WHERE site_id = @s AND rms_id = @r",
                    new { s = _site, r = g.RmsId }, tx)).ConfigureAwait(false);
                if (cur is long cv && g.CommitVersion <= cv)
                {
                    if (g.Op != null && await ReceiptExists(cn, tx, g.Op).ConfigureAwait(false)) return;   // shk：同号重试，已写成
                    throw new InvalidOperationException($"车{g.RmsId} 写组提交版本 {g.CommitVersion} 不大于库里的 {cv}，拒绝");
                }
                await WriteVehicle(cn, tx, g.Snapshot, g.Op, g.CommitVersion, g.DeleteRouteId is { } d ? new[] { d } : null).ConfigureAwait(false);
            }));

        /// <summary>shk：签发写组：本次新登记的租约 + 整行快照（G 已是新值）+ 回执，一个事务【v0.4 §10.1 签发 G】</summary>
        public Task CommitGrantAsync(GrantCommitGroup g) =>
            Enqueue(g.RmsId, () => Tx(async (cn, tx) =>
            {
                var now = DateTime.UtcNow;
                await WriteVehicle(cn, tx, g.Snapshot, g.Op, g.GrantedStep, null).ConfigureAwait(false);
                foreach (var l in g.Acquired) await UpsertLease(cn, tx, l, now).ConfigureAwait(false);
            }));

        /// <summary>
        /// shk：整行快照写的事务体（v0.4 §10.2-2）：读库里版本（行锁）→ 旧版本整组忽略 → 插入引用到的新路线 → MERGE 整行 → 意图槽流转 →
        /// shk：删除解除引用的路线（无人引用时）→ 写操作回执（同号异内容拒绝）
        /// </summary>
        private async Task WriteVehicle(IDbConnection cn, IDbTransaction tx, VehicleSnapshot s, KernelOperation op, long opVersion, IReadOnlyList<string> deleteRouteIds)
        {
            var now = DateTime.UtcNow;
            var cur = (await cn.QueryAsync<vehicle_runtime>(Cmd(
                "SELECT version, last_operation_id, current_route_id, residual_route_id FROM dbo.vehicle_runtime WITH (UPDLOCK, ROWLOCK) WHERE site_id = @s AND rms_id = @r",
                new { s = _site, r = s.RmsId }, tx)).ConfigureAwait(false)).FirstOrDefault();
            if (cur != null && s.Version <= cur.version)
            {
                // shk：同版本 + 同操作号 = 同一次写的重试（幂等）；同版本不同内容拒绝；更旧的版本 = 晚到的旧写，整组忽略【v0.4 §10.2-2】
                if (s.Version == cur.version && s.LastOperationId != cur.last_operation_id)
                    throw new InvalidOperationException($"车{s.RmsId} 快照版本 {s.Version} 与库里相同但内容不同（操作号不同），拒绝");
                return;
            }

            // shk：路线（不可变）：快照引用到的当前 / 残余路线不存在就插入
            foreach (var r in new[] { s.Route, s.Residual?.Route }.Where(x => x != null))
                await EnsureRoute(cn, tx, s, r, now).ConfigureAwait(false);

            // shk：整行快照 MERGE
            var row = ToRow(_site, s, now, Map);
            await cn.ExecuteAsync(Cmd(cur == null ? InsertVehicleSql : UpdateVehicleSql, row, tx)).ConfigureAwait(false);

            // shk：意图槽流转（Pending / Continuation 各一个 Active 槽）
            var geo = new CellGeo(Map, s.LastConfirmed.Layer);   // shk：多层：目标格按所在层换算【迁移方案§2.3.10】
            await SyncIntent(cn, tx, s, PendingKind, s.Pending == null ? null : ToIntentRow(_site, s.RmsId, geo, s.Pending), now).ConfigureAwait(false);
            await SyncIntent(cn, tx, s, ContinuationKind, s.Continuation == null ? null : ToIntentRow(_site, s.RmsId, geo, s.Continuation), now).ConfigureAwait(false);

            // shk：解除引用的路线（上一行的当前 / 残余）与写入点要求删除的路线：已无任何车引用才删【v0.4 §3.3】
            var keep = new HashSet<string>(new[] { s.Route?.RouteId, s.Residual?.Route.RouteId }.Where(x => x != null));
            var drop = new[] { cur?.current_route_id, cur?.residual_route_id }.Concat(deleteRouteIds ?? Array.Empty<string>())
                       .Where(x => x != null && !keep.Contains(x)).Distinct().ToList();
            foreach (var id in drop)
                await cn.ExecuteAsync(Cmd(@"
                    IF NOT EXISTS (SELECT 1 FROM dbo.vehicle_runtime WHERE site_id = @s AND (current_route_id = @id OR residual_route_id = @id))
                    BEGIN
                        DELETE FROM dbo.route_step WHERE site_id = @s AND route_id = @id;
                        DELETE FROM dbo.route WHERE site_id = @s AND route_id = @id;
                    END", new { s = _site, id }, tx)).ConfigureAwait(false);

            if (op != null) await WriteReceipt(cn, tx, op, opVersion, s.Version, now).ConfigureAwait(false);
        }

        private async Task EnsureRoute(IDbConnection cn, IDbTransaction tx, VehicleSnapshot s, Route r, DateTime now)
        {
            bool exists = await cn.ExecuteScalarAsync<int>(Cmd(
                "SELECT COUNT(1) FROM dbo.route WITH (UPDLOCK, HOLDLOCK) WHERE site_id = @s AND route_id = @id", new { s = _site, id = r.RouteId }, tx)).ConfigureAwait(false) > 0;
            if (exists) return;
            var steps = ToStepRows(_site, r, Map);
            await cn.ExecuteAsync(Cmd(InsertRouteSql, ToRouteRow(_site, BuildId, ConfigVersion, s, r, steps, now, Map), tx)).ConfigureAwait(false);
            await cn.ExecuteAsync(Cmd(InsertStepSql, steps, tx)).ConfigureAwait(false);
        }

        /// <summary>
        /// shk：意图槽流转：库里该种类的 Active 行与快照内容相同 → 不动；不同或快照为空 → 旧行改 Consumed（其请求号已进入当前路线）或 Cancelled（其余），
        /// shk：快照非空再插入新 Active 行【v0.5 §3.4】
        /// </summary>
        private async Task SyncIntent(IDbConnection cn, IDbTransaction tx, VehicleSnapshot s, string kind, vehicle_intent want, DateTime now)
        {
            var active = (await cn.QueryAsync<vehicle_intent>(Cmd(
                "SELECT * FROM dbo.vehicle_intent WITH (UPDLOCK, ROWLOCK) WHERE site_id = @s AND rms_id = @r AND intent_kind = @k AND state = 'Active'",
                new { s = _site, r = s.RmsId, k = kind }, tx)).ConfigureAwait(false)).FirstOrDefault();
            if (active != null && want != null && SameIntent(active, want)) return;
            if (active != null)
            {
                string to = active.request_id != null && active.request_id == s.Route?.Job?.RequestId ? "Consumed" : "Cancelled";
                await cn.ExecuteAsync(Cmd(@"UPDATE dbo.vehicle_intent SET state = @to, version = version + 1, updated_at_utc = @now WHERE intent_id = @id",
                    new { to, now, id = active.intent_id }, tx)).ConfigureAwait(false);
            }
            if (want == null) return;
            want.intent_id = Guid.NewGuid();
            want.state = "Active";
            want.version = 1;
            want.updated_at_utc = now;
            await cn.ExecuteAsync(Cmd(InsertIntentSql, want, tx)).ConfigureAwait(false);
        }

        private async Task<bool> ReceiptExists(IDbConnection cn, IDbTransaction tx, KernelOperation op)
        {
            var row = (await cn.QueryAsync<kernel_operation>(Cmd(
                "SELECT operation_kind, rms_id FROM dbo.kernel_operation WHERE site_id = @s AND operation_id = @id", new { s = _site, id = op.OperationId }, tx))
                .ConfigureAwait(false)).FirstOrDefault();
            if (row == null) return false;
            if (row.operation_kind != op.Kind || row.rms_id != op.RmsId)
                throw new InvalidOperationException($"操作号 {op.OperationId} 已用于 {row.operation_kind}/车{row.rms_id}，拒绝同号异内容");
            return true;
        }

        /// <summary>shk：操作回执（与事实同事务）：已有同号回执且内容相同 = 重试；种类 / 车号不同 = 同号异内容，拒绝【v0.4 §3.7】</summary>
        private async Task WriteReceipt(IDbConnection cn, IDbTransaction tx, KernelOperation op, long committedVersion, long snapshotVersion, DateTime now)
        {
            if (await ReceiptExists(cn, tx, op).ConfigureAwait(false)) return;
            await cn.ExecuteAsync(Cmd(@"INSERT INTO dbo.kernel_operation (site_id, operation_id, operation_kind, rms_id, request_id, payload_hash, result_json, committed_version, at_utc)
                VALUES (@site_id, @operation_id, @operation_kind, @rms_id, @request_id, @payload_hash, @result_json, @committed_version, @at_utc)",
                new kernel_operation
                {
                    site_id = _site, operation_id = op.OperationId, operation_kind = op.Kind, rms_id = op.RmsId, request_id = op.RequestId,
                    payload_hash = Sha256($"{op.Kind}|{op.RmsId}|{op.RequestId}"),
                    result_json = JsonSerializer.Serialize(new { committedVersion, snapshotVersion }),
                    committed_version = committedVersion, at_utc = op.Utc,
                }, tx)).ConfigureAwait(false);
        }

        // ==================== 租约 ====================

        /// <summary>shk：租约写：按 lease_id 更新或插入，版本加一；Released 是墓碑，迟到的 Held / Quarantined 不能把它复活【v0.4 §10.2-4】</summary>
        public Task SaveLeaseAsync(Lease lease) =>
            Enqueue(lease.OwnerRmsId, () => Tx((cn, tx) => UpsertLease(cn, tx, lease, DateTime.UtcNow)));

        private async Task UpsertLease(IDbConnection cn, IDbTransaction tx, Lease l, DateTime now)
        {
            var cur = (await cn.QueryAsync<lease>(Cmd("SELECT status, released_at_utc FROM dbo.lease WITH (UPDLOCK, ROWLOCK) WHERE lease_id = @id",
                new { id = l.LeaseId }, tx)).ConfigureAwait(false)).FirstOrDefault();
            var row = ToLeaseRow(_site, BuildId, l, now, Map);
            if (cur == null)
            {
                await cn.ExecuteAsync(Cmd(InsertLeaseSql, row, tx)).ConfigureAwait(false);
                return;
            }
            if (cur.status == (byte)LeaseStatus.Released && l.Status != LeaseStatus.Released) return;   // shk：墓碑不复活
            if (cur.status == (byte)LeaseStatus.Released) row.released_at_utc = cur.released_at_utc;   // shk：重复释放幂等，保留首次释放时刻
            await cn.ExecuteAsync(Cmd(@"UPDATE dbo.lease SET owner_rms = @owner_rms, direction_mask = @direction_mask, status = @status,
                released_at_utc = @released_at_utc, reason = @reason, release_reason = @release_reason, route_id = @route_id, step = @step,
                version = version + 1, updated_at_utc = @updated_at_utc WHERE lease_id = @lease_id", row, tx)).ConfigureAwait(false);
        }

        // ==================== 读与序列 ====================

        /// <summary>shk：路线号 / 内核请求号持久序列【v0.4 §3.3】</summary>
        public Task<long> NextRouteSeqAsync() =>
            Tx((cn, tx) => cn.ExecuteScalarAsync<long>(Cmd("SELECT NEXT VALUE FOR dbo.kernel_route_seq", null, tx)), fence: false);

        public Task<long> GetCommitVersionAsync(int rmsId) =>
            Tx(async (cn, tx) => await cn.ExecuteScalarAsync<long?>(Cmd(
                "SELECT commit_version FROM dbo.vehicle_runtime WHERE site_id = @s AND rms_id = @r", new { s = _site, r = rmsId }, tx)).ConfigureAwait(false) ?? 0L,
                fence: false);

        public Task<KernelOperationReceipt> GetOperationAsync(Guid operationId) =>
            Tx(async (cn, tx) =>
            {
                var x = (await cn.QueryAsync<kernel_operation>(Cmd(
                    "SELECT * FROM dbo.kernel_operation WHERE site_id = @s AND operation_id = @id", new { s = _site, id = operationId }, tx))
                    .ConfigureAwait(false)).FirstOrDefault();
                return x == null ? null : new KernelOperationReceipt(x.operation_id, x.operation_kind, x.rms_id ?? -1, x.committed_version ?? 0, Utc(x.at_utc));
            }, fence: false);

        /// <summary>shk：重启加载（一个事务内一致读）：全部车辆整行 + 引用的路线 + Active 意图 + 未释放租约，组装成整行快照【v0.4 §10.4】</summary>
        public Task<KernelStoreSnapshot> LoadAsync() =>
            Tx(async (cn, tx) =>
            {
                var p = new { s = _site };
                var rows = (await cn.QueryAsync<vehicle_runtime>(Cmd("SELECT * FROM dbo.vehicle_runtime WITH (HOLDLOCK) WHERE site_id = @s ORDER BY rms_id", p, tx))
                    .ConfigureAwait(false)).ToList();
                var routes = (await cn.QueryAsync<route>(Cmd(@"SELECT r.* FROM dbo.route r WITH (HOLDLOCK) WHERE r.site_id = @s AND EXISTS (SELECT 1 FROM dbo.vehicle_runtime v
                    WHERE v.site_id = @s AND (v.current_route_id = r.route_id OR v.residual_route_id = r.route_id))", p, tx)).ConfigureAwait(false)).ToList();
                var steps = (await cn.QueryAsync<route_step>(Cmd(@"SELECT st.* FROM dbo.route_step st WITH (HOLDLOCK) WHERE st.site_id = @s AND EXISTS (SELECT 1 FROM dbo.vehicle_runtime v
                    WHERE v.site_id = @s AND (v.current_route_id = st.route_id OR v.residual_route_id = st.route_id))", p, tx)).ConfigureAwait(false))
                    .ToLookup(x => x.route_id);
                var intents = (await cn.QueryAsync<vehicle_intent>(Cmd("SELECT * FROM dbo.vehicle_intent WITH (HOLDLOCK) WHERE site_id = @s AND state = 'Active'", p, tx))
                    .ConfigureAwait(false)).ToList();
                var leases = (await cn.QueryAsync<lease>(Cmd("SELECT * FROM dbo.lease WITH (HOLDLOCK) WHERE site_id = @s AND status <> 2", p, tx)).ConfigureAwait(false))
                    .Select(x => FromLeaseRow(x, Map)).ToList();
                var routeMap = routes.ToDictionary(r => r.route_id, r => FromRouteRows(r, steps[r.route_id].ToList(), Map));
                var vehicles = rows.Select(r => FromRow(r, routeMap,
                    intents.Where(i => i.rms_id == r.rms_id && i.intent_kind == PendingKind).Select(x => ToPending(x, Map)).FirstOrDefault(),
                    intents.Where(i => i.rms_id == r.rms_id && i.intent_kind == ContinuationKind).Select(x => ToContinuation(x, Map)).FirstOrDefault(), Map)).ToList();
                return new KernelStoreSnapshot(vehicles, leases);
            }, fence: false);

        // ==================== SQL ====================

        private const string VehicleColumns = @"site_id, rms_id, model_id, model_version, timing_multiplier, vehicle_state, state_before_freeze, vehicle_life, state_cause,
            state_since_utc, state_detail, state_operator, online_since_utc, online, height_state, load_state, last_layer, last_cell_idx, last_axis, last_confirmed_at_utc,
            current_route_id, confirmed_route_id, granted_route_id, confirmed_step, granted_step, route_status, route_state_route_id, route_state_cause, route_state_intent,
            route_cancel_mode, route_state_since_utc, route_state_detail, draining, cancel_requested, completion_seen, dispatch_state, commit_version, dispatch_command_id,
            dispatch_route_id, dispatch_commit_version, residual_route_id, residual_confirmed, residual_granted, tail_cells_json, extra_cells_json, priority, order_time_utc,
            job_id, active_request_id, claim_version, req_request_id, req_goal_layer, req_goal_cell_idx, req_best_distance, req_no_progress, req_recovery_since_utc, req_exhausted,
            last_ended_request_id, last_ended_outcome, last_completed_request_id, device_session_id, last_seq, last_device_utc, generation, version, last_operation_id, updated_at_utc";

        private static readonly string InsertVehicleSql =
            $"INSERT INTO dbo.vehicle_runtime ({VehicleColumns}) VALUES ({Params(VehicleColumns)})";

        private static readonly string UpdateVehicleSql =
            "UPDATE dbo.vehicle_runtime SET " +
            string.Join(", ", Cols(VehicleColumns).Where(c => c != "site_id" && c != "rms_id").Select(c => $"{c} = @{c}")) +
            " WHERE site_id = @site_id AND rms_id = @rms_id";

        private const string RouteColumns = @"site_id, route_id, rms_id, build_id, config_version, model_id, model_version, request_id, job_id, claim_version, job_key_version,
            purpose, abortable, priority, order_time_utc, first_submitted_at_utc, last_step, total_duration_seconds, total_cost, original_goal_layer, original_goal_cell_idx,
            commit_version, continuation_id, payload_hash, created_at_utc";
        private static readonly string InsertRouteSql = $"INSERT INTO dbo.route ({RouteColumns}) VALUES ({Params(RouteColumns)})";

        private const string StepColumns = @"site_id, route_id, step, layer, cell_idx, axis, move_kind, from_axis, to_axis, from_height, to_height, from_load, to_load,
            stop_at_end, legal_stop, footprint_json, resource_needs_json, fixed_sec";
        private static readonly string InsertStepSql = $"INSERT INTO dbo.route_step ({StepColumns}) VALUES ({Params(StepColumns)})";

        private const string IntentColumns = @"intent_id, site_id, rms_id, intent_kind, state, goal_layer, goal_cell_idx, goal_axis, priority, order_time_utc, job_id, request_id,
            claim_version, job_key_version, temp_route_id, reason, purpose, timer_retries, manual_required, continuation_id, eligible_since_utc, accepted_at_utc,
            submitted_at_utc, queue_deadline_utc, version, updated_at_utc";
        private static readonly string InsertIntentSql = $"INSERT INTO dbo.vehicle_intent ({IntentColumns}) VALUES ({Params(IntentColumns)})";

        private const string LeaseColumns = @"lease_id, site_id, build_id, layer, resource_kind, resource_id, owner_rms, direction_mask, status, acquired_at_utc, released_at_utc,
            reason, release_reason, release_op_id, route_id, step, version, updated_at_utc";
        private static readonly string InsertLeaseSql = $"INSERT INTO dbo.lease ({LeaseColumns}) VALUES ({Params(LeaseColumns)})";

        private static IEnumerable<string> Cols(string list) => list.Split(',').Select(c => c.Trim()).Where(c => c.Length > 0);
        private static string Params(string list) => string.Join(", ", Cols(list).Select(c => "@" + c));
    }
}
