using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 内核运行库：车、路线、意图、租约、请求账本。同一台车的写按先后排队；每次写先核对写权令牌，死锁自动重放。
    /// 一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentKernelStore(IBackgroundWorkUnit<IKernelRuntimeRepository> uow, KernelOptions options) : IKernelStore
    {
        private readonly string _site = options.SiteId;
        private long _token;

        // 路线序号一次向库里取 100 个，用完再取
        private const int RouteSeqBlockSize = 100;
        private readonly SemaphoreSlim _seqGate = new(1, 1);
        private long _seqNext;
        private long _seqEnd;

        // 少读库用的缓存，写库成功后才更新，写失败就丢掉这台车的：
        // 路线落库后不再变，记住已入库的路线号；意图和上次写的一样就不再读库比对
        private readonly ConcurrentDictionary<string, byte> _knownRoutes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, (VehicleIntentModel? Pending, VehicleIntentModel? Continuation)> _syncedIntents = new();

        public SiteMap? Map { get; private set; }
        public long BuildId { get; private set; }
        public long ConfigVersion { get; private set; }
        /// <summary>停机前人工暂停了派车（取得写权时读出）</summary>
        public bool Paused { get; private set; }

        /// <summary>绑定本会话的地图与版本，只能绑一次。写权令牌也跟着会话走，内核重启后旧会话迟到的写会被库里的新令牌拒绝</summary>
        public void Bind(SiteMap map, long buildId, long configVersion)
        {
            if (Map != null) throw new InvalidOperationException("内核存储已绑定过会话，不能重复绑定");
            Map = map;
            BuildId = buildId;
            ConfigVersion = configVersion;
        }

        // ==================== 同车串行 ====================

        private readonly object _chainLock = new();
        private readonly Dictionary<int, Task> _tails = new();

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
            try { await prev.ConfigureAwait(false); } catch { /* 前一条的失败已由它自己的调用方处理 */ }
            await work().ConfigureAwait(false);
        }

        // ==================== 事务骨架 ====================

        private Task<T> Tx<T>(Func<IKernelRuntimeRepository, Task<T>> body, bool fence = true) =>
            uow.Execute(async repo =>
            {
                if (fence) await CheckFence(repo).ConfigureAwait(false);
                return await body(repo).ConfigureAwait(false);
            }, replayable: true);   // 只写库、没有别的动作，死锁时可以整个重做

        private Task Tx(Func<IKernelRuntimeRepository, Task> body, bool fence = true) =>
            Tx<bool>(async repo => { await body(repo).ConfigureAwait(false); return true; }, fence);

        /// <summary>核对写权令牌：库里的和本会话的不一样就拒绝写；设备任务台账在自己的事务里也调这里</summary>
        internal async Task CheckFence(IKernelRuntimeRepository repo)
        {
            var rt = await repo.GetSiteRuntimeForUpdateAsync(_site, holdLock: false).ConfigureAwait(false);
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
                var cur = await repo.GetSiteRuntimeForUpdateAsync(_site, holdLock: true).ConfigureAwait(false);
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
                await repo.DeleteOrphanRoutesAsync(_site).ConfigureAwait(false);
                return t;
            }, fence: false).ConfigureAwait(false);
            Interlocked.Exchange(ref _token, token);
            return new WriterGrant(token, writerInstanceId, now);
        }

        // ==================== 车辆写 ====================

        public Task SaveVehicleAsync(VehicleWrite write) =>
            EnqueueVehicle(write.RmsId, repo => WriteVehicle(repo, write.Snapshot, write.Op, 0, write.DeleteRouteIds));

        public Task CommitRouteGroupAsync(RouteCommitGroup g) => EnqueueVehicle(g.RmsId, async repo =>
        {
            long? saved = (await repo.GetVehicleForUpdateAsync(_site, g.RmsId).ConfigureAwait(false))?.commit_version;
            if (g.CommitVersion <= saved)
            {
                if (g.Op != null && await ReceiptExists(repo, g.Op).ConfigureAwait(false)) return null;
                throw new InvalidOperationException($"车{g.RmsId} 写组提交版本 {g.CommitVersion} 不大于库里的 {saved}，拒绝");
            }
            return await WriteVehicle(repo, g.Snapshot, g.Op, g.CommitVersion, g.DeleteRouteId is { } d ? [d] : null).ConfigureAwait(false);
        });

        public Task CommitGrantAsync(GrantCommitGroup g) => EnqueueVehicle(g.RmsId, async repo =>
        {
            var now = DateTime.UtcNow;
            var delta = await WriteVehicle(repo, g.Snapshot, g.Op, g.GrantedStep, null).ConfigureAwait(false);
            foreach (var l in g.Acquired) await UpsertLease(repo, l, now).ConfigureAwait(false);
            return delta;
        });

        /// <summary>排队写一台车：写成功更新缓存，失败丢掉这台车的意图缓存</summary>
        private Task EnqueueVehicle(int rmsId, Func<IKernelRuntimeRepository, Task<WriteCacheDelta?>> write) => Enqueue(rmsId, async () =>
        {
            try
            {
                ApplyWriteCacheDelta(await Tx(write).ConfigureAwait(false));
            }
            catch
            {
                _syncedIntents.TryRemove(rmsId, out _);
                throw;
            }
        });

        private sealed record WriteCacheDelta(
            int RmsId,
            List<string>? AddedRoutes,
            List<string>? DroppedRoutes,
            VehicleIntentModel? Pending,
            VehicleIntentModel? Continuation);

        private void ApplyWriteCacheDelta(WriteCacheDelta? delta)
        {
            if (delta == null) return;
            if (delta.AddedRoutes != null)
                foreach (var r in delta.AddedRoutes) _knownRoutes[r] = 1;
            if (delta.DroppedRoutes != null)
                foreach (var r in delta.DroppedRoutes) _knownRoutes.TryRemove(r, out _);
            _syncedIntents[delta.RmsId] = (delta.Pending, delta.Continuation);
        }

        private static bool SameCachedIntent(VehicleIntentModel? a, VehicleIntentModel? b) =>
            a == null && b == null || (a != null && b != null && SameIntent(a, b));

        private async Task<WriteCacheDelta?> WriteVehicle(IKernelRuntimeRepository repo, VehicleSnapshot s, KernelOperation? op, long opVersion, IReadOnlyList<string>? deleteRouteIds)
        {
            var now = DateTime.UtcNow;
            var cur = await repo.GetVehicleForUpdateAsync(_site, s.RmsId).ConfigureAwait(false);
            if (cur != null && s.Version <= cur.version)
            {
                if (s.Version == cur.version && s.LastOperationId != cur.last_operation_id)
                    throw new InvalidOperationException($"车{s.RmsId} 快照版本 {s.Version} 与库里相同但内容不同（操作号不同），拒绝");
                return null;
            }

            List<string>? addedRoutes = null;
            foreach (var r in new[] { s.Route, s.Residual?.Route }.Where(x => x != null))
            {
                if (await EnsureRoute(repo, s, r!, now).ConfigureAwait(false))
                    (addedRoutes ??= new List<string>(2)).Add(r!.RouteId);
            }

            var row = ToRow(_site, s, now, Map);
            await (cur == null ? repo.InsertVehicleAsync(row) : repo.UpdateVehicleAsync(row)).ConfigureAwait(false);

            var wantPending = s.Pending == null ? null : ToIntentRow(_site, s, s.Pending, Map);
            var wantCont = s.Continuation == null ? null : ToIntentRow(_site, s, s.Continuation, Map);
            bool hasCachedIntent = _syncedIntents.TryGetValue(s.RmsId, out var prevIntent);
            if (!hasCachedIntent || !SameCachedIntent(prevIntent.Pending, wantPending))
                await SyncIntent(repo, s, PendingKind, wantPending, now).ConfigureAwait(false);
            if (!hasCachedIntent || !SameCachedIntent(prevIntent.Continuation, wantCont))
                await SyncIntent(repo, s, ContinuationKind, wantCont, now).ConfigureAwait(false);

            var keep = new HashSet<string>(new[] { s.Route?.RouteId, s.Residual?.Route.RouteId }.Where(x => x != null)!);
            var drop = new[] { cur?.current_route_id, cur?.residual_route_id }.Concat(deleteRouteIds ?? Array.Empty<string>())
                .Where(x => x != null && !keep.Contains(x!))
                .Select(x => x!)
                .Distinct()
                .ToList();
            if (drop.Count > 0)
                await repo.DeleteUnreferencedRoutesAsync(_site, drop).ConfigureAwait(false);

            if (op != null) await WriteReceipt(repo, op, opVersion, s.Version).ConfigureAwait(false);
            return new WriteCacheDelta(s.RmsId, addedRoutes, drop.Count > 0 ? drop : null, wantPending, wantCont);
        }

        private async Task<bool> EnsureRoute(IKernelRuntimeRepository repo, VehicleSnapshot s, Route r, DateTime now)
        {
            if (_knownRoutes.ContainsKey(r.RouteId)) return false;
            if (await repo.RouteExistsForUpdateAsync(_site, r.RouteId).ConfigureAwait(false)) return true;
            var steps = ToStepRows(_site, r, Map);
            await repo.InsertRouteAsync(ToRouteRow(_site, BuildId, ConfigVersion, s, r, steps, now, Map), steps).ConfigureAwait(false);
            return true;
        }

        private async Task SyncIntent(IKernelRuntimeRepository repo, VehicleSnapshot s, string kind, VehicleIntentModel? want, DateTime now)
        {
            var active = await repo.GetActiveIntentForUpdateAsync(_site, s.RmsId, kind).ConfigureAwait(false);
            if (active != null && want != null && SameIntent(active, want)) return;
            if (active != null)
            {
                string to = active.request_id != null && active.request_id == s.Route?.Job?.RequestId ? "Consumed" : "Cancelled";
                await repo.UpdateIntentStateAsync(active.intent_id, to, active.version + 1, now).ConfigureAwait(false);
            }
            if (want == null) return;
            want.intent_id = Guid.NewGuid();
            want.state = "Active";
            want.version = 1;
            want.updated_at_utc = now;
            await repo.InsertIntentAsync(want).ConfigureAwait(false);
        }

        private async Task<bool> ReceiptExists(IKernelRuntimeRepository repo, KernelOperation op)
        {
            var row = await repo.GetOperationAsync(_site, op.OperationId).ConfigureAwait(false);
            if (row == null) return false;
            if (row.operation_kind != op.Kind || row.rms_id != op.RmsId)
                throw new InvalidOperationException($"操作号 {op.OperationId} 已用于 {row.operation_kind}/车{row.rms_id}，拒绝同号异内容");
            return true;
        }

        private async Task WriteReceipt(IKernelRuntimeRepository repo, KernelOperation op, long committedVersion, long snapshotVersion)
        {
            if (await ReceiptExists(repo, op).ConfigureAwait(false)) return;
            await repo.InsertOperationAsync(new KernelOperationModel
            {
                site_id = _site,
                operation_id = op.OperationId,
                operation_kind = op.Kind,
                rms_id = op.RmsId,
                request_id = op.RequestId,
                payload_hash = Sha256($"{op.Kind}|{op.RmsId}|{op.RequestId}"),
                result_json = JsonSerializer.Serialize(new { committedVersion, snapshotVersion }),
                committed_version = committedVersion,
                at_utc = op.Utc,
            }).ConfigureAwait(false);
        }

        // ==================== 租约 ====================

        public Task SaveLeaseAsync(Lease lease) =>
            Enqueue(lease.OwnerRmsId, () => Tx(repo => UpsertLease(repo, lease, DateTime.UtcNow)));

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

        // ==================== 移动请求账本、认领关闭记录 ====================

        /// <summary>写请求账本：库里的版本不比这次旧就不写。按请求号独立，不和同车的写排队</summary>
        public Task SaveMoveRequestAsync(MoveRequestRecord record) =>
            Tx(repo => repo.UpsertMoveRequestAsync(ToMoveRequestRow(_site, record, Map)));

        /// <summary>写认领关闭记录：已经有了算成功</summary>
        public Task SaveClaimFenceAsync(ClaimFenceRecord fence) =>
            Tx(repo => repo.InsertClaimFenceIfAbsentAsync(ToClaimFenceRow(_site, fence)));

        // ==================== 读与序列 ====================

        public async Task<long> NextRouteSeqAsync()
        {
            await _seqGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_seqNext < _seqEnd) return _seqNext++;
                long first = await Tx(repo => repo.NextRouteSeqRangeAsync(RouteSeqBlockSize), fence: false).ConfigureAwait(false);
                _seqNext = first + 1;
                _seqEnd = first + RouteSeqBlockSize;
                return first;
            }
            finally
            {
                _seqGate.Release();
            }
        }

        public Task<long> GetCommitVersionAsync(int rmsId) =>
            Tx(async repo => (await repo.GetVehicleAsync(_site, rmsId).ConfigureAwait(false))?.commit_version ?? 0L, fence: false);

        public Task<KernelOperationReceipt?> GetOperationAsync(Guid operationId) =>
            Tx<KernelOperationReceipt?>(async repo =>
            {
                var x = await repo.GetOperationAsync(_site, operationId).ConfigureAwait(false);
                return x == null ? null : new KernelOperationReceipt(x.operation_id, x.operation_kind, x.rms_id ?? -1, x.committed_version ?? 0, Utc(x.at_utc));
            }, fence: false);

        public Task<KernelStoreSnapshot> LoadAsync() =>
            Tx(async repo =>
            {
                var raw = await repo.LoadRawSnapshotAsync(_site).ConfigureAwait(false);
                _knownRoutes.Clear();
                foreach (var r in raw.Routes) _knownRoutes[r.route_id] = 1;
                _syncedIntents.Clear();
                VehicleIntentModel? Intent(int rmsId, string kind) => raw.Intents.FirstOrDefault(i => i.rms_id == rmsId && i.intent_kind == kind);
                foreach (var v in raw.Vehicles)
                    _syncedIntents[v.rms_id] = (Intent(v.rms_id, PendingKind), Intent(v.rms_id, ContinuationKind));
                var steps = raw.Steps.ToLookup(x => x.route_id);
                var routes = raw.Routes.ToDictionary(r => r.route_id, r => FromRouteRows(r, steps[r.route_id], Map));
                var leases = raw.Leases.Select(x => FromLeaseRow(x, Map)).ToList();
                var vehicles = raw.Vehicles.Select(v =>
                {
                    var (pending, cont) = _syncedIntents[v.rms_id];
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

        /// <summary>绑定本会话的地图与版本（内核恢复读库前必须调用）</summary>
        public void Bind(SiteMap map, long buildId, long configVersion)
        {
            store.Bind(map, buildId, configVersion);
            deviceTasks.Bind(map);
            jobs.Bind(map);
        }
    }
}
