using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/ResourceLedger.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// yzc: 【章节8.1-Shk-资源类型】一次资源申请：资源（已归一化）、方向（仅巷道）、第几步需要它。段许可判据③④逐步试算产出，签发时一次 TryAcquire
/// </summary>
// Follow = 双通道里的车正从另一头出去，可以跟着进（只对巷道有意义）
internal readonly record struct ResourceClaim(Resource Resource, DirectionMask Direction, int Step, bool Follow = false);

/// <summary>yzc: 【章节8.1-Shk-资源类型】试算 / 申请被挡：阻塞车（隔离为 null）+ 原因（ResourceBusy / LaneDirection / Quarantined）</summary>
// yzc: 【章节9.1-Shk-死锁与活性】L1：增 All = 全部冲突持有者（第一个 = BlockedByRmsId），等待图据此连全部边
internal readonly record struct ResourceBlock(int? BlockedByRmsId, WaitReason Reason, IReadOnlyList<int>? All = null);

/// <summary>yzc: 【章节8.1-Shk-资源类型】TryAcquire 结果：全成（Acquired = 本次新登记的租约，可能为空）或全败（Block = 第一个按序被挡的资源）</summary>
internal readonly record struct AcquireResult(bool Ok, IReadOnlyList<Lease> Acquired, ResourceBlock? Block);

/// <summary>
/// yzc: 【章节8.1-Shk-资源类型】设施（提升机 / 充电位）在资源目录里的定义：归一化后的资源 key、显示码、本层成员格（demo 单层）
/// </summary>
internal sealed record Facility(Resource Resource, string Code, IReadOnlySet<int> Cells);

/// <summary>
/// yzc: 【章节8.1-Shk-资源类型】资源目录（方案 §8.1）：场地配置构建，只读。三类索引——巷道（流向，账本方向锁）、设施（独占，账本持有）、
/// yzc: 区域（限额，派生约束，不进账本）。原 LaneIndex / ZoneIndex 收进来，"格 → 资源"的查询只有这一处。
/// yzc: 地图上未被任何充电位设施覆盖的充电位格，隐含一个"一格一桩"的充电位设施（编码 = 格索引）。编码重复是配置错误，构造即抛
/// </summary>
internal sealed class ResourceCatalog {
    public LaneIndex Lanes { get; }
    public ZoneIndex Zones { get; }
    private readonly Dictionary<Resource, Facility> _facilities = new();
    private readonly Dictionary<int, List<Facility>> _facilitiesByCell = new();

    public ResourceCatalog(SiteMap map) {
        Lanes = new LaneIndex(map);
        Zones = new ZoneIndex(map);
        foreach (var f in map.Facilities ?? Array.Empty<FacilityResource>()) {
            if (f.Kind is not (ResourceKind.Lift or ResourceKind.ChargingPoint))
                throw new InvalidOperationException($"设施 {f.Code} 的类型 {f.Kind} 不是设施类（只允许 Lift / ChargingPoint）");
            var key = new Resource(f.Kind, -1, -1, f.Id);
            // shk：多层：成员格 (层, 本层格号) 换算成全局格号，地图里有的层全收（单层图只有本层，与原来一致）【迁移方案§2.3.10】
            AddFacility(new Facility(key, f.Code, f.Cells.Where(c => map.HasLayer(c.Layer)).Select(c => map.GlobalOf(c.Layer, c.CellIdx)).ToHashSet()));
        }
        // yzc: 【章节8.1-Shk-资源类型】隐含一格一桩：地图充电位格没有被任何充电位设施覆盖时，自动建一个
        var covered = _facilities.Values.Where(f => f.Resource.Kind == ResourceKind.ChargingPoint).SelectMany(f => f.Cells).ToHashSet();
        foreach (var cell in map.Cells.Where(c => c.Type == CellType.Charger && !covered.Contains(c.CellIdx)))
            AddFacility(new Facility(Resource.ChargingPoint(cell.CellIdx), $"CP-{cell.CellIdx}", new HashSet<int> { cell.CellIdx }));
    }

