using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 资源租约：本步资源申请试算（巷道方向锁、设施独占）、
/// 规则释放 ReconcileLeases（唯一释放规则入口）/ 全场兜底扫描 / 人工登记以后的释放、设施人工停用与恢复。
/// 兼容性判定、排序、全成或全败都在 ResourceLedger；本类只做申请判据与释放规则。只在循环线程上调用，不回调上层领域服务
/// （恢复设施后的重评估由调用方执行）。
/// </summary>
internal sealed class LeaseService(RuntimeContext ctx, RequestTracker requests)
{
    private readonly ResourceCatalog _catalog = ctx.Catalog;
    private readonly ResourceLedger _ledger = ctx.Ledger;
    private readonly LaneIndex _lanes = ctx.Lanes;
    private readonly IClock _clock = ctx.Clock;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly SiteState _state = ctx.State;
    private readonly StoreQueue _saves = ctx.Saves;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly RequestTracker _requests = requests;
    private readonly LiftZone _lifts = ctx.Lifts;
    private readonly SpotMap _spots = ctx.Spots;

    /// <summary>
    /// 第 s 步需要申请的账本资源（"需要"判据），逐个试算，挡住即返回阻塞方；通过的加入 pending（签发时一次 TryAcquire）。
    /// ③ 巷道：第 s 步的格在巷道内且本车未持有（车起步时已在巷道内也要申请）→ 方向 = 本步在巷道内的走向（下一步仍在同巷道看序号增减；否则按入口端判）；
    /// ④ 设施：Footprint(s) ∩ 成员格 ≠ ∅（提升机各层口、充电位），或适配器在 Route.Needs 声明了 (s, 资源)。
    /// 本车已持有、或本次签发里更早的步已申请过的资源不重复申请。只读：不改账本
    /// </summary>
    public PermitBlocker? ClaimResourcesForStep(VehicleRuntime v, Route r, int s, List<ResourceClaim> pending, IReadOnlySet<int> myOcc) {
        int cell = r.Poses[s].CellIdx;

        // ---- ③ 巷道 ----
        if (_lanes.TryGet(cell, out var lane, out int idx) && Resource.Lane(lane.LaneId) is var laneRes && !Has(laneRes)) {
            bool up = s + 1 <= r.LastStep && _lanes.TryGet(r.Poses[s + 1].CellIdx, out var nl, out int nidx) && nl.LaneId == lane.LaneId ? nidx > idx : idx == 0;
            if (Claim(new ResourceClaim(laneRes, up ? DirectionMask.Positive : DirectionMask.Negative, s, Follow: Follows(v, r, s, lane, idx))) is { } b) return b;
        }

        // ---- ④ 设施（独占）：成员格推出的 ∪ 适配器声明的 ----
        IEnumerable<Resource> needs = v.FootprintOf(r, s).SelectMany(c => _catalog.FacilitiesAt(c)).Select(f => f.Resource);
        if (r.Needs.Count > 0) needs = needs.Concat(r.Needs.Where(n => n.Step == s).Select(n => n.Resource.Normalize()));
        foreach (var res in needs.Distinct()) {
            // 占着它、还没开到提升机口就停用了：也不让进，换一台乘；已经在口里的照常做完
            if (Has(res) && !(res.Kind == ResourceKind.Lift && _ledger.IsQuarantined(res) && !_lifts.Inside(v))) continue;
            // 占了这台提升机会和提升机口里的车互相等死的，先让里面的车用
            if (res.Kind == ResourceKind.Lift && _lifts.Ring(v, lift: res) is int inside) return new PermitBlocker(inside, s, WaitReason.ResourceBusy);
            if (Claim(new ResourceClaim(res, DirectionMask.None, s)) is { } b) return b;
        }
        return null;

        bool Has(Resource res) => _ledger.Holds(v.RmsId, res) || pending.Any(p => p.Resource == res);
        PermitBlocker? Claim(ResourceClaim claim) {
            if (_ledger.Check(v.RmsId, claim, myOcc) is { } b) return new PermitBlocker(b.BlockedByRmsId, s, b.Reason, b.All);
            pending.Add(claim);
            return null;
        }
    }

