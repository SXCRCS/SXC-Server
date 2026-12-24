using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 内存版持久化：按车存整行快照（与数据库实现同一套版本规则）+ 资源账本 + 操作回执 + 路线号序列 + 写权令牌。
/// Route 在下发前写、GrantedStep 在返回许可前写、状态与资源账本同步写、ConfirmedStep 可异步写。
/// 补齐车辆登记、最后确认位姿、残余占用、附加冻结格与 LoadAsync，同一个实例交给新的 SiteRuntime
/// 即可模拟"进程崩溃后重启"。换数据库时只替换这个类，内核代码不动。
/// 只给回归验收与离线使用，生产不用（生产配置 RequireStore=true，用 Infrastructure.Repository 的 KernelRepository）
/// </summary>
public sealed class InMemoryKernelStore : IKernelStore {
    /// <summary>每车一整行快照（模拟 vehicle_runtime + vehicle_intent 的 Active 行 + 引用的 route / route_step）</summary>
    public readonly Dictionary<int, VehicleSnapshot> Vehicles = new();
    public readonly Dictionary<Guid, Lease> Leases = new();
    // 路线号持久序列（模拟数据库 SEQUENCE）：只增不减，ResetAll / 重启 / 记录删净都不回退
    public long RouteSeq;

    public Task<long> NextRouteSeqAsync() => Task.FromResult(++RouteSeq);

    /// <summary>
    /// 整行快照写：快照版本 ≤ 库里版本 = 晚到的旧写，整组忽略（真实库用 "WHERE version &lt; @v" 条件更新）；
    /// 否则整行替换并写操作回执。删路线在内存里隐含：快照不再引用即不再加载
    /// </summary>
    public Task SaveVehicleAsync(VehicleWrite w) {
        if (!Accept(w.Snapshot)) return Task.CompletedTask;
        Put(w.Snapshot, w.DeleteRouteIds);
        RecordOperation(w.Op, 0);   // 回执与事实同"事务"写（内存实现里同一调用内完成）
        return Task.CompletedTask;
    }

    /// <summary>版本规则：库里没有这台车或快照版本更大才接受</summary>
    private bool Accept(VehicleSnapshot s) => !Vehicles.TryGetValue(s.RmsId, out var cur) || s.Version > cur.Version;

    /// <summary>
    /// 路线行（模拟 route / route_step）：路线号 → (所属车, 路线, 写入序)。与数据库实现同口径——快照引用到（当前 / 残余）就插入（不可变，只插不改）；
    /// 本次写不再引用、上一行快照还引用的路线（结束 / 覆盖 / 残余走完）同"事务"删除；写入携带的 DeleteRouteIds（对账要删的残留新路线等）无人引用即删；
    /// 仍被引用的一律保留（"任何引用者存活时不得删除"）。崩溃留下的无引用行在接管写权时清理
    /// </summary>
    public readonly Dictionary<string, (int RmsId, Route Route, long Seq)> RouteRows = new();
    private long _routeRowSeq;

    /// <summary>整行替换 + 路线行维护（一次"事务"）</summary>
    private void Put(VehicleSnapshot s, IReadOnlyList<string>? deleteRouteIds) {
        var prev = Vehicles.GetValueOrDefault(s.RmsId);
        Vehicles[s.RmsId] = s;
        foreach (var r in new[] { s.Route, s.Residual?.Route })
            if (r != null && !RouteRows.ContainsKey(r.RouteId)) RouteRows[r.RouteId] = (s.RmsId, r, ++_routeRowSeq);
        var drop = new[] { prev?.Route?.RouteId, prev?.Residual?.Route.RouteId }.Concat(deleteRouteIds ?? Array.Empty<string>());
        foreach (var id in drop)
            if (id != null && id != s.Route?.RouteId && id != s.Residual?.Route.RouteId) RouteRows.Remove(id);
    }