    private void AddFacility(Facility f) {
        if (!_facilities.TryAdd(f.Resource, f))
            throw new InvalidOperationException($"资源目录编码重复：{f.Resource}（{f.Code}）");
        foreach (var c in f.Cells) {
            if (!_facilitiesByCell.TryGetValue(c, out var list)) _facilitiesByCell[c] = list = new();
            list.Add(f);
        }
    }

    public IEnumerable<Facility> Facilities => _facilities.Values;

    /// <summary>yzc: 【章节8.1-Shk-资源类型】该格属于哪些设施（"第 s 步需要"判据：Footprint(s) 的每一格都查一次）</summary>
    public IReadOnlyList<Facility> FacilitiesAt(int cellIdx) =>
        _facilitiesByCell.TryGetValue(cellIdx, out var list) ? list : Array.Empty<Facility>();

    public bool TryGetFacility(Resource res, out Facility facility) => _facilities.TryGetValue(res.Normalize(), out facility!);

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】资源的本层成员格（释放规则用）：巷道 = 巷道格；设施 = 成员格；格 = 本格。
    /// yzc: 目录里找不到（配置已删）返回空集 → 释放规则判"不相交"即释放（只缩小，安全方向）
    /// </summary>
    public IReadOnlySet<int> CellsOf(Resource res) {
        res = res.Normalize();
        return res.Kind switch {
            ResourceKind.Lane => Lanes.CellsOf(res.Id),
            ResourceKind.Cell => new HashSet<int> { res.CellIdx },
            _ => _facilities.TryGetValue(res, out var f) ? f.Cells : EmptySet,
        };
    }

    private static readonly IReadOnlySet<int> EmptySet = new HashSet<int>();
}

/// <summary>
/// yzc: 资源账本（方案 §8.2，T3/T6）——v0.6 的 ResourceLeaseStore 缩到只管非格资源与人工隔离。没有 Cell 硬锁、没有续期、没有 TTL。
/// yzc: 【章节8.2-Shk-两层占用】账本 = 执行层的"共享资源"半边：设施独占持有（提升机 / 充电位）、巷道方向锁、人工隔离（格 / 设施）。
/// yzc: 【章节8.2-Shk-两层占用】区域限额是派生约束，不在这里。内存里只有 Held / Quarantined；释放即删除，返回一条 Released 墓碑由调用方异步落库。
/// yzc: 【章节8.1-Shk-资源类型】所有入口先 Normalize()；按资源、按持有车两个索引，车上不再另存一份持有表（单一真源）。
/// yzc: 只由单写者循环调用，不需要锁。
/// </summary>
internal sealed class ResourceLedger {
    private readonly ResourceCatalog _catalog;
    private readonly Dictionary<Guid, Lease> _byId = new();
    private readonly Dictionary<Resource, List<Lease>> _byResource = new();
    private readonly Dictionary<int, List<Lease>> _byOwner = new();
    // yzc: 【章节13-编排层】"同一串输入消息必然产生同一串输出"：租约号不再用 Guid.NewGuid()（随机），改为 (时钟 UTC 刻度, 本账本递增序号) 拼成；
    // yzc: 时间来自注入的 IClock，回放时相同；进程重启后时钟已前进，与库里旧租约号不会重复（同刻度内靠序号区分）
    private long _leaseSeq;

    private Guid NewLeaseId(DateTime nowUtc) {
        Span<byte> b = stackalloc byte[16];
        BitConverter.TryWriteBytes(b, nowUtc.Ticks);
        BitConverter.TryWriteBytes(b[8..], ++_leaseSeq);
        var id = new Guid(b);
        while (_byId.ContainsKey(id)) { BitConverter.TryWriteBytes(b[8..], ++_leaseSeq); id = new Guid(b); }   // yzc: 防与重建载入的旧租约撞号
        return id;
    }

    public ResourceLedger(ResourceCatalog catalog) { _catalog = catalog; }

