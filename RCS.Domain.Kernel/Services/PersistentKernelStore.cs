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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 调度内核持久化存储服务（IKernelStore + IMapBoundStore）：
    /// 保留同车串行链、写权令牌 fencing 校验、死锁重试与整行快照/写组语义，仓储 IKernelRuntimeRepository 经后台工作单元构造注入（事务走 CommandBus）。Scoped：一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentKernelStore(IBackgroundWorkUnit<IKernelRuntimeRepository> uow, KernelOptions options) : IKernelStore, IMapBoundStore
    {
        private readonly string _site = options.SiteId;
        private long _token;

        // 会话级路线序号号段预取（Hi-Lo）：每次原子向 SQL Server 预取 100 个单调序号，将路线取号打库次数压低 99%
        private const int RouteSeqBlockSize = 100;
        private readonly SemaphoreSlim _seqGate = new(1, 1);
        private long _seqNext;
        private long _seqEnd;

        // 会话级写剪枝缓存（仅在事务提交成功后更新，异常时按车失效，重启建新会话自动清零）：
        // 路线一旦落库即不可变，缓存已入库 route_id 避免高频 CommitGrant/SaveProgress 重复 SELECT route；
        // 缓存上次已同步的 Pending/Continuation 意图模型，未变更时跳过 2 次 SELECT active intent。
        private readonly ConcurrentDictionary<string, byte> _knownRoutes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, (VehicleIntentModel? Pending, VehicleIntentModel? Continuation)> _syncedIntents = new();

        public SiteMap? Map { get; private set; }
        public long BuildId { get; private set; }
        public long ConfigVersion { get; private set; }
        /// <summary>停机前人工暂停了派车（取得写权时读出）</summary>
        public bool Paused { get; private set; }

        /// <summary>
        /// shk：绑定本会话的地图与版本，只能绑一次。作用逻辑：每次启动内核是一个新作用域、一个新实例，
        /// shk：令牌跟着会话实例走，旧会话迟到的写按旧令牌比对库里的新令牌被围栏拒绝【TCP车辆链路补齐方案 T7】
        /// </summary>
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
            }, replayable: true);   // shk：仓储写组无外部副作用，允许死锁整体重放（与原执行器一致）【内核集成开发规格§3】

        private Task Tx(Func<IKernelRuntimeRepository, Task> body, bool fence = true) =>
            Tx<bool>(async repo => { await body(repo).ConfigureAwait(false); return true; }, fence);

        /// <summary>shk：写权围栏：库里的令牌与本会话令牌不一致就拒写；本会话的设备任务台账在它自己的写事务里也调这里【TCP车辆链路补齐方案 T7】</summary>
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
                if (cur == null)
                {
                    await repo.InsertSiteRuntimeAsync(new SiteRuntimeModel
                    {
                        site_id = _site,
                        writer_instance_id = writerInstanceId,
                        fencing_token = t,
                        writer_heartbeat_utc = now,
                        paused = false,
                        run_state = "Recovering",
                        build_id = BuildId,
                        config_version = ConfigVersion,
                        active_epoch_id = 0,
                        version = 1,
                        updated_at_utc = now,
                    }).ConfigureAwait(false);
                }
                else
                {
                    await repo.UpdateSiteRuntimeAsync(new SiteRuntimeModel
                    {
                        site_id = _site,
                        writer_instance_id = writerInstanceId,
                        fencing_token = t,
                        writer_heartbeat_utc = now,
                        paused = cur.paused,
                        pause_reason = cur.pause_reason,
                        pause_op_id = cur.pause_op_id,
                        run_state = "Recovering",
                        build_id = BuildId,
                        config_version = ConfigVersion,
                        active_epoch_id = cur.active_epoch_id,
                        version = cur.version + 1,
                        updated_at_utc = now,
                    }).ConfigureAwait(false);
                }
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
            Enqueue(write.RmsId, () => RunVehicleWriteTx(write.Snapshot, write.Op, 0, write.DeleteRouteIds));

        public Task CommitRouteGroupAsync(RouteCommitGroup g) =>
            Enqueue(g.RmsId, async () =>
            {
                WriteCacheDelta? delta = null;
                try
                {
                    await Tx(async repo =>
                    {
                        var curRow = await repo.GetVehicleForUpdateAsync(_site, g.RmsId).ConfigureAwait(false);
                        long? cur = curRow?.commit_version;
                        if (cur is long cv && g.CommitVersion <= cv)
                        {
                            if (g.Op != null && await ReceiptExists(repo, g.Op).ConfigureAwait(false)) return;
                            throw new InvalidOperationException($"车{g.RmsId} 写组提交版本 {g.CommitVersion} 不大于库里的 {cv}，拒绝");
                        }
                        delta = await WriteVehicle(repo, g.Snapshot, g.Op, g.CommitVersion, g.DeleteRouteId is { } d ? new[] { d } : null).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    ApplyWriteCacheDelta(delta);
                }
                catch
                {
                    _syncedIntents.TryRemove(g.RmsId, out _);
                    throw;
                }
            });

        public Task CommitGrantAsync(GrantCommitGroup g) =>
            Enqueue(g.RmsId, async () =>
            {
                WriteCacheDelta? delta = null;
                try
                {
                    await Tx(async repo =>
                    {
                        var now = DateTime.UtcNow;
                        delta = await WriteVehicle(repo, g.Snapshot, g.Op, g.GrantedStep, null).ConfigureAwait(false);
                        foreach (var l in g.Acquired) await UpsertLease(repo, l, now).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    ApplyWriteCacheDelta(delta);
                }
                catch
                {
                    _syncedIntents.TryRemove(g.RmsId, out _);
                    throw;
                }
            });

        private async Task RunVehicleWriteTx(VehicleSnapshot s, KernelOperation? op, long opVersion, IReadOnlyList<string>? deleteRouteIds)
        {
            WriteCacheDelta? delta = null;
            try
            {
                await Tx(async repo =>
                {
                    delta = await WriteVehicle(repo, s, op, opVersion, deleteRouteIds).ConfigureAwait(false);
                }).ConfigureAwait(false);
                ApplyWriteCacheDelta(delta);
            }
            catch
            {
                _syncedIntents.TryRemove(s.RmsId, out _);
                throw;
            }
        }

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
            if (cur == null)
                await repo.InsertVehicleAsync(row).ConfigureAwait(false);
            else
                await repo.UpdateVehicleAsync(row).ConfigureAwait(false);

            var geo = new CellGeo(Map, s.LastConfirmed.Layer);
            var wantPending = s.Pending == null ? null : ToIntentRow(_site, s.RmsId, geo, s.Pending);
            var wantCont = s.Continuation == null ? null : ToIntentRow(_site, s.RmsId, geo, s.Continuation);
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

        // ==================== shk：【P0-A】移动请求账本 + 认领关闭 fence ====================

        /// <summary>
        /// shk：【P0-A】账本行异步落库：按 version 单调覆盖（库里 version 不小于入参 = 晚到的旧写，不写）；
        /// shk：写前校验写权令牌（走 Tx 骨架）。账本按请求号独立，不进同车串行链
        /// </summary>
        public Task SaveMoveRequestAsync(MoveRequestRecord record) =>
            Tx(repo => repo.UpsertMoveRequestAsync(ToMoveRequestRow(_site, record, Map)));

        /// <summary>shk：【P0-A】认领关闭 fence：已存在视为成功（幂等）；写前校验写权令牌</summary>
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
                foreach (var v in raw.Vehicles)
                {
                    var pRow = raw.Intents.FirstOrDefault(i => i.rms_id == v.rms_id && i.intent_kind == PendingKind);
                    var cRow = raw.Intents.FirstOrDefault(i => i.rms_id == v.rms_id && i.intent_kind == ContinuationKind);
                    _syncedIntents[v.rms_id] = (pRow, cRow);
                }
                var steps = raw.Steps.ToLookup(x => x.route_id);
                var routeMap = raw.Routes.ToDictionary(r => r.route_id, r => FromRouteRows(r, steps[r.route_id].ToList(), Map));
                var leases = raw.Leases.Select(x => FromLeaseRow(x, Map)).ToList();
                var vehicles = raw.Vehicles.Select(r => FromRow(
                    r,
                    routeMap,
                    raw.Intents.Where(i => i.rms_id == r.rms_id && i.intent_kind == PendingKind).Select(x => ToPending(x, Map)).FirstOrDefault(),
                    raw.Intents.Where(i => i.rms_id == r.rms_id && i.intent_kind == ContinuationKind).Select(x => ToContinuation(x, Map)).FirstOrDefault(),
                    Map)).ToList();
                // shk：【P0-A】账本：全部 fence + state=Admitted 或认领没有 fence 的行（过滤在仓储 SQL 里做）
                var fences = (await repo.GetClaimFencesAsync(_site).ConfigureAwait(false)).Select(FromClaimFenceRow).ToList();
                var moves = (await repo.GetOpenMoveRequestsAsync(_site).ConfigureAwait(false)).Select(FromMoveRequestRow).ToList();
                return new KernelStoreSnapshot(vehicles, leases, moves, fences);
            }, fence: false);
    }

    /// <summary>
    /// 一次内核会话的三个存储（Scoped）：同一作用域里构造注入，地图相同、写权令牌共用，随会话释放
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
            deviceTasks.Bind(map, buildId, configVersion);
            jobs.Bind(map, buildId, configVersion);
        }
    }
}