    /// <summary>
    /// 原子写组。内存实现里各字典的赋值不会中途失败，所以整组要么全生效、要么（调用前就抛异常）全不生效；
    /// 真实库在一个事务里写完全部表。提交版本必须严格递增，旧版本的写组直接拒绝（防止重放）
    /// 写组即整行快照（新路线、C=G=0、残余、续程 / 排队 / 进展、待发命令都在快照里）
    /// </summary>
    public Task CommitRouteGroupAsync(RouteCommitGroup g) {
        if (Vehicles.TryGetValue(g.RmsId, out var cur) && g.CommitVersion <= cur.CommitVersion)
            throw new InvalidOperationException($"车{g.RmsId} 写组提交版本 {g.CommitVersion} 不大于库里的 {cur.CommitVersion}，拒绝");
        if (Accept(g.Snapshot)) Put(g.Snapshot, g.DeleteRouteId is { } d ? new[] { d } : null);
        RecordOperation(g.Op, g.CommitVersion);   // 回执与事实同"事务"写（内存实现里同一调用内完成）
        return Task.CompletedTask;
    }

    public Task<long> GetCommitVersionAsync(int rmsId) => Task.FromResult(Vehicles.TryGetValue(rmsId, out var s) ? s.CommitVersion : 0L);

    /// <summary>
    /// 签发写组：内存实现里赋值不会中途失败，整组要么全生效、要么（调用前抛异常）全不生效；
    /// 真实库在一个事务里写租约表与已许可步。不支持事务的后端：先租约、后已许可步
    /// 已许可步随整行快照写
    /// </summary>
    public Task CommitGrantAsync(GrantCommitGroup g) {
        foreach (var l in g.Acquired) Leases[l.LeaseId] = l;
        if (Accept(g.Snapshot)) Put(g.Snapshot, null);
        RecordOperation(g.Op, g.GrantedStep);   // 签发写组回执（版本记已许可步）
        return Task.CompletedTask;
    }

    public Task SaveLeaseAsync(Lease lease) { Leases[lease.LeaseId] = lease; return Task.CompletedTask; }

    // ==================== 写组接口补齐的内存实现 ====================

    /// <summary>当前场地写权令牌（模拟 site_runtime.fencing_token）：每次 AcquireWriterAsync 原子加一</summary>
    public long CurrentWriterToken;
    /// <summary>当前写权实例（模拟 site_runtime.writer_instance_id）</summary>
    public string? CurrentWriterInstance;

    /// <summary>
    /// 取写权：令牌加一并记下实例。内存库被多个内核实例共享（模拟重启），自身不区分调用方，
    /// 所以这里不做写入校验——"旧实例写入被拒"由数据库实现在每个事务里校验，验收里用按实例持有令牌的存储视图模拟
    /// </summary>
    public Task<WriterGrant> AcquireWriterAsync(string writerInstanceId) {
        long token = Interlocked.Increment(ref CurrentWriterToken);
        CurrentWriterInstance = writerInstanceId;
        // 接管写权时清理没有任何车引用的路线行（结束写组失败后被后续整行写取代留下的孤儿；有引用者存活的一律保留）
        var referenced = Vehicles.Values.SelectMany(s => new[] { s.Route?.RouteId, s.Residual?.Route.RouteId }).Where(x => x != null).ToHashSet();
        foreach (var id in RouteRows.Keys.Where(k => !referenced.Contains(k)).ToList()) RouteRows.Remove(id);
        return Task.FromResult(new WriterGrant(token, writerInstanceId, DateTime.UtcNow));
    }

    /// <summary>操作回执（模拟 kernel_operation）：操作号 → 回执；同号异内容拒绝</summary>
    public readonly Dictionary<Guid, KernelOperationReceipt> Operations = new();

    /// <summary>写组提交时记回执；同操作号已存在且种类 / 车号不同 = 同号异内容，拒绝（真实库用主键冲突 + 内容哈希判定）</summary>
    private void RecordOperation(KernelOperation? op, long version) {
        if (op is null) return;
        if (Operations.TryGetValue(op.OperationId, out var old) && (old.Kind != op.Kind || old.RmsId != op.RmsId))
            throw new InvalidOperationException($"操作号 {op.OperationId} 已用于 {old.Kind}/车{old.RmsId}，拒绝同号异内容");
        Operations[op.OperationId] = new KernelOperationReceipt(op.OperationId, op.Kind, op.RmsId, version, op.Utc);
    }

