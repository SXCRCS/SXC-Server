using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 内核运行库：车、路线、意图、租约、请求账本。一台车的东西一次写成一个事务，先核对写权令牌，死锁自动重放。
    /// 写都放到线程池做，不占着内核循环；同一台车一次只写一份（由内核的 StoreQueue 保证）。各台车只锁自己的行，互不等。
    /// 一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentKernelStore(IBackgroundWorkUnit<IKernelRuntimeRepository> uow, KernelOptions options) : IKernelStore
    {
        private readonly string _site = options.SiteId;
        private long _token;
        private bool _clearOldMap;   // 换了地图：取写权时把旧格号的运行记录清掉

        private const int RouteSeqBlockSize = 100;   // 路线序号一次向库里取多少个

        /// <summary>一台车在库里有什么，写的时候据此少读库。写库失败时可能其实写进去了，所以路线先记下、写成才算确认，意图写成才记</summary>
        private sealed class Known
        {
            public readonly Dictionary<string, bool> Routes = new(StringComparer.Ordinal);   // 库里可能有的路线 → 确认写进去了没有
            public (VehicleIntentModel? Pending, VehicleIntentModel? Continuation)? Intents;
        }

        private readonly ConcurrentDictionary<int, Known> _known = new();

        public SiteMap? Map { get; private set; }
        public long BuildId { get; private set; }
        public long ConfigVersion { get; private set; }
        /// <summary>停机前人工暂停了派车（取得写权时读出）</summary>
        public bool Paused { get; private set; }

        /// <summary>绑定本会话的地图与版本，只能绑一次。写权令牌也跟着会话走，内核重启后旧会话迟到的写会被库里的新令牌拒绝</summary>
        public void Bind(SiteMap map, long buildId, long configVersion, bool clearOldMap = false)
        {
            if (Map != null) throw new InvalidOperationException("内核存储已绑定过会话，不能重复绑定");
            Map = map;
            BuildId = buildId;
            ConfigVersion = configVersion;
            _clearOldMap = clearOldMap;
        }

        // ==================== 事务骨架 ====================

        /// <summary>开连接、开事务是同步的，库连不上时会卡住调用的线程，所以整个放到线程池</summary>
        private Task<T> Tx<T>(Func<IKernelRuntimeRepository, Task<T>> body, bool fence = true) =>
            Task.Run(() => uow.Execute(async repo =>
            {
                if (fence) await CheckFence(repo).ConfigureAwait(false);
                else repo.SetCommandTimeout(TimeoutSeconds);
                return await body(repo).ConfigureAwait(false);
            }, replayable: true));   // 只写库、没有别的动作，死锁时可以整个重做

        private Task Tx(Func<IKernelRuntimeRepository, Task> body) =>
            Tx<bool>(async repo => { await body(repo).ConfigureAwait(false); return true; });

        /// <summary>读写库每条 SQL 的上限（秒），0 = 不限：卡住的到点报错、放开锁。平时写库由内核重写；取写权、启动读库算这次启动失败</summary>
        private int TimeoutSeconds => (int)Math.Ceiling(Math.Max(0, options.StoreTimeoutMs) / 1000.0);

        /// <summary>核对写权令牌：库里的和本会话的不一样就拒绝写；设备任务台账在自己的事务里也调这里。只加共享锁，各台车、各张单互不等</summary>
        internal async Task CheckFence(IKernelRuntimeRepository repo)
        {
            repo.SetCommandTimeout(TimeoutSeconds);
            var rt = await repo.GetSiteRuntimeAsync(_site).ConfigureAwait(false);
            long? token = rt?.fencing_token;
            long mine = Interlocked.Read(ref _token);
            if (mine == 0 || token != mine)
                throw new KernelWriterFencedException($"场地 {_site} 写权令牌为 {token?.ToString() ?? "无"}，本实例持有 {mine}，拒绝写入");
        }

        // ==================== 写权 ====================

        public async Task<WriterGrant> AcquireWriterAsync(string writerInstanceId)
        {
            var now = DateTime.UtcNow;
            long token = await Tx(async repo =>
            {
                var cur = await repo.GetSiteRuntimeAsync(_site, forUpdate: true).ConfigureAwait(false);
                long t = (cur?.fencing_token ?? 0) + 1;
                Paused = cur?.paused ?? false;
                var row = new SiteRuntimeModel
                {
                    site_id = _site,
                    writer_instance_id = writerInstanceId,
                    fencing_token = t,
                    writer_heartbeat_utc = now,
                    paused = Paused,
                    pause_reason = cur?.pause_reason,
                    pause_op_id = cur?.pause_op_id,
                    run_state = "Recovering",
                    build_id = BuildId,
                    config_version = ConfigVersion,
                    active_epoch_id = cur?.active_epoch_id ?? 0,
                    version = (cur?.version ?? 0) + 1,
                    updated_at_utc = now,
                };
                await (cur == null ? repo.InsertSiteRuntimeAsync(row) : repo.UpdateSiteRuntimeAsync(row)).ConfigureAwait(false);
                await repo.CloseOpenEpochsAsync(_site, now).ConfigureAwait(false);
                long epoch = await repo.InsertTickEpochAsync(new TickEpochModel
                {
                    site_id = _site,
                    writer_instance_id = writerInstanceId,
                    fencing_token = t,
                    startup_utc = now,
                    tick_ms = (decimal)options.TickMs,
                    build_id = BuildId,
                    config_version = ConfigVersion,
                    note = "取得写权",
                }).ConfigureAwait(false);
                await repo.UpdateActiveEpochAsync(_site, epoch).ConfigureAwait(false);
                // 和取写权一起提交：旧实例从这一刻起写不进来，清完不会又冒出旧格号
                if (_clearOldMap) await repo.ClearForNewMapAsync(_site).ConfigureAwait(false);
                else await repo.DeleteOrphanRoutesAsync(_site).ConfigureAwait(false);
                return t;
            }, fence: false).ConfigureAwait(false);
            _clearOldMap = false;
            Interlocked.Exchange(ref _token, token);
            return new WriterGrant(token, writerInstanceId, now);
        }

        // ==================== 车辆写 ====================

        /// <summary>
        /// 写一台车：整行快照、路线、意图、租约、请求账本在一个事务里。库里的版本已经够新就算写成，什么都不再写
        /// </summary>
        public async Task SaveVehicleAsync(VehicleWrite w)
        {
            var s = w.Snapshot;
            var known = _known.GetOrAdd(s.RmsId, _ => new Known());
            var routes = new[] { s.Route, s.Residual?.Route }.OfType<Route>().DistinctBy(r => r.RouteId).ToList();
            var fresh = routes.Where(r => !known.Routes.GetValueOrDefault(r.RouteId)).ToList();
            foreach (var r in fresh) known.Routes[r.RouteId] = false;
            var drop = known.Routes.Keys.Except(routes.Select(r => r.RouteId)).ToList();   // 快照不再引用的路线
            var pending = s.Pending == null ? null : ToIntentRow(_site, s, s.Pending, Map);
            var continuation = s.Continuation == null ? null : ToIntentRow(_site, s, s.Continuation, Map);
            var intents = known.Intents;
            known.Intents = null;

            bool written = await Tx<bool>(async repo =>
            {
                var now = DateTime.UtcNow;
                var row = ToRow(_site, s, now, Map);
                // 库里现有的意图先读出来再开始写：写了再读，两台车同时写会互相等锁
                bool syncPending = intents is not { } old || !SameCachedIntent(old.Pending, pending), syncContinuation = intents is not { } had || !SameCachedIntent(had.Continuation, continuation);
                var oldPending = syncPending ? await repo.GetActiveIntentAsync(_site, s.RmsId, PendingKind).ConfigureAwait(false) : null;
                var oldContinuation = syncContinuation ? await repo.GetActiveIntentAsync(_site, s.RmsId, ContinuationKind).ConfigureAwait(false) : null;
                if (!await repo.TryUpdateVehicleAsync(row).ConfigureAwait(false))
                {
                    if (await repo.VehicleExistsAsync(_site, s.RmsId).ConfigureAwait(false)) return false;
                    await repo.InsertVehicleAsync(row).ConfigureAwait(false);
                }
                foreach (var r in fresh)
                {
                    if (await repo.RouteExistsAsync(_site, r.RouteId).ConfigureAwait(false)) continue;
                    var steps = ToStepRows(_site, r, Map);
                    await repo.InsertRouteAsync(ToRouteRow(_site, BuildId, ConfigVersion, s, r, steps, now, Map), steps).ConfigureAwait(false);
                }
                if (syncPending) await SyncIntent(repo, s, oldPending, pending, now).ConfigureAwait(false);
                if (syncContinuation) await SyncIntent(repo, s, oldContinuation, continuation, now).ConfigureAwait(false);
                await repo.DeleteRoutesAsync(_site, drop).ConfigureAwait(false);
                // 先写释放再写占用：同一处资源放掉又占上时，不会撞上“一台车一处只占一次”
                foreach (var l in w.Leases.OrderBy(l => l.Status != LeaseStatus.Released)) await UpsertLease(repo, l, now).ConfigureAwait(false);
                foreach (var m in w.Moves) await repo.UpsertMoveRequestAsync(ToMoveRequestRow(_site, m, Map)).ConfigureAwait(false);
                return true;
            }).ConfigureAwait(false);

            if (!written) return;
            foreach (var id in drop) known.Routes.Remove(id);
            foreach (var r in fresh) known.Routes[r.RouteId] = true;
            known.Intents = (pending, continuation);
        }

        private static bool SameCachedIntent(VehicleIntentModel? a, VehicleIntentModel? b) =>
            a == null && b == null || (a != null && b != null && SameIntent(a, b));

        private async Task SyncIntent(IKernelRuntimeRepository repo, VehicleSnapshot s, VehicleIntentModel? active, VehicleIntentModel? want, DateTime now)
        {
            if (active != null && want != null && SameIntent(active, want)) return;
            if (active != null)
            {
                // 变成路线的记“已用掉”：路线可能在两次写库之间就走完了，所以也看最近结束的请求
                bool consumed = active.request_id != null && (active.request_id == s.Route?.Job?.RequestId
                    || active.request_id == s.LastEndedRequestId && s.LastEndedOutcome is RequestOutcome.Completed or RequestOutcome.Failed);
                await repo.UpdateIntentStateAsync(active.intent_id, consumed ? "Consumed" : "Cancelled", active.version + 1, now).ConfigureAwait(false);
            }
            if (want == null) return;
            want.intent_id = Guid.NewGuid();
            want.state = "Active";
            want.version = 1;
            want.updated_at_utc = now;
            await repo.InsertIntentAsync(want).ConfigureAwait(false);
        }

        // ==================== 租约、认领关闭记录 ====================

        public Task SaveLeaseAsync(Lease lease) => Tx(repo => UpsertLease(repo, lease, DateTime.UtcNow));

        private async Task UpsertLease(IKernelRuntimeRepository repo, Lease l, DateTime now)
        {
            var cur = await repo.GetLeaseForUpdateAsync(l.LeaseId).ConfigureAwait(false);
            var row = ToLeaseRow(_site, BuildId, l, now, Map);
            if (cur == null)
            {
                await repo.InsertLeaseAsync(row).ConfigureAwait(false);
                return;
            }
            if (cur.status == (byte)LeaseStatus.Released && l.Status != LeaseStatus.Released) return;
            if (cur.status == (byte)LeaseStatus.Released) row.released_at_utc = cur.released_at_utc;
            row.version = cur.version + 1;
            await repo.UpdateLeaseAsync(row).ConfigureAwait(false);
        }

        /// <summary>写认领关闭记录：已经有了算成功</summary>
        public Task SaveClaimFenceAsync(ClaimFenceRecord fence) =>
            Tx(repo => repo.InsertClaimFenceIfAbsentAsync(ToClaimFenceRow(_site, fence)));

        // ==================== 读与序列 ====================

        public async Task<(long First, int Count)> TakeRouteSeqAsync() =>
            (await Tx(repo => repo.NextRouteSeqRangeAsync(RouteSeqBlockSize), fence: false).ConfigureAwait(false), RouteSeqBlockSize);

        public Task<KernelStoreSnapshot> LoadAsync() =>
            Tx(async repo =>
            {
                var raw = await repo.LoadRawSnapshotAsync(_site).ConfigureAwait(false);
                _known.Clear();
                VehicleIntentModel? Intent(int rmsId, string kind) => raw.Intents.FirstOrDefault(i => i.rms_id == rmsId && i.intent_kind == kind);
                var steps = raw.Steps.ToLookup(x => x.route_id);
                var routes = raw.Routes.ToDictionary(r => r.route_id, r => FromRouteRows(r, steps[r.route_id], Map));
                var leases = raw.Leases.Select(x => FromLeaseRow(x, Map)).ToList();
                var vehicles = raw.Vehicles.Select(v =>
                {
                    var (pending, cont) = (Intent(v.rms_id, PendingKind), Intent(v.rms_id, ContinuationKind));
                    var known = _known[v.rms_id] = new Known { Intents = (pending, cont) };
                    foreach (var id in new[] { v.current_route_id, v.residual_route_id }.OfType<string>()) known.Routes[id] = true;
                    return FromRow(v, routes, pending == null ? null : ToPending(pending, Map), cont == null ? null : ToContinuation(cont, Map), Map);
                }).ToList();
                // 账本只读还要用的：没结束的请求，和认领还没关闭的请求
                var fences = (await repo.GetClaimFencesAsync(_site).ConfigureAwait(false)).Select(FromClaimFenceRow).ToList();
                var moves = (await repo.GetOpenMoveRequestsAsync(_site).ConfigureAwait(false)).Select(FromMoveRequestRow).ToList();
                return new KernelStoreSnapshot(vehicles, leases, moves, fences);
            }, fence: false);
    }

    /// <summary>
    /// 一次内核会话的三个存储：地图相同、写权令牌共用，随会话释放
    /// </summary>
    public sealed class KernelSessionStores(
        PersistentKernelStore store,                // 内核真源存储
        PersistentDeviceTaskStore deviceTasks,      // 设备任务台账（与 store 共用写权令牌）
        PersistentJobStore jobs                     // 作业库
    )
    {
        public IKernelStore Store => store;

        public IDeviceTaskStore DeviceTasks => deviceTasks;

        public IPersistentJobStore Jobs => jobs;

        public bool Paused => store.Paused;

        /// <summary>绑定本会话的地图与版本（内核恢复读库前必须调用）；clearOldMap = 格号变了，取写权时清掉旧地图的运行记录</summary>
        public void Bind(SiteMap map, long buildId, long configVersion, bool clearOldMap)
        {
            store.Bind(map, buildId, configVersion, clearOldMap);
            deviceTasks.Bind(map);
            jobs.Bind(map);
        }
    }
}