    public LaneIndex Lanes => _catalog.Lanes;

    public IReadOnlyCollection<Lease> All => _byId.Values;

    // ==================== 查询 ====================

    /// <summary>yzc: 【章节8.2-Shk-两层占用】某资源当前的持有记录（Held，不含隔离）</summary>
    public IEnumerable<Lease> HoldersOf(Resource res) =>
        _byResource.TryGetValue(res.Normalize(), out var list) ? list.Where(l => l.Status == LeaseStatus.Held) : Enumerable.Empty<Lease>();

    /// <summary>yzc: 【章节8.2-Shk-两层占用】某车持有的全部资源（Held）。车上的"已持有资源"只从这里读</summary>
    public IReadOnlyList<Lease> OwnedBy(int rmsId) =>
        _byOwner.TryGetValue(rmsId, out var list) ? list : Array.Empty<Lease>();

    public IEnumerable<int> Owners => _byOwner.Keys;

    public bool Holds(int rmsId, Resource res) {
        res = res.Normalize();
        return OwnedBy(rmsId).Any(l => l.Resource == res);
    }

    /// <summary>yzc: 【章节8.1-Shk-资源类型】资源（格或设施）是否被人工隔离</summary>
    public bool IsQuarantined(Resource res) =>
        _byResource.TryGetValue(res.Normalize(), out var list) && list.Any(l => l.Status == LeaseStatus.Quarantined);

    /// <summary>yzc: 格是否被人工隔离（方案 §8.11）。只看格级隔离；停用设施的成员格由判据④与规划投影处理</summary>
    public bool IsQuarantined(int cellIdx) =>
        _byId.Values.Any(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell && l.Resource.CellIdx == cellIdx);

