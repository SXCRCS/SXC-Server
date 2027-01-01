using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 业务请求记账：
/// 请求身份、排队槽（SetPending）、进展记账、续程记录、请求生命周期唯一出口（声明结局 → 清扫 → EndRequest）。
/// 内存马上改，写库交给 StoreQueue。只在循环线程上调用；只依赖日志、拍号与共享场地状态，不回调任何上层领域服务。
/// </summary>
internal sealed class RequestTracker(RuntimeContext ctx)
{
    private readonly SiteMap _map = ctx.Map;
    private readonly IClock _clock = ctx.Clock;
    private readonly IKernelStore _store = ctx.Store;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly DistanceCache _dist = ctx.Dist;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly StoreQueue _saves = ctx.Saves;
    private readonly KernelJournal _journal = ctx.Journal;

    /// <summary>当前未结束的业务请求身份：活跃路线 → 排队 → 续程 → 进展记账，取第一个非空的</summary>
    public static string? CurrentRequestId(VehicleRuntime v) =>
        v.Route?.Job?.RequestId ?? v.Pending?.Job.RequestId ?? v.Continuation?.Job.RequestId ?? v.ReqProgress?.RequestId;

    /// <summary>本车是否在任一槽位（续程 → 排队 → 进展记账 → 活跃路线）持有该请求号；持有时返回该槽位记下的原目标</summary>
    public static (bool Held, int? Goal) HeldRequestGoal(VehicleRuntime v, string rid) {
        if (v.Continuation is { } c && c.Job.RequestId == rid) return (true, c.GoalCell);
        if (v.Pending is { } p && p.Job.RequestId == rid) return (true, p.GoalCell);
        if (v.ReqProgress is { } q && q.RequestId == rid) return (true, q.GoalCell);
        if (v.Route is { } r && r.Job?.RequestId == rid) return (true, r.Poses[r.LastStep].CellIdx);
        return (false, null);
    }

    /// <summary>内核生成的请求号；号用完了、新的还没取到返回 null</summary>
    public string? NewRequestId(VehicleRuntime v) => _saves.NewId('Q', v.RmsId);

    /// <summary>车型静态距离（车型松弛动作图上的最少换格数，与占用 / 时间无关），不可达为 DistanceCache.Unreachable</summary>
    public int StaticDistance(VehicleRuntime v, int cell, int goal) => _dist.Get(_map, _map.Layer, v.Model, goal)[cell];

    /// <summary>新请求的进展记账：最好距离 = 当前确认位置到原目标的静态距离</summary>
    public RequestProgressRecord NewProgress(VehicleRuntime v, string requestId, int goal) =>
        new(requestId, goal, StaticDistance(v, v.LastConfirmed.CellIdx, goal), false);

    /// <summary>改进展记账；null = 请求已结束</summary>
    public void SetReqProgress(VehicleRuntime v, RequestProgressRecord? p) {
        v.ReqProgress = p;
        _saves.Mark(v);
    }

    /// <summary>设置 / 撤销普通排队请求（写进库以后业务才拿到 Queued，重启后要能接着排）。
    /// 排队的是新请求时，原请求进展记账一并换成新请求的</summary>
    public void SetPending(VehicleRuntime v, PendingRecord? p) {
        _saves.Mark(v);
        // 新排队顶掉另一个请求的排队 → 旧请求声明"被覆盖"（撤销排队 p = null 的结局由调用方声明）
        if (p != null && v.Pending?.Job.RequestId is string oldRid && oldRid != p.Job.RequestId)
            DeclareEnd(v, oldRid, RequestOutcome.Superseded, null, $"排队被同车新请求 {p.Job.RequestId} 覆盖");
        v.Pending = p;
        // 活跃路线仍在执行原请求时不换记账（否则原请求的进展被新排队请求覆盖）；新请求的记账在它真正提交时由 CommitAndDispatch 新建
        bool activeOwnsProgress = v.Route?.Job?.RequestId is string act && act == v.ReqProgress?.RequestId;
        if (p != null && p.Job.RequestId is string rid && v.ReqProgress?.RequestId != rid && !activeOwnsProgress)
            SetReqProgress(v, NewProgress(v, rid, p.GoalCell));
    }

