#nullable enable
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using static Kean.Infrastructure.Repository.Kernel.KernelPersistenceConverter;

namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>
/// 调度内核持久化存储服务（IKernelStore + IMapBoundStore）：
/// 保留同车串行链、写权令牌 fencing 校验、死锁重试与整行快照/写组语义，通过 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 调用纯仓储 IKernelRuntimeRepository。
/// </summary>
public sealed class PersistentKernelStore(IBackgroundWorkUnit uow, KernelOptions options) : IKernelStore, IMapBoundStore
{
    private readonly string _site = options.SiteId;
    private long _token;

    public SiteMap? Map { get; set; }
    public long BuildId { get; set; }
    public long ConfigVersion { get; set; }

    public void BindMap(SiteMap map, long buildId, long configVersion)
    {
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
        uow.Execute(async sp =>
        {
            var repo = sp.GetRequiredService<IKernelRuntimeRepository>();
            if (fence) await CheckFence(repo).ConfigureAwait(false);
            return await body(repo).ConfigureAwait(false);
        }, replayable: true);   // shk：仓储写组无外部副作用，允许死锁整体重放（与原执行器一致）【内核集成开发规格§3】

    private Task Tx(Func<IKernelRuntimeRepository, Task> body, bool fence = true) =>
        Tx<bool>(async repo => { await body(repo).ConfigureAwait(false); return true; }, fence);

    private async Task CheckFence(IKernelRuntimeRepository repo)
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
            if (cur == null)
            {
                await repo.InsertSiteRuntimeAsync(new site_runtime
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
                await repo.UpdateSiteRuntimeAsync(new site_runtime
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
            long epoch = await repo.InsertTickEpochAsync(new tick_epoch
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
        Enqueue(write.RmsId, () => Tx(repo => WriteVehicle(repo, write.Snapshot, write.Op, 0, write.DeleteRouteIds)));

    public Task CommitRouteGroupAsync(RouteCommitGroup g) =>
        Enqueue(g.RmsId, () => Tx(async repo =>
        {
            var curRow = await repo.GetVehicleForUpdateAsync(_site, g.RmsId).ConfigureAwait(false);
            long? cur = curRow?.commit_version;
            if (cur is long cv && g.CommitVersion <= cv)
            {
                if (g.Op != null && await ReceiptExists(repo, g.Op).ConfigureAwait(false)) return;
                throw new InvalidOperationException($"车{g.RmsId} 写组提交版本 {g.CommitVersion} 不大于库里的 {cv}，拒绝");
            }
            await WriteVehicle(repo, g.Snapshot, g.Op, g.CommitVersion, g.DeleteRouteId is { } d ? new[] { d } : null).ConfigureAwait(false);
        }));

    public Task CommitGrantAsync(GrantCommitGroup g) =>
        Enqueue(g.RmsId, () => Tx(async repo =>
        {
            var now = DateTime.UtcNow;
            await WriteVehicle(repo, g.Snapshot, g.Op, g.GrantedStep, null).ConfigureAwait(false);
            foreach (var l in g.Acquired) await UpsertLease(repo, l, now).ConfigureAwait(false);
        }));

    private async Task WriteVehicle(IKernelRuntimeRepository repo, VehicleSnapshot s, KernelOperation? op, long opVersion, IReadOnlyList<string>? deleteRouteIds)
    {
        var now = DateTime.UtcNow;
        var cur = await repo.GetVehicleForUpdateAsync(_site, s.RmsId).ConfigureAwait(false);
        if (cur != null && s.Version <= cur.version)
        {
            if (s.Version == cur.version && s.LastOperationId != cur.last_operation_id)
                throw new InvalidOperationException($"车{s.RmsId} 快照版本 {s.Version} 与库里相同但内容不同（操作号不同），拒绝");
            return;
        }

        foreach (var r in new[] { s.Route, s.Residual?.Route }.Where(x => x != null))
            await EnsureRoute(repo, s, r!, now).ConfigureAwait(false);

        var row = ToRow(_site, s, now, Map);
        if (cur == null)
            await repo.InsertVehicleAsync(row).ConfigureAwait(false);
        else
            await repo.UpdateVehicleAsync(row).ConfigureAwait(false);

        var geo = new CellGeo(Map, s.LastConfirmed.Layer);
        await SyncIntent(repo, s, PendingKind, s.Pending == null ? null : ToIntentRow(_site, s.RmsId, geo, s.Pending), now).ConfigureAwait(false);
        await SyncIntent(repo, s, ContinuationKind, s.Continuation == null ? null : ToIntentRow(_site, s.RmsId, geo, s.Continuation), now).ConfigureAwait(false);

        var keep = new HashSet<string>(new[] { s.Route?.RouteId, s.Residual?.Route.RouteId }.Where(x => x != null)!);
        var drop = new[] { cur?.current_route_id, cur?.residual_route_id }.Concat(deleteRouteIds ?? Array.Empty<string>())
            .Where(x => x != null && !keep.Contains(x!))
            .Select(x => x!)
            .Distinct()
            .ToList();
        if (drop.Count > 0)
            await repo.DeleteUnreferencedRoutesAsync(_site, drop).ConfigureAwait(false);

        if (op != null) await WriteReceipt(repo, op, opVersion, s.Version).ConfigureAwait(false);
    }

    private async Task EnsureRoute(IKernelRuntimeRepository repo, VehicleSnapshot s, Route r, DateTime now)
    {
        if (await repo.RouteExistsForUpdateAsync(_site, r.RouteId).ConfigureAwait(false)) return;
        var steps = ToStepRows(_site, r, Map);
        await repo.InsertRouteAsync(ToRouteRow(_site, BuildId, ConfigVersion, s, r, steps, now, Map), steps).ConfigureAwait(false);
    }

    private async Task SyncIntent(IKernelRuntimeRepository repo, VehicleSnapshot s, string kind, vehicle_intent? want, DateTime now)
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
        await repo.InsertOperationAsync(new kernel_operation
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

    // ==================== 读与序列 ====================

    public Task<long> NextRouteSeqAsync() =>
        Tx(repo => repo.NextRouteSeqAsync(), fence: false);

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
            var steps = raw.Steps.ToLookup(x => x.route_id);
            var routeMap = raw.Routes.ToDictionary(r => r.route_id, r => FromRouteRows(r, steps[r.route_id].ToList(), Map));
            var leases = raw.Leases.Select(x => FromLeaseRow(x, Map)).ToList();
            var vehicles = raw.Vehicles.Select(r => FromRow(
                r,
                routeMap,
                raw.Intents.Where(i => i.rms_id == r.rms_id && i.intent_kind == PendingKind).Select(x => ToPending(x, Map)).FirstOrDefault(),
                raw.Intents.Where(i => i.rms_id == r.rms_id && i.intent_kind == ContinuationKind).Select(x => ToContinuation(x, Map)).FirstOrDefault(),
                Map)).ToList();
            return new KernelStoreSnapshot(vehicles, leases);
        }, fence: false);
}
