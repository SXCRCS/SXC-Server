using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 内存版持久化：按车存整行快照（与数据库实现同一套版本规则）+ 资源账本 + 请求账本 + 路线号序列 + 写权令牌。
/// 写都当场完成，内核当场算写成。同一个实例交给新的 SiteRuntime 即可模拟"进程崩溃后重启"。
/// 只给回归验收与离线使用，生产不用（生产配置 RequireStore=true，用 Infrastructure.Repository 的 KernelRepository）
/// </summary>
public sealed class InMemoryKernelStore : IKernelStore {
    /// <summary>每车一整行快照（模拟 vehicle_runtime + vehicle_intent 的 Active 行 + 引用的 route / route_step）</summary>
    public readonly Dictionary<int, VehicleSnapshot> Vehicles = new();
    public readonly Dictionary<Guid, Lease> Leases = new();
    // 路线号持久序列（模拟数据库 SEQUENCE）：只增不减，ResetAll / 重启 / 记录删净都不回退
    public long RouteSeq;

    private const int RouteSeqBlock = 100;
    public Task<(long First, int Count)> TakeRouteSeqAsync() => Task.FromResult(((RouteSeq += RouteSeqBlock) - RouteSeqBlock + 1, RouteSeqBlock));

    /// <summary>
    /// 写一台车（一次"事务"）：快照版本 ≤ 库里版本 = 库里已经够新，什么都不写（真实库用 "WHERE version &lt; @v" 条件更新）；
    /// 否则整行替换，路线、租约、请求账本一起写。写真实库的次序也一样，规则改了两边都要改
    /// </summary>
    public Task SaveVehicleAsync(VehicleWrite w) {
        var s = w.Snapshot;
        if (Vehicles.TryGetValue(s.RmsId, out var cur) && s.Version <= cur.Version) return Task.CompletedTask;
        Vehicles[s.RmsId] = s;
        var routes = new[] { s.Route, s.Residual?.Route }.OfType<Route>().ToList();
        foreach (var r in routes) RouteRows.TryAdd(r.RouteId, (s.RmsId, r, ++_routeRowSeq));
        foreach (var id in RouteRows.Where(x => x.Value.RmsId == s.RmsId && routes.All(r => r.RouteId != x.Key)).Select(x => x.Key).ToList()) RouteRows.Remove(id);
        foreach (var l in w.Leases) Leases[l.LeaseId] = l;
        foreach (var m in w.Moves)
            if (!MoveRequests.TryGetValue(m.RequestId, out var old) || old.Version < m.Version) MoveRequests[m.RequestId] = m;
        return Task.CompletedTask;
    }

    /// <summary>
    /// 路线行（模拟 route / route_step）：路线号 → (所属车, 路线, 写入序)。与数据库实现同口径——快照引用到（当前 / 残余）就插入（不可变，只插不改），
    /// 本车不再引用的同"事务"删除。崩溃留下的无引用行在接管写权时清理
    /// </summary>
    public readonly Dictionary<string, (int RmsId, Route Route, long Seq)> RouteRows = new();
    private long _routeRowSeq;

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

    /// <summary>一次性加载：按登记过的车逐台组装；资源账本只返回未释放的记录。水位记录原样返回，由内核按 RouteId 校验</summary>
    // 车辆即整行快照原样返回（路线带内存里的拍窗；数据库实现不存拍窗，内核重建时补永久窗口）
    public Task<KernelStoreSnapshot> LoadAsync() {
        var vehicles = Vehicles.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
        var leases = Leases.Values.Where(l => l.Status != LeaseStatus.Released).ToList();
        // 账本：全部 fence + state=Admitted 或认领没有 fence 的行（无认领的非 Admitted 行不加载，与数据库实现同口径）
        var fences = ClaimFences.Values.OrderBy(f => f.JobId, StringComparer.Ordinal).ThenBy(f => f.ClaimVersion).ToList();
        var moves = MoveRequests.Values
            .Where(m => m.State == MoveRequestState.Admitted
                        || (m.JobId != null && !ClaimFences.ContainsKey((m.JobId, m.ClaimVersion ?? 0))))
            .OrderBy(m => m.SubmittedUtc).ThenBy(m => m.RequestId, StringComparer.Ordinal).ToList();
        return Task.FromResult(new KernelStoreSnapshot(vehicles, leases, moves, fences));
    }

    // ==================== 移动请求账本 + 认领关闭 fence ====================

    /// <summary>请求账本（模拟 move_request）：请求号 → 行，随所属车一起写，按版本单调覆盖</summary>
    public readonly Dictionary<string, MoveRequestRecord> MoveRequests = new(StringComparer.Ordinal);
    /// <summary>认领关闭 fence（模拟 claim_fence）：(作业号, 认领版本) → 行，只增不删</summary>
    public readonly Dictionary<(string JobId, long ClaimVersion), ClaimFenceRecord> ClaimFences = new();
    /// <summary>已存在视为成功（幂等）</summary>
    public Task SaveClaimFenceAsync(ClaimFenceRecord fence) {
        ClaimFences.TryAdd((fence.JobId, fence.ClaimVersion), fence);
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