    /// <summary>撤销排队并按 outcome 结束它的请求（声明随操作收尾生效）</summary>
    public void EndPending(VehicleRuntime v, PendingRecord p, RequestOutcome outcome, string detail) {
        DeclareEnd(v, p.Job.RequestId, outcome, null, detail);
        SetPending(v, null);
        if (v.ReqProgress?.RequestId == p.Job.RequestId) SetReqProgress(v, null);
    }

    /// <summary>新建排队请求——记下请求被接受的 UTC（之后重试 / 改原因都不刷新）</summary>
    public PendingRecord NewPending(int goal, JobContext job, RouteFailReason reason, RoutePurpose purpose = RoutePurpose.BusinessMove) =>
        new(goal, job, reason, AcceptedUtc: _clock.UtcNow, Purpose: purpose);

    /// <summary>
    /// 确认位置后更新进展——只有确认格到原目标的车型静态距离创新低才算进展：堵车处理据此从头再试（JamResolver），并解除待人工。
    /// 原地动作、退远、回到历史位置、下发成功、已许可步增长都不算进展（预计走到 GrantedStep 不算，只认确认位置）
    /// </summary>
    public void UpdateProgressOnConfirm(VehicleRuntime v, int cell) {
        if (v.ReqProgress is not { } p) return;
        int d = StaticDistance(v, cell, p.GoalCell);
        if (d >= p.BestDistance) return;
        SetReqProgress(v, p with { BestDistance = d, Exhausted = false });
    }

    /// <summary>换路、让路以后还留着的排队：同一个请求的（断线回来续跑）随新路线走了，不再留</summary>
    public static PendingRecord? PendingAfterReroute(VehicleRuntime v) => v.Pending?.Job.RequestId == v.Route?.Job?.RequestId ? null : v.Pending;

    /// <summary>没有路线的车在等着去哪：排队目标，其次续程原终点；没有返回 null</summary>
    public static int? WaitingGoal(VehicleRuntime v) => v.Pending?.GoalCell ?? v.Continuation?.GoalCell;

    /// <summary>请求是否处于"待人工"：重启核对时对不上的，等车报空闲或人工恢复</summary>
    public static bool IsManualRequired(VehicleRuntime v) =>
        v.Pending?.ManualRequired == true || v.Continuation?.ManualRequired == true || v.ReqProgress?.Exhausted == true;

    /// <summary>续程是否具备资格：临时路线已结束、车空闲、无残余、不在取消中、没有别的排队</summary>
    public static bool ContinuationEligible(VehicleRuntime v) =>
        v.State == VehicleState.Idle && v.Route == null && v.Residual == null && !v.CancelRequested && v.Pending == null;

