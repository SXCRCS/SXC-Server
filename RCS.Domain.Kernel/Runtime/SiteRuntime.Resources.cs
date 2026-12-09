// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Resources.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节8.1-Shk-资源类型】资源申请判据与释放规则（方案 §8.1、§8.2）。
// yzc: 解耦纪律：段许可（Permit）只调 ClaimsForStep 取"本步要申请什么 / 谁挡"，兼容性判定、排序、全成或全败都在 ResourceLedger；
// yzc: 释放只有 ReconcileLeases 一个规则入口（事件后即时、每拍兜底、重启后扫描都调它），ReleaseAllLeases 只给人工登记位置用。
public sealed partial class SiteRuntime {

    // ==================== 申请（判据③④试算）====================

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】第 s 步需要申请的账本资源（§8.1"需要"判据），逐个试算，挡住即返回阻塞方；通过的加入 pending（签发时一次 TryAcquire）。
    /// yzc:   ③ 巷道：第 s 步的格在巷道内且本车未持有 → 方向 = 本步在巷道内的走向（下一步仍在同巷道看序号增减；否则按入口端判）；
    /// yzc:   ④ 设施：Footprint(s) ∩ 成员格 ≠ ∅（提升机各层口、充电位），或适配器在 Route.Needs 声明了 (s, 资源)。
    /// yzc: 本车已持有、或本次签发里更早的步已申请过的资源不重复申请。只读：不改账本
    /// </summary>
    private PermitBlocker? ClaimResourcesForStep(VehicleRuntime v, Route r, int s, List<ResourceClaim> pending, IReadOnlySet<int> myOcc) {
        int cell = r.Poses[s].CellIdx;

        // ---- ③ 巷道方向锁 ----
        if (_lanes.TryGet(cell, out var lane, out int idx)) {
            var res = Resource.Lane(lane.LaneId);
            // yzc: D-15 修复：条件是"本车还没持有该巷道方向锁"——车起步时已在巷道内也要申请
            if (!_ledger.Holds(v.RmsId, res) && !pending.Any(p => p.Resource == res)) {
                DirectionMask dir;
                if (s + 1 <= r.LastStep && _lanes.TryGet(r.Poses[s + 1].CellIdx, out var nl, out int nidx) && nl.LaneId == lane.LaneId)
                    dir = nidx > idx ? DirectionMask.Positive : DirectionMask.Negative;
                else dir = idx == 0 ? DirectionMask.Positive : DirectionMask.Negative;
                var claim = new ResourceClaim(res, dir, s);
                if (_ledger.Check(v.RmsId, claim, myOcc) is { } b) return new PermitBlocker(b.BlockedByRmsId, s, b.Reason, b.All);   // yzc: 【章节9.1-Shk-死锁与活性】L1：带上全部阻塞车
                pending.Add(claim);
            }
        }

        // ---- ④ 设施（独占）：成员格推出的 ∪ 适配器声明的 ----
        IEnumerable<Resource> needs = v.FootprintOf(r, s).SelectMany(c => _catalog.FacilitiesAt(c)).Select(f => f.Resource);
        if (r.Needs.Count > 0) needs = needs.Concat(r.Needs.Where(n => n.Step == s).Select(n => n.Resource.Normalize()));
        foreach (var res in needs.Distinct()) {
            if (_ledger.Holds(v.RmsId, res) || pending.Any(p => p.Resource == res)) continue;
            var claim = new ResourceClaim(res, DirectionMask.None, s);
            if (_ledger.Check(v.RmsId, claim, myOcc) is { } b) return new PermitBlocker(b.BlockedByRmsId, s, b.Reason, b.All);   // yzc: 【章节9.1-Shk-死锁与活性】L1：带上全部阻塞车
            pending.Add(claim);
        }
        return null;
    }

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】④b 区域限额（§8.15，派生约束，不进账本）：第 s 步的格所属区域里，"执行期占用与区域相交"的他车数 ≥ 容量 → ZoneFull。
    /// yzc: 本车当前占用已与区域相交 → 不受限（已经在里面，挡它只会让区内的车互相等死）。停驻车（空闲）是否计入按区域配置 CountParked；
    /// yzc: 冻结车两种口径都计入。区域可重叠，同一格要过多个区域。阻塞方取第一台计入的车（等待图对区域按"或"边处理，§9.1）
    /// </summary>
    private PermitBlocker? ZoneBlocker(VehicleRuntime v, int s, int cell, IReadOnlyList<OtherOcc> others, IReadOnlySet<int> myOcc) {
        foreach (var (zone, zoneCells) in _zones.Of(cell)) {
            if (myOcc.Overlaps(zoneCells)) continue;
            VehicleRuntime? first = null;
            var counted = new List<int>();   // yzc: 【章节9.1-Shk-死锁与活性】L1：全部计入车（区域满额 = "任一"边，任一离开即可进）
            int count = 0;
            foreach (var o in others) {
                if (!zone.CountParked && o.U.State == VehicleState.Idle) continue;
                if (o.Occ.Overlaps(zoneCells)) { count++; first ??= o.U; if (!counted.Contains(o.U.RmsId)) counted.Add(o.U.RmsId); }
            }
            if (count >= zone.Capacity) return new PermitBlocker(first?.RmsId, s, WaitReason.ZoneFull, counted);
        }
        return null;
    }