    public IEnumerable<int> QuarantinedCells() =>
        _byId.Values.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell).Select(l => l.Resource.CellIdx);

    /// <summary>yzc: 【章节8.1-Shk-资源类型】已停用（隔离）设施的成员格：规划时当永久障碍（本车已压着的格除外，见 PlanningView）</summary>
    public IEnumerable<int> StoppedFacilityCells() =>
        _byId.Values.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.IsFacility)
                    .SelectMany(l => _catalog.CellsOf(l.Resource));

    /// <summary>
    /// yzc: 【章节8.2-Shk-两层占用】被持有的多格设施（成员格 &gt; 1，如提升机多层口、"桩 + 门口"充电位）及其成员格：规划层的资源窗口来源（§7.3）。
    /// yzc: 单格设施不返回——它的成员格就是一格，格投影已等价
    /// </summary>
    public IEnumerable<(Lease Lease, IReadOnlySet<int> Cells)> HeldMultiCellFacilities() {
        foreach (var l in _byId.Values) {
            if (l.Status != LeaseStatus.Held || !l.Resource.IsFacility) continue;
            var cells = _catalog.CellsOf(l.Resource);
            if (cells.Count > 1) yield return (l, cells);
        }
    }

    // ==================== 试算 / 申请 ====================

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】判据③④试算（不登记）：本车申请 claim 是否兼容。
    /// yzc:   设施：已停用 → Quarantined（本车已压着成员格时豁免：停用只禁止新进入，不把里面的车锁死）；被他车持有 → ResourceBusy；
    /// yzc:   巷道：尽头巷道有他车持有，或他车方向与本车相反 → LaneDirection（同向共享）。本车已持有的资源调用方不再申请
    /// </summary>
    public ResourceBlock? Check(int ownerRmsId, ResourceClaim claim, IReadOnlySet<int>? ownerOcc = null) {
        var res = claim.Resource.Normalize();
        switch (res.Kind) {
            case ResourceKind.Lift:
            case ResourceKind.ChargingPoint: {
                if (IsQuarantined(res) && !(ownerOcc != null && ownerOcc.Overlaps(_catalog.CellsOf(res))))
                    return new ResourceBlock(null, WaitReason.Quarantined);
                // yzc: 【章节9.1-Shk-死锁与活性】L1：设施分支收集全部他车持有者（通常一个），去重保序
                var busy = HoldersOf(res).Where(h => h.OwnerRmsId != ownerRmsId).Select(h => h.OwnerRmsId).Distinct().ToList();
                if (busy.Count > 0) return new ResourceBlock(busy[0], WaitReason.ResourceBusy, busy);
                return null;
            }
            case ResourceKind.Lane: {
                // 同一通道一次只进一台车（用户 2026-12-20 确认）；双通道里的车正从另一头出去、又让开了要停的格的，可以跟着进（claim.Follow，LeaseService.Follows）。已经在里面的车不算进，照样让它走，
                // 不然它等里面那台让出通道、里面那台等它走开，谁都动不了；会不会挨着由格的占用和保护格管
                if (claim.Follow || ownerOcc != null && ownerOcc.Overlaps(_catalog.CellsOf(res))) return null;
                // yzc: 【章节9.1-Shk-死锁与活性】L1：要等全部持有者离开，收集全部，去重保序（原来只取第一个，环经第二个持有者时漏判）
                var conflict = HoldersOf(res).Where(h => h.OwnerRmsId != ownerRmsId).Select(h => h.OwnerRmsId).Distinct().ToList();
                if (conflict.Count > 0) return new ResourceBlock(conflict[0], WaitReason.LaneDirection, conflict);
                return null;
            }
            default:
                throw new InvalidOperationException($"资源 {res} 不能被申请持有：格只允许人工隔离（§8.2 合法组合）");
        }
    }

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】一次签发的资源申请：归一化 → 同一资源去重（取最早的步）→ 跳过本车已持有 → 按 (类型, 编码) 全局排序
    /// yzc: → 逐个判兼容 → 全成或全败（不留"半套"持有）。单写者下排序的作用是确定性（回放可复现）与移植到多写者时不引入 ABBA；
    /// yzc: 跨两次签发的"持有并等待"由等待图判环处理（§9.1）。成功只改内存，调用方负责把 Acquired 写进签发写组（失败时逐条 Release 回退）
    /// </summary>
    public AcquireResult TryAcquire(int ownerRmsId, IEnumerable<ResourceClaim> claims, string routeId, DateTime nowUtc,
                                    IReadOnlySet<int>? ownerOcc = null) {
        var ordered = claims
            .Select(c => c with { Resource = c.Resource.Normalize() })
            .GroupBy(c => c.Resource).Select(g => g.OrderBy(c => c.Step).First())
            .Where(c => !Holds(ownerRmsId, c.Resource))
            .OrderBy(c => SortKey(c.Resource))
            .ToList();
        foreach (var c in ordered)
            if (Check(ownerRmsId, c, ownerOcc) is { } b) return new AcquireResult(false, Array.Empty<Lease>(), b);
        var acquired = new List<Lease>(ordered.Count);
        foreach (var c in ordered) {
            string what = c.Resource.Kind == ResourceKind.Lane ? "进入巷道" : _catalog.TryGetFacility(c.Resource, out var f) ? $"进入设施 {f.Code}" : $"申请 {c.Resource}";
            var lease = new Lease(NewLeaseId(nowUtc), c.Resource, ownerRmsId,   // yzc: 【章节13-编排层】租约号确定性生成（不碰随机数）
                                  c.Resource.Kind == ResourceKind.Lane ? c.Direction : DirectionMask.None,
                                  LeaseStatus.Held, nowUtc, $"{what}（{routeId} 第 {c.Step} 步）", routeId, c.Step);
            Add(lease);
            acquired.Add(lease);
        }
        return new AcquireResult(true, acquired, null);
    }

    /// <summary>yzc: 【章节8.1-Shk-资源类型】全局排序键：(类型数值, 编码 / 层, 格)</summary>
    internal static (int, int, int) SortKey(Resource r) => ((int)r.Kind, r.Kind == ResourceKind.Cell ? r.Layer : r.Id, r.CellIdx);

    // ==================== 释放 / 隔离 ====================

    /// <summary>yzc: 唯一正常释放入口，幂等（不存在也视为成功）；返回 Released 墓碑供调用方异步落库</summary>
    public Lease? Release(Guid leaseId) {
        if (!_byId.TryGetValue(leaseId, out var l)) return null;
        Remove(l);
        return l with { Status = LeaseStatus.Released };
    }

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】人工隔离格或设施（设施 = 停用：坏桩、提升机检修）。同一资源已隔离则返回原记录（幂等）。
    /// yzc: 巷道不能隔离（要封巷道就隔离它的格）
    /// </summary>
    public Lease Quarantine(Resource res, DateTime nowUtc, string reason) {
        res = res.Normalize();
        if (res.Kind == ResourceKind.Lane) throw new InvalidOperationException($"巷道 {res} 不能隔离，请隔离其中的格（§8.2 合法组合）");
        if (_byResource.TryGetValue(res, out var list) && list.FirstOrDefault(l => l.Status == LeaseStatus.Quarantined) is { } existing)
            return existing;
        var lease = new Lease(NewLeaseId(nowUtc), res, -1, DirectionMask.None, LeaseStatus.Quarantined, nowUtc, reason);   // yzc: 【章节13-编排层】确定性租约号
        Add(lease);
        return lease;
    }

    /// <summary>yzc: 解除隔离（格或设施）；返回被解除的记录（Released 墓碑）</summary>
    public List<Lease> ReleaseQuarantine(Resource res) {
        res = res.Normalize();
        if (!_byResource.TryGetValue(res, out var list)) return new List<Lease>();
        var hits = list.Where(l => l.Status == LeaseStatus.Quarantined).ToList();
        foreach (var h in hits) Remove(h);
        return hits.Select(h => h with { Status = LeaseStatus.Released }).ToList();
    }

    public void Clear() { _byId.Clear(); _byResource.Clear(); _byOwner.Clear(); }

    /// <summary>yzc: 重启重建（方案 §8.11 ①）：把库里未释放的记录装回账本（资源 key 归一化），不改状态、不生成新 Id</summary>
    public void Restore(Lease lease) {
        if (lease.Status == LeaseStatus.Released) return;
        Add(lease with { Resource = lease.Resource.Normalize() });
    }

    // ==================== 内部：唯一写入点 ====================

    /// <summary>
    /// yzc: 【章节8.2-Shk-两层占用】合法组合校验（§8.2）：格只能被隔离；巷道只能被持有、必须带方向；设施持有无方向、同一设施至多一条持有；
    /// yzc: 隔离的持有车为 -1、持有的持有车 ≥ 0。违者是实现缺陷，直接抛（开发阶段暴露，不静默）
    /// </summary>
    private void Add(Lease l) {
        var r = l.Resource;
        bool ok = l.Status switch {
            LeaseStatus.Quarantined => l.OwnerRmsId == -1 && r.Kind != ResourceKind.Lane,
            LeaseStatus.Held => l.OwnerRmsId >= 0 && r.Kind switch {
                ResourceKind.Lane => l.Direction is DirectionMask.Positive or DirectionMask.Negative or DirectionMask.Both,
                ResourceKind.Lift or ResourceKind.ChargingPoint => !HoldersOf(r).Any(h => h.LeaseId != l.LeaseId),
                _ => false,
            },
            _ => false,
        };
        if (!ok) throw new InvalidOperationException($"资源账本非法记录：{r} 状态 {l.Status} 持有车 {l.OwnerRmsId} 方向 {l.Direction}（§8.2 合法组合）");
        _byId[l.LeaseId] = l;
        if (!_byResource.TryGetValue(r, out var byRes)) _byResource[r] = byRes = new();
        byRes.Add(l);
        if (l.Status == LeaseStatus.Held) {
            if (!_byOwner.TryGetValue(l.OwnerRmsId, out var byOwner)) _byOwner[l.OwnerRmsId] = byOwner = new();
            byOwner.Add(l);
        }
    }

    private void Remove(Lease l) {
        _byId.Remove(l.LeaseId);
        if (_byResource.TryGetValue(l.Resource, out var byRes)) {
            byRes.RemoveAll(x => x.LeaseId == l.LeaseId);
            if (byRes.Count == 0) _byResource.Remove(l.Resource);
        }
        if (_byOwner.TryGetValue(l.OwnerRmsId, out var byOwner)) {
            byOwner.RemoveAll(x => x.LeaseId == l.LeaseId);
            if (byOwner.Count == 0) _byOwner.Remove(l.OwnerRmsId);
        }
    }
}