    /// <summary>
    /// 人工明确授权恢复自动处理——清除待人工，重试次数清零；请求身份、原目标、原定序键都不变
    /// </summary>
    public void ResumeRequest(VehicleRuntime v) {
        if (v.Pending is { } p) SetPending(v, p with { ManualRequired = false, TimerRetries = 0 });
        if (v.Continuation is { } c) v.Continuation = c with { ManualRequired = false };
        if (v.ReqProgress is { } rp) SetReqProgress(v, rp with { Exhausted = false });
        _saves.Mark(v);
        v.NextRetryTick = _ticks.Now;
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"恢复车{v.RmsId} 请求 {CurrentRequestId(v) ?? "-"} 的自动处理");
    }

    /// <summary>本车执行槽当前持有的请求号（路线 / 排队 / 续程；不含进展记账）</summary>
    public static IEnumerable<string> SlotRequestIds(VehicleRuntime v) {
        if (v.Route?.Job?.RequestId is string a) yield return a;
        if (v.Pending?.Job.RequestId is string b) yield return b;
        if (v.Continuation?.Job.RequestId is string c) yield return c;
    }

    /// <summary>
    /// 写入点声明结局（只在请求真的离开全部执行槽时生效；同一操作内先声明者优先，
    /// 故"完成"在 FinishRequest 里先声明，FinishRoute 的路线终态声明不会覆盖它）
    /// </summary>
    public static void DeclareEnd(VehicleRuntime v, string? requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (requestId != null) v.EndHints.TryAdd(requestId, (outcome, routeId, detail));
    }

    /// <summary>给本车当前全部执行槽里的请求声明同一结局（人工取消 / 人工登记用；仍留在槽里的声明会被丢弃）</summary>
    public static void DeclareEndAll(VehicleRuntime v, RequestOutcome outcome, string detail) {
        foreach (var rid in SlotRequestIds(v).ToList()) DeclareEnd(v, rid, outcome, v.Route?.Job?.RequestId == rid ? v.Route.RouteId : null, detail);
    }

    /// <summary>
    /// 内核操作收尾的请求清扫：离开全部执行槽的请求 → 唯一出口；
    /// 只剩进展记账的请求（旧数据 / 漏清）同样视为结束。清扫自身异常只告警，不影响操作结果
    /// </summary>
    public void SweepRequests() {
        foreach (var v in _vehicles.Values) {
            if (v.HeldRequests.Count == 0 && v.EndHints.Count == 0 && v.ReqProgress == null && v.Route == null && v.Pending == null && v.Continuation == null)
                continue;
            var now = SlotRequestIds(v).ToHashSet(StringComparer.Ordinal);
            var ended = v.HeldRequests.Where(r => !now.Contains(r)).ToList();
            if (v.ReqProgress?.RequestId is string pr && !now.Contains(pr) && !ended.Contains(pr)) ended.Add(pr);
            foreach (var rid in ended) {
                try {
                    if (v.EndHints.TryGetValue(rid, out var h)) EndRequest(v, rid, h.Outcome, h.RouteId, h.Detail);
                    else EndRequest(v, rid, RequestOutcome.Dropped, null, "请求离开全部执行槽，但没有写入点声明结局");
                } catch (Exception ex) {
                    _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId, $"车{v.RmsId} 请求 {rid} 结束处理异常（已隔离）：{ex.Message}");
                }
            }
            v.HeldRequests.Clear();
            v.HeldRequests.UnionWith(now);
            v.EndHints.Clear();
        }
    }

    /// <summary>
    /// 请求结束的唯一出口：清该请求的进展记账、完成时记 LastCompletedRequestId、记墓碑、发 RequestEnded。
    /// 墓碑写进库后重启据此还原：同号再提交仍确定拒绝（已结束未完成）或幂等返回（已完成），不会被当成新请求重新执行。
    /// Dropped（无声明）另发 Critical：这是实现缺陷的证据
    /// </summary>
    private void EndRequest(VehicleRuntime v, string requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (v.ReqProgress?.RequestId == requestId) v.ReqProgress = null;
        if (outcome == RequestOutcome.Completed) v.LastCompletedRequestId = requestId;
        v.LastEndedRequestId = requestId;
        v.LastEndedOutcome = outcome;
        _saves.Mark(v);
        _state.ChangeVersion++;
        if (outcome == RequestOutcome.Dropped)
            _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"车{v.RmsId} 请求 {requestId} 离开全部执行槽却没有声明结局（实现缺陷，按 Dropped 结束，请排查新增的写入点）");
        _journal.Audit((seq, tick, utc) => new RequestEnded(seq, tick, utc, v.RmsId, requestId, outcome, routeId, detail));
        LedgerEnd(requestId, outcome, routeId, detail);   // 请求账本随唯一出口同步结束
    }

    /// <summary>请求结束（业务移动在原目标完成）——记下请求号供业务判完成；进展记账由 EndRequest 清</summary>
    // 完成在这里声明（先于路线终态声明，故优先），由操作收尾的唯一出口 EndRequest 发 RequestEnded(Completed)
    public static void FinishRequest(VehicleRuntime v, string requestId, string? routeId = null) {
        v.LastCompletedRequestId = requestId;
        DeclareEnd(v, requestId, RequestOutcome.Completed, routeId, routeId != null ? $"路线 {routeId} 在原目标完成" : "续程时已在原终点");
    }

    /// <summary>清除续程请求；why 非空时记一条撤销日志</summary>
    public void ClearContinuation(VehicleRuntime v, string? why) {
        if (v.Continuation is not { } c) return;
        v.Continuation = null;
        _saves.Mark(v);
        if (why != null)
            _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionContinuation, v.RmsId, $"车{v.RmsId} 临时退让续程（原终点 Cell{c.GoalCell}）已撤销：{why}");
    }

    // ==================== 请求账本与认领 fence ====================
    // 只在循环线程上读写，不加锁、没有"在途"中间态。
    // · 账本 _moves：请求号 → 账本行；准入、去重、撤销、结束都在提交 / 撤销 / 关闭 / 结束出口所在的那条消息里完成；
    // 账本行随所属的车一起写库；
    // · fence _fences：(JobId, ClaimVersion) → 写进库没有；内存马上生效，写进库才算关闭完成；
    // · _planning：正在线程池规划、结果尚未提交的请求号（不落库：重启后规划自然作废，同号重发重新规划）

    private readonly Dictionary<string, MoveRequestRecord> _moves = new(StringComparer.Ordinal);
    private readonly Dictionary<(string JobId, long Cv), bool> _fences = new();
    private readonly HashSet<string> _planning = new(StringComparer.Ordinal);

    public MoveRequestRecord? LedgerOf(string requestId) => _moves.GetValueOrDefault(requestId);
    /// <summary>到位后要取放货、还没做完的车：停着也是在干活</summary>
    public bool InService(VehicleRuntime v) => v.ServiceClaim is { } sc && !IsFenced(sc.JobId, sc.ClaimVersion);
    public bool IsPlanning(string requestId) => _planning.Contains(requestId);
    public bool IsFenced(string? jobId, long? claimVersion) => jobId != null && claimVersion is long cv && _fences.ContainsKey((jobId, cv));

    /// <summary>该请求是否已被撤销（认领已关闭 / 单独撤销）：非 null = 原因</summary>
    public string? Revoked(string? requestId, JobContext? job) {
        if (IsFenced(job?.JobId, job?.ClaimVersion)) return "ClaimClosed：认领已关闭";
        if (requestId != null && _moves.TryGetValue(requestId, out var r)) {
            if (IsFenced(r.JobId, r.ClaimVersion)) return "ClaimClosed：认领已关闭";
            if (r.CancelRequested) return "请求已撤销";
        }
        return null;
    }

    /// <summary>
    /// 首次准入校验：认领授权 → 充电位停靠用途 → 认领 fence → Build / Config / 车辆依据。
    /// vehicleBasis = 该车当前视图的依据指纹（VehicleBasis.Of）。返回非 null = 确定拒绝原因
    /// </summary>
    public string? AdmissionReject(SubmitMoveRequest a, long vehicleBasis) {
        var ad = a.Admission ?? MoveAdmission.Manual;
        // 自动业务请求（作业 / 移位 / 层均衡 / 充电）必须有稳定非空 JobId 与 ClaimVersion；人工 / 退让不要求
        if (ad.Authority is MoveAuthority.Business or MoveAuthority.Charging && (string.IsNullOrEmpty(a.JobId) || a.ClaimVersion is not > 0))
            return "未授权：缺 JobId/ClaimVersion";
        // 停靠用途授权：充电位只允许 Charging 末步（人工接管除外）；退让最终停靠侧同一规则见 EvasionService.FinalStopReject
        if (a.GoalCellIdx >= 0 && a.GoalCellIdx < _map.Cells.Count && _map.Cells[a.GoalCellIdx].Type == CellType.Charger
            && ad.Authority is not (MoveAuthority.Charging or MoveAuthority.Manual))
            return $"停靠用途未授权：充电位只允许 Charging 末步（{ad.Authority}）";
        // 层间线口对着的格不能停（用户 2026-12-26 定）。登记位置不拦：车确实在那里
        if (ad.Authority == MoveAuthority.Manual && ctx.Spots.IsMouth(a.GoalCellIdx)) return "目标格正对着层间线口，车停在这里，线里的车就出不来，请换一格";
        // 认领级关闭 fence：拦截该版本尚未登记的段2或其他迟到段
        if (IsFenced(a.JobId, a.ClaimVersion)) return "ClaimClosed：认领已关闭";
        if (ad.ExpectedBuildId is long b && b != _map.BuildId) return $"BuildId 不符 {b}≠{_map.BuildId}";
        if (ad.ExpectedConfigVersion is long cfg && cfg != _map.ConfigVersion) return $"ConfigVersion 不符 {cfg}≠{_map.ConfigVersion}";
        if (ad.ExpectedVehicleBasis is long vb && vb != vehicleBasis) return "车辆依据不符（依据过期）";
        return null;
    }

    /// <summary>
    /// 账本去重（同号重发）：返回非 null = 直接给出结论；null = 继续走提交流程（新请求，或已准入但当前没有规划在途——同号重发重新进入提交，
    /// 仍被槽位持有时由提交入口的"同号幂等"接住）。rec = 账本里已有的行
    /// </summary>
    public MoveResult? LedgerDedup(SubmitMoveRequest a, out MoveRequestRecord? rec) {
        rec = null;
        if (a.RequestId is not string rid || !_moves.TryGetValue(rid, out var r)) return null;
        rec = r;
        if (r.Admission.PayloadHash is string h0 && a.Admission?.PayloadHash is string h1 && h0 != h1)
            return MoveResult.Refuse("IdempotencyConflict：同 RequestId 不同 payload", rid);
        switch (r.State) {
            case MoveRequestState.Rejected: return MoveResult.Refuse("历史终态：" + r.Reason, rid);
            case MoveRequestState.Ended when r.Outcome == RequestOutcome.Completed:
                return new MoveResult(true, null, RouteFailReason.None, $"请求 {rid} 已完成（重复提交，幂等）", RequestId: rid, Outcome: CommitOutcome.Committed);
            case MoveRequestState.Ended: return MoveResult.Refuse($"请求已在内核侧结束（{r.Outcome}）{r.Detail}", rid);
        }
        if (_planning.Contains(rid))
            return MoveResult.Refuse($"请求 {rid} 正在规划，结果未出，按请求号对账", requestId: rid, outcome: CommitOutcome.InProgress);
        return null;
    }

    /// <summary>登记已准入的请求（已在账本里则保持原行）；planning = 进入线程池规划</summary>
    public void LedgerAdmit(SubmitMoveRequest a, string rid, bool planning) {
        if (!_moves.ContainsKey(rid)) Put(NewRecord(a, rid));
        if (planning) _planning.Add(rid);
    }

    /// <summary>规划结果进入第③段（无论成败），解除规划在途</summary>
    public void PlanningDone(string? rid) {
        if (rid != null) _planning.Remove(rid);
    }

    /// <summary>
    /// 按一次提交的结论更新账本：接受 / 排队 → 已准入；结果未知（下发未知 / 还在写库 / 规划在途）→ 保持已准入、按请求号对账；
    /// 其余 → 确定拒绝（同号重发回同一结论）。已结束的行不再改
    /// </summary>
    public void LedgerSettle(SubmitMoveRequest a, string? rid, MoveResult res) {
        if (rid == null) return;
        var r = _moves.GetValueOrDefault(rid) ?? NewRecord(a, rid);
        if (r.State == MoveRequestState.Ended) return;
        MoveRequestRecord n;
        if (res.Accepted || res.Queued || res.Outcome is CommitOutcome.DispatchUnknown or CommitOutcome.InProgress) n = r with { State = MoveRequestState.Admitted, RouteId = res.RouteId ?? r.RouteId };
        else if (r.State == MoveRequestState.Admitted && _vehicles.Values.Any(v => HeldRequestGoal(v, rid).Held)) return;   // 仍被槽位持有的请求不因一次重发被拒而降级
        else n = r with { State = MoveRequestState.Rejected, Reason = res.Message };
        Put(n);
        if (n.JobId == null && n.State != MoveRequestState.Admitted) _moves.Remove(rid);   // 无认领（人工）请求有结论即移出内存（库里保留），不随时间累积
    }

    /// <summary>请求结束（唯一出口 EndRequest、或规划途中被撤销）：账本行转已结束；没有认领的请求（人工移车）结束后移出内存</summary>
    public void LedgerEnd(string requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (!_moves.TryGetValue(requestId, out var r) || r.State == MoveRequestState.Ended) return;
        Put(r with { State = MoveRequestState.Ended, Outcome = outcome, RouteId = routeId ?? r.RouteId, Detail = detail });
        if (r.JobId == null) _moves.Remove(requestId);
    }

    /// <summary>记"已请求撤销"（终态仍以停稳证据 / 唯一出口为准）；账本里没有返回 false</summary>
    public bool MarkCancel(string requestId, string why) {
        if (!_moves.TryGetValue(requestId, out var r)) return false;
        if (r.State == MoveRequestState.Admitted && !r.CancelRequested) Put(r with { CancelRequested = true, Reason = why });
        return true;
    }

    /// <summary>人工取消时这台车正在算路的请求：记撤销，算完作废</summary>
    public void MarkCancelPlanning(int rmsId) {
        foreach (var id in _planning) if (_moves.GetValueOrDefault(id)?.RmsId == rmsId) MarkCancel(id, "人工取消");
    }

    /// <summary>认领关闭：该认领下仍处于已准入的请求全部记撤销</summary>
    public void MarkCancelClaim(string jobId, long claimVersion) {
        foreach (var r in _moves.Values.Where(x => x.JobId == jobId && x.ClaimVersion == claimVersion && x.State == MoveRequestState.Admitted && !x.CancelRequested).ToList())
            Put(r with { CancelRequested = true, Reason = "认领关闭" });
    }

    /// <summary>
    /// 认领关闭后的收尾判定，关闭时和关闭记录写进库时各判一次：没有规划在途、没有车在任一槽位拿着（取消中的路线仍在槽上，等停稳证据后才算）、关闭记录已写进库。
    /// 还停在已准入的请求（多半是规划途中重启留下的）按已取消结束，不然这张作业一直归不了档
    /// </summary>
    public bool TrySettle(string jobId, long claimVersion) {
        if (ClaimHeld(jobId, claimVersion) || _planning.Any(id => _moves.TryGetValue(id, out var r) && r.JobId == jobId && r.ClaimVersion == claimVersion)) return false;
        foreach (var id in _moves.Values.Where(x => x.JobId == jobId && x.ClaimVersion == claimVersion && x.State == MoveRequestState.Admitted).Select(x => x.RequestId).ToList())
            LedgerEnd(id, RequestOutcome.Cancelled, null, "认领关闭");
        if (!_fences.GetValueOrDefault((jobId, claimVersion))) return false;
        ClaimSettled(jobId, claimVersion);
        return true;
    }

    public static bool IsClaim(JobContext? j, string jobId, long claimVersion) => j != null && j.JobId == jobId && j.ClaimVersion == claimVersion;

    /// <summary>还有车在路线、排队或续程上拿着这个认领</summary>
    public bool ClaimHeld(string jobId, long claimVersion) => _vehicles.Values.Any(v =>
        IsClaim(v.Route?.Job, jobId, claimVersion) || IsClaim(v.Pending?.Job, jobId, claimVersion) || IsClaim(v.Continuation?.Job, jobId, claimVersion));

    /// <summary>账本里还没收尾的认领：没有关闭记录，或还有请求停在已准入</summary>
    public List<(string JobId, long ClaimVersion)> OpenClaims() =>
        _moves.Values.Where(x => x.JobId != null && x.ClaimVersion != null && (x.State == MoveRequestState.Admitted || !IsFenced(x.JobId, x.ClaimVersion)))
                     .Select(x => (x.JobId!, x.ClaimVersion!.Value)).Distinct().ToList();

    /// <summary>内存里保留最近多少个已收尾认领的账本行（供关闭后的迟到查询 / 结束说明），更早的连同关闭记录移出内存</summary>
    private const int SettledClaimsKept = 1000;
    private readonly Queue<(string JobId, long Cv)> _settledClaims = new();
    private readonly HashSet<(string JobId, long Cv)> _settledSet = new();

    /// <summary>认领关闭且全部收尾：记入已收尾队列，超出保留数的最早认领，其已有结论的账本行移出内存</summary>
    private void ClaimSettled(string jobId, long claimVersion) {
        if (!_settledSet.Add((jobId, claimVersion))) return;
        foreach (var v in _vehicles.Values) if (v.ServiceClaim == (jobId, claimVersion)) v.ServiceClaim = null;   // 关闭记录以后会移出内存，不清的话久停的车又被当成在取放货
        _settledClaims.Enqueue((jobId, claimVersion));
        while (_settledClaims.Count > SettledClaimsKept) {
            var (job, cv) = _settledClaims.Dequeue();
            _settledSet.Remove((job, cv));
            _fences.Remove((job, cv));
            foreach (var id in _moves.Values.Where(x => x.JobId == job && x.ClaimVersion == cv && x.State != MoveRequestState.Admitted)
                                            .Select(x => x.RequestId).ToList())
                _moves.Remove(id);
        }
    }

    /// <summary>
    /// 落认领 fence：内存马上生效（本进程立即拦截），写进库没有写成就一直重写。写进库后自动收尾：正常做完的作业只关一次，之后没人再来调
    /// </summary>
    public void CloseFence(string jobId, long claimVersion) {
        var key = (jobId, claimVersion);
        if (_fences.TryAdd(key, false)) {
            var fence = new ClaimFenceRecord(jobId, claimVersion, _clock.UtcNow);
            _saves.Put(key, () => _store.SaveClaimFenceAsync(fence), () => {
                if (!_fences.ContainsKey(key)) return;
                _fences[key] = true;
                TrySettle(jobId, claimVersion);
            });
        }
    }

    /// <summary>重启重建：从存储还原账本与 fence（在任何提交之前，恢复本身是一条写消息）</summary>
    public void RestoreLedger(KernelStoreSnapshot data) {
        _moves.Clear(); _fences.Clear(); _planning.Clear(); _settledClaims.Clear(); _settledSet.Clear();
        foreach (var f in data.ClaimFences ?? Array.Empty<ClaimFenceRecord>()) _fences[(f.JobId, f.ClaimVersion)] = true;
        foreach (var r in data.MoveRequests ?? Array.Empty<MoveRequestRecord>()) _moves[r.RequestId] = r;
    }

    private MoveRequestRecord NewRecord(SubmitMoveRequest a, string rid) {
        var now = _clock.UtcNow;
        return new MoveRequestRecord(rid, a.RmsId, a.JobId, a.ClaimVersion, a.Admission ?? MoveAdmission.Manual, a.GoalCellIdx, a.Priority, a.JobCreatedUtc,
                                     MoveRequestState.Admitted, SubmittedUtc: now, UpdatedUtc: now, Version: 0);
    }

    /// <summary>改账本行：版本加一、内存替换，随所属的车一起写库</summary>
    private void Put(MoveRequestRecord r) {
        var old = _moves.GetValueOrDefault(r.RequestId);
        var n = r with { Version = (old?.Version ?? r.Version) + 1, UpdatedUtc = _clock.UtcNow };
        _moves[n.RequestId] = n;
        _saves.SaveMove(n);
    }
}