    // ==================== 释放（规则释放：执行期占用的纯函数）====================

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】按类别的释放规则（§8.1），对一台车判一次：
    /// yzc:   设施（提升机 / 充电位）：执行期占用（含车尾、残余、附加冻结格）与成员格不相交 → 释放；空闲 / 冻结车只要还压着就继续持有（"无离开证据不释放"）；
    /// yzc:   巷道：执行期占用与巷道不相交，或车没有活跃路线且没有残余 → 释放（停驻车只靠物理占用挡路）。
    /// yzc: 触发：占用可能缩小的事件之后 + 每拍兜底（Pump）+ 重启后扫描。释放写入异步、可丢——丢了重启时这条规则会再判一次
    /// </summary>
    private void ReconcileLeases(VehicleRuntime v) {
        var owned = _ledger.OwnedBy(v.RmsId);
        if (owned.Count == 0) return;
        var occ = v.OccupiedCells();
        bool moving = v.Route != null || v.Residual != null;
        foreach (var l in owned.ToList()) {
            bool keep = l.Resource.Kind switch {
                ResourceKind.Lane => moving && occ.Overlaps(_catalog.CellsOf(l.Resource)),
                ResourceKind.Lift or ResourceKind.ChargingPoint => occ.Overlaps(_catalog.CellsOf(l.Resource)),
                _ => false,
            };
            if (keep) continue;
            // yzc: 【章节8.2-Shk-两层占用】释放写入异步（只缩小，丢了重启重扫）。被它挡住的许可由每拍 Reevaluate 重判；
            // yzc: 设施释放会改变规划投影（多格设施的成员格，§7.3），场地变化版本加一，让排队请求重试；巷道锁不进规划，不动版本
            if (_ledger.Release(l.LeaseId) is not { } rel) continue;
            ObserveAsyncWrite(_store.SaveLeaseAsync(rel), -1, "租约释放");   // shk：释放墓碑异步写失败入观测队列告警（重启重扫仍会补齐）【迁移方案§5-C-2】
            if (rel.Resource.IsFacility) _changeVersion++;
        }
    }

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】全场扫描（每拍兜底、重启后）：每台车判一次释放规则；持有车不存在的无主租约直接释放并告警（车不存在 = 没有物理占用）
    /// </summary>
    private void ReconcileAllLeases() {
        foreach (int owner in _ledger.Owners.ToList()) {
            if (_vehicles.TryGetValue(owner, out var v)) { ReconcileLeases(v); continue; }
            foreach (var l in _ledger.OwnedBy(owner).ToList()) {
                if (_ledger.Release(l.LeaseId) is not { } rel) continue;
                WaitStore(_store.SaveLeaseAsync(rel), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
                Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, owner, $"资源 {l.Resource} 的持有车{owner} 不存在，无主租约已释放（{l.Reason}）");
            }
        }
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】§8.13 ③ 释放该车全部资源持有（不论车是否仍在资源范围内）；同步写释放（人工处置要可追溯）</summary>
    private void ReleaseAllLeases(VehicleRuntime v) {
        foreach (var l in _ledger.OwnedBy(v.RmsId).ToList())
            if (_ledger.Release(l.LeaseId) is { } rel) WaitStore(_store.SaveLeaseAsync(rel), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
    }

    // ==================== 人工：设施停用 / 恢复 ====================

    /// <summary>
    /// yzc: 【章节8.1-Shk-资源类型】停用设施（§8.13）：只接受资源目录里的设施；同步落库带审计。已持有的车不收回（它可能正压着成员格），
    /// yzc: 之后新的签发不再给出需要它的步；规划投影把它的成员格当永久障碍（已压着的车除外）
    /// </summary>
    private void ManualQuarantineFacility(Resource res, string reason) {
        res = res.Normalize();
        if (!res.IsFacility || !_catalog.TryGetFacility(res, out var f)) {
            Raise(AlarmLevel.Warning, AlarmKind.ManualAction, null, $"拒绝停用 {res}：不是资源目录里的设施（格请用隔离格，巷道请隔离其格）");
            return;
        }
        var l = _ledger.Quarantine(res, _clock.UtcNow, reason);
        WaitStore(_store.SaveLeaseAsync(l), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        Raise(AlarmLevel.Warning, AlarmKind.ManualAction, null, $"人工停用设施 {f.Code}（{res}）：{reason}");
    }

    /// <summary>yzc: 【章节8.1-Shk-资源类型】恢复设施：解除隔离、同步落库，立即重评估（被它挡住的车可能马上能走）</summary>
    private void ManualReleaseFacility(Resource res) {
        res = res.Normalize();
        var released = _ledger.ReleaseQuarantine(res);
        if (released.Count == 0) { Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, $"{res} 未处于停用状态，无需恢复"); return; }
        foreach (var l in released) WaitStore(_store.SaveLeaseAsync(l), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, $"恢复设施 {res}");
        Reevaluate();
    }
}