/// <summary>yzc: 格 → 巷道索引（方案 §8.12，T8）：巷道来自 SiteMap 配置，内核在构建时建索引。【章节8.1-Shk-资源类型】并入资源目录</summary>
internal sealed class LaneIndex {
    private readonly Dictionary<int, (Lane Lane, int Index)> _cellToLane = new();
    private readonly Dictionary<int, (Lane Lane, HashSet<int> Cells)> _byId = new();
    public LaneIndex(SiteMap map) {
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>()) {
            _byId[lane.LaneId] = (lane, lane.Cells.ToHashSet());
            for (int i = 0; i < lane.Cells.Count; i++) _cellToLane[lane.Cells[i]] = (lane, i);
        }
    }
    public bool TryGet(int cellIdx, out Lane lane, out int index) {
        if (_cellToLane.TryGetValue(cellIdx, out var v)) { lane = v.Lane; index = v.Index; return true; }
        lane = null!; index = -1; return false;
    }
    public bool TryGetLane(int laneId, out Lane lane) {
        if (_byId.TryGetValue(laneId, out var v)) { lane = v.Lane; return true; }
        lane = null!; return false;
    }
    /// <summary>保护格：同一子通道 / 子轨道里前后相邻的格。车比货位大，两台车在里面不能挨着；主轨道不算</summary>
    public IEnumerable<int> GuardOf(int cellIdx) {
        if (!_cellToLane.TryGetValue(cellIdx, out var v)) yield break;
        if (v.Index > 0) yield return v.Lane.Cells[v.Index - 1];
        if (v.Index + 1 < v.Lane.Cells.Count) yield return v.Lane.Cells[v.Index + 1];
    }
    public IReadOnlySet<int> CellsOf(int laneId) => _byId.TryGetValue(laneId, out var v) ? v.Cells : new HashSet<int>();
}