    /// <summary>
    /// 双通道里还有车，能不能跟着进（用户 2026-12-22 定）：里面的车都在往另一头开、会从那头出去，而且离本车要停的格中间至少空一格。
    /// 单通道、里面的车从本车进来的这头出去、还没走开的，都要等它整车离开通道
    /// </summary>
    private bool Follows(VehicleRuntime v, Route r, int s, Lane lane, int idx) {
        int far = lane.Cells.Count - 1;
        if (!_spots.IsThroughLane(lane.Cells[idx]) || idx != 0 && idx != far) return false;
        int dir = idx == 0 ? 1 : -1, to = idx;
        for (int i = s; i <= r.LastStep && IndexIn(r.Poses[i].CellIdx) is int at; i++) to = at;
        return _ledger.HoldersOf(Resource.Lane(lane.LaneId)).All(h => h.OwnerRmsId == v.RmsId || _vehicles.TryGetValue(h.OwnerRmsId, out var u) && Leaving(u));

        int? IndexIn(int cell) => _lanes.TryGet(cell, out var l, out int i) && l.LaneId == lane.LaneId ? i : null;
        bool Leaving(VehicleRuntime u) {
            if (u.IsFrozen || u.IsStalled || u.IsClosing || u.CancelRequested || u.Residual != null || u.Route is not { } ur) return false;
            var path = ur.Poses.Skip(Math.Max(0, u.ConfirmedStep)).Select(p => IndexIn(p.CellIdx)).ToList();
            var inside = path.TakeWhile(i => i is not null).Select(i => i!.Value).ToList();
            return inside.Count < path.Count && path.Skip(inside.Count).All(i => i is null) && inside.Zip(inside.Skip(1)).All(x => (x.Second - x.First) * dir >= 0)
                && (inside.Count == 0 || inside[^1] == (dir > 0 ? far : 0)) && u.OccupiedCells().Select(IndexIn).OfType<int>().All(i => (i - to) * dir >= 2);
        }
    }

    /// <summary>
    /// 按类别的释放规则，对一台车判一次：
    /// 设施（提升机 / 充电位）：执行期占用（含车尾、残余、附加冻结格）与成员格不相交 → 释放；空闲 / 冻结车只要还压着就继续持有（"无离开证据不释放"）；
    /// 巷道：执行期占用与巷道不相交，或车没有活跃路线、没有残余、不在取放货、也不是驮着货在排队 → 释放（停驻车只靠物理占用挡路，不占巷道，免得锁死）。
    /// 触发：占用可能缩小的事件之后 + 每拍兜底（Pump）+ 重启后扫描。释放晚写、没写进去都没关系：重启时这条规则会再判一次
    /// </summary>
    public void ReconcileLeases(VehicleRuntime v) {
        var owned = _ledger.OwnedBy(v.RmsId);
        if (owned.Count == 0) return;
        var occ = v.OccupiedCells();
        if (!_requests.InService(v)) v.ServiceClaim = null;   // 作业做完、取消或解绑
        bool moving = v.Route != null || v.Residual != null || v.ServiceClaim != null || v.Load == LoadState.Loaded && RequestTracker.WaitingGoal(v) != null;
        foreach (var l in owned.ToList()) {
            bool keep = l.Resource.Kind switch {
                ResourceKind.Lane => moving && occ.Overlaps(_catalog.CellsOf(l.Resource)),
                // 提升机：路线开始就经 Route.Needs 占住；车压着梯格、或执行器还没报"换层结束"（车离开层间线并写过出车完成 6）就不释放
                ResourceKind.Lift => occ.Overlaps(_catalog.CellsOf(l.Resource)) || !v.LiftsReleased.Contains(l.Resource.Id),
                ResourceKind.ChargingPoint => occ.Overlaps(_catalog.CellsOf(l.Resource)),
                _ => false,
            };
            if (keep) continue;
            // 被它挡住的许可由每拍 Reevaluate 重判；
            // 设施释放会改变规划投影（多格设施的成员格），场地变化版本加一，让排队请求重试；巷道锁不进规划，不动版本
            if (_ledger.Release(l.LeaseId) is not { } rel) continue;
            if (rel.Resource.Kind == ResourceKind.Lift) v.LiftsReleased.Remove(rel.Resource.Id);   // 下次再占这台提升机时重新等执行器报换层结束
            _saves.SaveLease(rel);
            if (rel.Resource.IsFacility) _state.ChangeVersion++;
        }
    }