    public Task<KernelOperationReceipt?> GetOperationAsync(Guid operationId) =>
        Task.FromResult(Operations.TryGetValue(operationId, out var r) ? r : null);

    /// <summary>一次性加载：按登记过的车逐台组装；资源账本只返回未释放的记录。水位记录原样返回，由内核按 RouteId 校验</summary>
    // 车辆即整行快照原样返回（路线带内存里的拍窗；数据库实现不存拍窗，内核重建时补永久窗口）
    public Task<KernelStoreSnapshot> LoadAsync() {
        var vehicles = Vehicles.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
        var leases = Leases.Values.Where(l => l.Status != LeaseStatus.Released).ToList();
        // 账本：全部 fence + state=Admitted 或认领没有 fence 的行（无认领的非 Admitted 行不加载，与数据库实现同口径）
        List<MoveRequestRecord> moves;
        List<ClaimFenceRecord> fences;
        lock (_ledgerLock) {
            fences = ClaimFences.Values.OrderBy(f => f.JobId, StringComparer.Ordinal).ThenBy(f => f.ClaimVersion).ToList();
            moves = MoveRequests.Values
                .Where(m => m.State == MoveRequestState.Admitted
                            || (m.JobId != null && !ClaimFences.ContainsKey((m.JobId, m.ClaimVersion ?? 0))))
                .OrderBy(m => m.SubmittedUtc).ThenBy(m => m.RequestId, StringComparer.Ordinal).ToList();
        }
        return Task.FromResult(new KernelStoreSnapshot(vehicles, leases, moves, fences));
    }

    // ==================== 移动请求账本 + 认领关闭 fence ====================

    /// <summary>请求账本（模拟 move_request）：请求号 → 行。账本写可能来自线程池，单独加锁</summary>
    public readonly Dictionary<string, MoveRequestRecord> MoveRequests = new(StringComparer.Ordinal);
    /// <summary>认领关闭 fence（模拟 claim_fence）：(作业号, 认领版本) → 行，只增不删</summary>
    public readonly Dictionary<(string JobId, long ClaimVersion), ClaimFenceRecord> ClaimFences = new();
    private readonly object _ledgerLock = new();

    /// <summary>按版本单调覆盖：库里版本不小于入参 = 晚到的旧写，不写（真实库用版本条件更新）</summary>
    public Task SaveMoveRequestAsync(MoveRequestRecord record) {
        lock (_ledgerLock)
            if (!MoveRequests.TryGetValue(record.RequestId, out var cur) || cur.Version < record.Version)
                MoveRequests[record.RequestId] = record;
        return Task.CompletedTask;
    }

    /// <summary>已存在视为成功（幂等）</summary>
    public Task SaveClaimFenceAsync(ClaimFenceRecord fence) {
        lock (_ledgerLock) ClaimFences.TryAdd((fence.JobId, fence.ClaimVersion), fence);
        return Task.CompletedTask;
    }

    // ==================== 验收读视图（从整行快照派生，只读；与改造前同名字典的键 / 值口径一致，生产不用） ====================

    /// <summary>每车的路线记录：快照引用的当前路线；没有当前路线时取该车尚未删除的最新路线行（无引用残留，待对账 / 接管写权时删）</summary>
    public IReadOnlyDictionary<int, Route> Routes {
        get {
            var d = Pick(s => s.Route);
            foreach (var g in RouteRows.Values.GroupBy(x => x.RmsId))
                if (!d.ContainsKey(g.Key)) d[g.Key] = g.MaxBy(x => x.Seq).Route;
            return d;
        }
    }

    private Dictionary<int, T> Pick<T>(Func<VehicleSnapshot, T?> f) where T : class =>
        Vehicles.Where(kv => f(kv.Value) != null).ToDictionary(kv => kv.Key, kv => f(kv.Value)!);
}
