using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services;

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
        long? token = rt?.FencingToken;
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
            long t = (cur?.FencingToken ?? 0) + 1;
            if (cur == null)
            {
                await repo.InsertSiteRuntimeAsync(new SiteRuntimeModel
                {
                    SiteId = _site,
                    WriterInstanceId = writerInstanceId,
                    FencingToken = t,
                    WriterHeartbeatUtc = now,
                    Paused = false,
                    RunState = "Recovering",
                    BuildId = BuildId,
                    ConfigVersion = ConfigVersion,
                    ActiveEpochId = 0,
                    Version = 1,
                    UpdatedAtUtc = now,
                }).ConfigureAwait(false);
            }
            else
            {
                await repo.UpdateSiteRuntimeAsync(new SiteRuntimeModel
                {
                    SiteId = _site,
                    WriterInstanceId = writerInstanceId,
                    FencingToken = t,
                    WriterHeartbeatUtc = now,
                    Paused = cur.Paused,
                    PauseReason = cur.PauseReason,
                    PauseOpId = cur.PauseOpId,
                    RunState = "Recovering",
                    BuildId = BuildId,
                    ConfigVersion = ConfigVersion,
                    ActiveEpochId = cur.ActiveEpochId,
                    Version = cur.Version + 1,
                    UpdatedAtUtc = now,
                }).ConfigureAwait(false);
            }
            await repo.CloseOpenEpochsAsync(_site, now).ConfigureAwait(false);
            long epoch = await repo.InsertTickEpochAsync(new TickEpochModel
            {
                SiteId = _site,
                WriterInstanceId = writerInstanceId,
                FencingToken = t,
                StartupUtc = now,
                TickMs = (decimal)options.TickMs,
                BuildId = BuildId,
                ConfigVersion = ConfigVersion,
                Note = "取得写权",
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
            long? cur = curRow?.CommitVersion;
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
        if (cur != null && s.Version <= cur.Version)
        {
            if (s.Version == cur.Version && s.LastOperationId != cur.LastOperationId)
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
        var drop = new[] { cur?.CurrentRouteId, cur?.ResidualRouteId }.Concat(deleteRouteIds ?? Array.Empty<string>())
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

    private async Task SyncIntent(IKernelRuntimeRepository repo, VehicleSnapshot s, string kind, VehicleIntentRowModel? want, DateTime now)
    {
        var active = await repo.GetActiveIntentForUpdateAsync(_site, s.RmsId, kind).ConfigureAwait(false);
        if (active != null && want != null && SameIntent(active, want)) return;
        if (active != null)
        {
            string to = active.RequestId != null && active.RequestId == s.Route?.Job?.RequestId ? "Consumed" : "Cancelled";
            await repo.UpdateIntentStateAsync(active.IntentId, to, active.Version + 1, now).ConfigureAwait(false);
        }
        if (want == null) return;
        want.IntentId = Guid.NewGuid();
        want.State = "Active";
        want.Version = 1;
        want.UpdatedAtUtc = now;
        await repo.InsertIntentAsync(want).ConfigureAwait(false);
    }

    private async Task<bool> ReceiptExists(IKernelRuntimeRepository repo, KernelOperation op)
    {
        var row = await repo.GetOperationAsync(_site, op.OperationId).ConfigureAwait(false);
        if (row == null) return false;
        if (row.OperationKind != op.Kind || row.RmsId != op.RmsId)
            throw new InvalidOperationException($"操作号 {op.OperationId} 已用于 {row.OperationKind}/车{row.RmsId}，拒绝同号异内容");
        return true;
    }

    private async Task WriteReceipt(IKernelRuntimeRepository repo, KernelOperation op, long committedVersion, long snapshotVersion)
    {
        if (await ReceiptExists(repo, op).ConfigureAwait(false)) return;
        await repo.InsertOperationAsync(new KernelOperationRowModel
        {
            SiteId = _site,
            OperationId = op.OperationId,
            OperationKind = op.Kind,
            RmsId = op.RmsId,
            RequestId = op.RequestId,
            PayloadHash = Sha256($"{op.Kind}|{op.RmsId}|{op.RequestId}"),
            ResultJson = JsonSerializer.Serialize(new { committedVersion, snapshotVersion }),
            CommittedVersion = committedVersion,
            AtUtc = op.Utc,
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
        if (cur.Status == (byte)LeaseStatus.Released && l.Status != LeaseStatus.Released) return;
        if (cur.Status == (byte)LeaseStatus.Released) row.ReleasedAtUtc = cur.ReleasedAtUtc;
        row.Version = cur.Version + 1;
        await repo.UpdateLeaseAsync(row).ConfigureAwait(false);
    }

    // ==================== 读与序列 ====================

    public Task<long> NextRouteSeqAsync() =>
        Tx(repo => repo.NextRouteSeqAsync(), fence: false);

    public Task<long> GetCommitVersionAsync(int rmsId) =>
        Tx(async repo => (await repo.GetVehicleAsync(_site, rmsId).ConfigureAwait(false))?.CommitVersion ?? 0L, fence: false);

    public Task<KernelOperationReceipt?> GetOperationAsync(Guid operationId) =>
        Tx<KernelOperationReceipt?>(async repo =>
        {
            var x = await repo.GetOperationAsync(_site, operationId).ConfigureAwait(false);
            return x == null ? null : new KernelOperationReceipt(x.OperationId, x.OperationKind, x.RmsId ?? -1, x.CommittedVersion ?? 0, Utc(x.AtUtc));
        }, fence: false);

    public Task<KernelStoreSnapshot> LoadAsync() =>
        Tx(async repo =>
        {
            var raw = await repo.LoadRawSnapshotAsync(_site).ConfigureAwait(false);
            var steps = raw.Steps.ToLookup(x => x.RouteId);
            var routeMap = raw.Routes.ToDictionary(r => r.RouteId, r => FromRouteRows(r, steps[r.RouteId].ToList(), Map));
            var leases = raw.Leases.Select(x => FromLeaseRow(x, Map)).ToList();
            var vehicles = raw.Vehicles.Select(r => FromRow(
                r,
                routeMap,
                raw.Intents.Where(i => i.RmsId == r.RmsId && i.IntentKind == PendingKind).Select(x => ToPending(x, Map)).FirstOrDefault(),
                raw.Intents.Where(i => i.RmsId == r.RmsId && i.IntentKind == ContinuationKind).Select(x => ToContinuation(x, Map)).FirstOrDefault(),
                Map)).ToList();
            return new KernelStoreSnapshot(vehicles, leases);
        }, fence: false);
}