    /// <summary>
    /// 执行器报"换层结束"（车已离开提升机格和层间线格；或人工结束换层，车确实在外面）：记下后按释放规则判一次。
    /// 本车没持有这台提升机的租约就不记（防止残留标记让下次占用一拿到就被释放）。
    /// 换了路线、新路线已经占着这台提升机还没乘：报的是旧路线那次，不能放，放了别的车会同时来叫梯
    /// </summary>
    public void OnLiftReleased(VehicleRuntime v, int liftId) {
        var lift = Resource.Lift(liftId).Normalize();
        if (!_ledger.Holds(v.RmsId, lift) || v.GrantedStep >= 1 && _lifts.WillRide(v, lift)) return;
        v.LiftsReleased.Add(liftId);
        ReconcileLeases(v);
    }

    /// <summary>
    /// 全场扫描（每拍兜底、重启后）：每台车判一次释放规则；持有车不存在的无主租约直接释放并告警（车不存在 = 没有物理占用）
    /// </summary>
    public void ReconcileAllLeases() {
        foreach (int owner in _ledger.Owners.ToList()) {
            if (_vehicles.TryGetValue(owner, out var v)) { _guard.Run("释放资源", owner, () => ReconcileLeases(v)); continue; }
            foreach (var l in _ledger.OwnedBy(owner).ToList()) _guard.Run("释放无主资源", owner, () => {
                if (_ledger.Release(l.LeaseId) is not { } rel) return;
                _saves.SaveLease(rel);
                _journal.Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, owner, $"资源 {l.Resource} 的持有车{owner} 不存在，无主租约已释放（{l.Reason}）");
            });
        }
    }

    /// <summary>
    /// 人工登记位置以后：按新位置判一次释放规则。提升机照样要等执行器报"换层结束"，PLC 可能还锁着给这台车用，先放了别的车会来抢同一台；
    /// 车不在线、登记的格又不在轿厢里的，执行器报不上来，按已经报过算，不然这台提升机永远占着
    /// </summary>
    public void ReleaseOnRegister(VehicleRuntime v) {
        if (!v.Online && !_lifts.InCabin(v.LastConfirmed.CellIdx))
            v.LiftsReleased.UnionWith(_ledger.OwnedBy(v.RmsId).Where(l => l.Resource.Kind == ResourceKind.Lift).Select(l => l.Resource.Id));
        ReconcileLeases(v);
    }

    /// <summary>
    /// 停用设施：只接受资源目录里的设施；带审计。已持有的车不收回（它可能正压着成员格；提升机还没开到口上的不放行进去，见 ClaimResourcesForStep），
    /// 之后新的签发不再给出需要它的步；规划投影把它的成员格当永久障碍（已压着的车除外）
    /// </summary>
    public void ManualQuarantineFacility(Resource res, string reason) {
        res = res.Normalize();
        if (!res.IsFacility || !_catalog.TryGetFacility(res, out var f)) {
            _journal.Raise(AlarmLevel.Warning, AlarmKind.ManualAction, null, $"拒绝停用 {res}：不是资源目录里的设施（格请用隔离格，巷道请隔离其格）");
            return;
        }
        _saves.SaveLease(_ledger.Quarantine(res, _clock.UtcNow, reason));
        _journal.Raise(AlarmLevel.Warning, AlarmKind.ManualAction, null, $"人工停用设施 {f.Code}（{res}）：{reason}");
    }

    /// <summary>恢复设施：解除隔离，立即重评估（被它挡住的车可能马上能走；返回 true = 已恢复，调用方随即 Reevaluate）</summary>
    public bool ManualReleaseFacility(Resource res) {
        res = res.Normalize();
        var released = _ledger.ReleaseQuarantine(res);
        if (released.Count == 0) { _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, $"{res} 未处于停用状态，无需恢复"); return false; }
        foreach (var l in released) _saves.SaveLease(l);
        _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, null, $"恢复设施 {res}");
        return true;
    }
}