/// <summary>
/// yzc: 格 → 区域索引（方案 §8.15）：区域来自 SiteMap.Zones 配置（demo 由 SiteMapGenerator 自动生成）。
/// yzc: 判据④ 只查"这一步的格属于哪些区域"，不扫全表；每个区域自带格集合，便于算"区域内车数"。
/// yzc: 【章节8.1-Shk-资源类型】区域是派生约束：这里只是只读目录，区内车数每次从执行期占用现算，不登记、不落库
/// </summary>
internal sealed class ZoneIndex {
    private readonly Dictionary<int, List<(Zone Zone, HashSet<int> Cells)>> _byCell = new();
    public ZoneIndex(SiteMap map) {
        foreach (var zone in map.Zones ?? Array.Empty<Zone>()) {
            var set = new HashSet<int>(zone.Cells);
            foreach (var c in zone.Cells) {
                if (!_byCell.TryGetValue(c, out var list)) _byCell[c] = list = new();
                list.Add((zone, set));
            }
        }
    }

    /// <summary>该格所属的全部区域（可能多个：区域允许重叠）</summary>
    public IReadOnlyList<(Zone Zone, HashSet<int> Cells)> Of(int cellIdx) =>
        _byCell.TryGetValue(cellIdx, out var list) ? list : Array.Empty<(Zone, HashSet<int>)>();

    public int Count => _byCell.Values.SelectMany(l => l).Select(x => x.Zone.ZoneId).Distinct().Count();
}
