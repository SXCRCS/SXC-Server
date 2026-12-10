namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 业务请求记账（避让规格 §14.2 / §16.2 / §16.3 / §15.4；设计方案 v0.7E §10.6 / §12.5 E-13）：
/// 请求身份、排队槽（SetPending）、进展记账与无进展预算、续程记录、三个独立期限扫描、请求生命周期唯一出口（声明结局 → 清扫 → EndRequest）。
/// 只在循环线程上调用；只依赖内核 IO、日志、拍号与共享场地状态，不回调任何上层领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 3 步）自 SiteRuntime（请求身份与进展）、SiteRuntime.Requests、SiteRuntime.RequestLife 抽出，方法体原样搬移，逻辑不变。
/// </summary>
internal sealed class RequestTracker
{
    private readonly SiteMap _map;
    private readonly KernelConfig _cfg;
    private readonly IClock _clock;
    private readonly IKernelStore _store;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly DistanceCache _dist;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;

    public RequestTracker(SiteMap map, KernelConfig cfg, IClock clock, IKernelStore store, Dictionary<int, VehicleRuntime> vehicles,
                          DistanceCache dist, SiteState state, SiteTicks ticks, KernelIo io, KernelJournal journal)
    {
        _map = map;
        _cfg = cfg;
        _clock = clock;
        _store = store;
        _vehicles = vehicles;
        _dist = dist;
        _state = state;
        _ticks = ticks;
        _io = io;
        _journal = journal;
    }

    /// <summary>yzc: 当前未结束的业务请求身份：活跃路线 → 排队 → 续程 → 进展记账，取第一个非空的</summary>
    public static string? CurrentRequestId(VehicleRuntime v) =>
        v.Route?.Job?.RequestId ?? v.Pending?.Job.RequestId ?? v.Continuation?.Job.RequestId ?? v.ReqProgress?.RequestId;

    /// <summary>yzc: 本车是否在任一槽位（续程 → 排队 → 进展记账 → 活跃路线）持有该请求号；持有时返回该槽位记下的原目标</summary>
    public static (bool Held, int? Goal) HeldRequestGoal(VehicleRuntime v, string rid) {
        if (v.Continuation is { } c && c.Job.RequestId == rid) return (true, c.GoalCell);
        if (v.Pending is { } p && p.Job.RequestId == rid) return (true, p.GoalCell);
        if (v.ReqProgress is { } q && q.RequestId == rid) return (true, q.GoalCell);
        if (v.Route is { } r && r.Job?.RequestId == rid) return (true, r.Poses[r.LastStep].CellIdx);
        return (false, null);
    }

    /// <summary>yzc: 内核生成的请求号：取自存储的持久单调序列（与路线号共用），全历史唯一、可回放；取号失败返回 null</summary>
    public string? NewRequestId(VehicleRuntime v) {
        try { return $"Q{_io.WaitStore(_store.NextRouteSeqAsync(), "NextRouteSeqAsync")}-V{v.RmsId}"; }   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        catch (Exception ex) {
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 取请求号失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>yzc: 避让规格 §16.2：车型静态距离（车型松弛动作图上的最少换格数，与占用 / 时间无关），不可达为 DistanceCache.Unreachable</summary>
    public int StaticDistance(VehicleRuntime v, int cell, int goal) => _dist.Get(_map, _map.Layer, v.Model, goal)[cell];

    /// <summary>yzc: 新请求的进展记账：最好距离 = 当前确认位置到原目标的静态距离</summary>
    public RequestProgressRecord NewProgress(VehicleRuntime v, string requestId, int goal) =>
        new(requestId, goal, StaticDistance(v, v.LastConfirmed.CellIdx, goal), 0, null, false);

    /// <summary>yzc: 进展记账写库后改内存（同步）；null = 请求已结束</summary>
    public void SetReqProgress(VehicleRuntime v, RequestProgressRecord? p) {
        _io.WaitStore(_io.SaveVehicleTask(v, VehicleWriteKind.RequestProgress, s => s with { RequestProgress = p }), "SaveRequestProgressAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】   // shk：线 B 整行快照写【迁移方案§2.3.8】
        v.ReqProgress = p;
    }

    /// <summary>yzc: 编排层 #7：设置 / 撤销普通排队请求并同步落库（业务拿到 Queued=true 即视为请求已接受，重启后要能接着排）。
    /// yzc: 避让规格 §16.2：排队的是新请求时，原请求进展记账一并换成新请求的（同步落库，重启后期限与预算照常）</summary>
    public void SetPending(VehicleRuntime v, PendingRecord? p) {
        _io.WaitStore(_io.SaveVehicleTask(v, VehicleWriteKind.Pending, s => s with { Pending = p }), "SavePendingAsync");   // yzc: 避让规格 §6.4：先落库再改内存，写失败不留半改状态   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】   // shk：线 B 整行快照写，待生效新值经 with 带出【迁移方案§2.3.8】
        // yzc: 【章节12-Shk-策略模块】E-13：新排队顶掉另一个请求的排队 → 旧请求声明"被覆盖"（撤销排队 p = null 的结局由调用方声明）
        if (p != null && v.Pending?.Job.RequestId is string oldRid && oldRid != p.Job.RequestId)
            DeclareEnd(v, oldRid, RequestOutcome.Superseded, null, $"排队被同车新请求 {p.Job.RequestId} 覆盖");
        v.Pending = p;
        // yzc: 活跃路线仍在执行原请求时不换记账（否则原请求的无进展预算 / 期限被新排队请求覆盖）；新请求的记账在它真正提交时由 CommitAndDispatch 新建
        bool activeOwnsProgress = v.Route?.Job?.RequestId is string act && act == v.ReqProgress?.RequestId;
        if (p != null && p.Job.RequestId is string rid && v.ReqProgress?.RequestId != rid && !activeOwnsProgress)
            SetReqProgress(v, NewProgress(v, rid, p.GoalCell));
    }

    /// <summary>yzc: 避让规格 §16.3：新建排队请求——记下请求被接受的 UTC（排队期限从它起算，之后重试 / 改原因都不刷新）</summary>
    public PendingRecord NewPending(int goal, JobContext job, RouteFailReason reason, RoutePurpose purpose = RoutePurpose.BusinessMove) =>
        new(goal, job, reason, AcceptedUtc: _clock.UtcNow, Purpose: purpose);

    /// <summary>yzc: 拍数换成时长（期限一律按 UTC 存，重启换拍号原点不会延长期限）</summary>
    public TimeSpan TicksToSpan(double ticks) => TimeSpan.FromMilliseconds(ticks * _map.TickMs);

    /// <summary>
    /// yzc: §16.2：当前路线的请求进展记账（没有就按路线自带的请求号建一份：旧数据 / 缺记账时的保守补建）。
    /// yzc: 临时退让路线的原目标取续程原终点，不能拿临时停点当原目标
    /// </summary>
    public RequestProgressRecord? EnsureProgress(VehicleRuntime v) {
        if (v.Route?.Job is not { } job) return v.ReqProgress;
        string rid = job.RequestId ?? $"LEGACY-{v.Route.RouteId}";
        if (v.ReqProgress?.RequestId == rid) return v.ReqProgress;
        int goal = v.Continuation?.GoalCell ?? v.Route.Poses[v.Route.LastStep].CellIdx;
        SetReqProgress(v, NewProgress(v, rid, goal));
        return v.ReqProgress;
    }

    /// <summary>
    /// yzc: §16.2：确认位置后更新进展——只有确认格到原目标的车型静态距离创新低才算进展：清零无进展恢复次数与时限、解除"停止自动恢复"。
    /// yzc: 原地动作、退远、回到历史位置、下发成功、已许可步增长都不算进展（预计走到 GrantedStep 不算，只认确认位置）
    /// </summary>
    public void UpdateProgressOnConfirm(VehicleRuntime v, int cell) {
        if (v.ReqProgress is not { } p) return;
        int d = StaticDistance(v, cell, p.GoalCell);
        if (d >= p.BestDistance) return;
        var upd = p with { BestDistance = d, NoProgressRecoveries = 0, RecoverySinceUtc = null, Exhausted = false };
        _io.ObserveAsyncWrite(_io.SaveVehicleTask(v, VehicleWriteKind.RequestProgress, s => s with { RequestProgress = upd }), v.RmsId, "请求进展");   // shk：线 B 整行快照写（异步）【迁移方案§2.3.8】   // shk：异步写失败不再被丢弃，入观测队列告警【迁移方案§5-C-2】   // yzc: 进展只会放宽限制，可异步写（丢了重启后只会更保守）
        v.ReqProgress = upd;
    }

    /// <summary>
    /// yzc: §16.2：能否再做一次自动恢复（绕行 / 退让 / 续程 / 晚点重排）。已停止、预算耗尽、无进展时限到 → 置"停止自动恢复"并告警一次，返回 false。
    /// yzc: countsAsRecovery = true 时预算检查用"已用次数 ≥ 预算"；晚点重排不计次数，只受时限约束
    /// </summary>
    public bool RecoveryAllowed(VehicleRuntime v, string why, bool countsAsRecovery = true) {
        var p = v.Route != null ? EnsureProgress(v) : v.ReqProgress;
        if (p == null) return true;
        if (p.Exhausted) return false;
        string? stop = null;
        if (countsAsRecovery && p.NoProgressRecoveries >= _cfg.ReplanBudget)
            stop = $"自上次真实进展以来已自动恢复 {p.NoProgressRecoveries} 次（预算 {_cfg.ReplanBudget}），原目标 Cell{p.GoalCell} 的静态距离仍未低于 {p.BestDistance}";
        else if (p.RecoverySinceUtc is DateTime since && _clock.UtcNow - since > TicksToSpan(_cfg.NoProgressTimeoutTicks))
            stop = $"进入自动恢复已超过无进展时限 {_cfg.NoProgressTimeoutTicks} 拍，原目标 Cell{p.GoalCell} 的静态距离仍未低于 {p.BestDistance}";
        if (stop == null) return true;
        SetReqProgress(v, p with { Exhausted = true });
        _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanBudgetExhausted, v.RmsId,
              $"车{v.RmsId} 请求 {p.RequestId}（{why}）：{stop}，停止新的自动恢复并转人工；已获许可照常走完，占用与原请求保留");
        return false;
    }

    /// <summary>yzc: §16.2：记一次自动恢复（次数加一；首次进入恢复记下时刻，无进展时限从这里起算）。同步落库，重启后预算不清零</summary>
    public void CountRecovery(VehicleRuntime v, bool increment = true) {
        var p = v.Route != null ? EnsureProgress(v) : v.ReqProgress;
        if (p == null) return;
        var upd = p with {
            NoProgressRecoveries = p.NoProgressRecoveries + (increment ? 1 : 0),
            RecoverySinceUtc = p.RecoverySinceUtc ?? _clock.UtcNow,
        };
        if (upd != p) SetReqProgress(v, upd);
    }

    /// <summary>yzc: 请求是否处于"待人工"：排队 / 续程期限到，或无进展预算 / 时限耗尽</summary>
    public static bool IsManualRequired(VehicleRuntime v) =>
        v.Pending?.ManualRequired == true || v.Continuation?.ManualRequired == true || v.ReqProgress?.Exhausted == true;

    /// <summary>yzc: 续程是否具备资格：临时路线已结束、车空闲、无残余、不在取消中、没有别的排队</summary>
    public static bool ContinuationEligible(VehicleRuntime v) =>
        v.State == VehicleState.Idle && v.Route == null && v.Residual == null && !v.CancelRequested && v.Pending == null;

    /// <summary>
    /// yzc: §16.3 / §15.4：每拍独立扫描三个期限（场地没变化也扫）：
    /// yzc: ① 普通排队：自请求被接受起超过 PendingDeadlineTicks；
    /// yzc: ② 续程等待：自首次具备续程资格起超过 ContinuationDeadlineTicks（首次具备资格时记下起点并落库）；
    /// yzc: ③ 临时退让全程：临时路线被接受时固定的期限到了还没结束。
    /// yzc: 到期只告警一次并置待人工（停止自动重试 / 恢复），不取消、不转空闲、不删原目标、不释放许可与占用
    /// </summary>
    public void ScanRequestDeadlines(int now) {
        var utc = _clock.UtcNow;
        foreach (var v in _vehicles.Values) {
            if (v.Pending is { ManualRequired: false, AcceptedUtc: DateTime acc } p && utc - acc > TicksToSpan(_cfg.PendingDeadlineTicks)) {
                SetPending(v, p with { ManualRequired = true });
                _journal.Raise(AlarmLevel.Warning, AlarmKind.RequestDeadlineExceeded, v.RmsId,
                      $"车{v.RmsId} 排队请求 {p.Job.RequestId}（目标 Cell{p.GoalCell}）超过 {_cfg.PendingDeadlineTicks} 拍仍未提交（最近原因 {p.LastReason}，定时重试 {p.TimerRetries} 次），"
                      + "置待人工；请求与原目标保留，人工确认后可恢复自动重试");
            }
            if (v.Continuation is not { ManualRequired: false } c) continue;
            if (c.EligibleSinceUtc == null && ContinuationEligible(v)) {
                c = c with { EligibleSinceUtc = utc };
                SaveContinuation(v, c);
            }
            if (c.EligibleSinceUtc is DateTime es && utc - es > TicksToSpan(_cfg.ContinuationDeadlineTicks)) {
                SaveContinuation(v, c with { ManualRequired = true });
                _journal.Raise(AlarmLevel.Warning, AlarmKind.RequestDeadlineExceeded, v.RmsId,
                      $"车{v.RmsId} 临时退让结束后 {_cfg.ContinuationDeadlineTicks} 拍仍未续程到原终点 Cell{c.GoalCell}（请求 {c.Job.RequestId}），置待人工；续程请求保留");
            } else if (c.TripDeadlineUtc is DateTime td && utc > td && v.Route is { Purpose: RoutePurpose.TemporaryEvasion } tr) {
                SaveContinuation(v, c with { ManualRequired = true });
                if (v.ReqProgress is { Exhausted: false } rp) SetReqProgress(v, rp with { Exhausted = true });
                _journal.Raise(AlarmLevel.Warning, AlarmKind.RequestDeadlineExceeded, v.RmsId,
                      $"车{v.RmsId} 临时退让路线 {tr.RouteId} 超过全程期限仍未结束（已确认第 {v.ConfirmedStep} 步 / 已许可第 {v.GrantedStep} 步），"
                      + $"停止新的自动恢复并置待人工；已获许可照常走完，原目标 Cell{c.GoalCell} 与占用保留");   // yzc: 补 $，原来插值不生效
            }
        }
    }

    /// <summary>yzc: 续程记录写库后改内存（同步；写失败抛出，由调用方隔离）</summary>
    public void SaveContinuation(VehicleRuntime v, ContinuationRecord? c) {
        _io.WaitStore(_io.SaveVehicleTask(v, VehicleWriteKind.Continuation, s => s with { Continuation = c }), "SaveContinuationAsync");   // shk：线 B 整行快照写【迁移方案§2.3.8】   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        v.Continuation = c;
    }

    /// <summary>
    /// yzc: §16.3：人工明确授权恢复自动处理——清除待人工，期限从现在重新起算，重试 / 无进展计数清零；请求身份、原目标、原定序键都不变
    /// </summary>
    public void ResumeRequest(VehicleRuntime v) {
        var utc = _clock.UtcNow;
        if (v.Pending is { } p) SetPending(v, p with { ManualRequired = false, AcceptedUtc = utc, TimerRetries = 0 });
        if (v.Continuation is { } c) {
            // yzc: 仍在临时退让路线上时，全程期限按与 TryEvade 同一口径从现在重新固定；原来直接置空，恢复后的临时路线再也不受全程期限保护
            DateTime? trip = v.Route is { Purpose: RoutePurpose.TemporaryEvasion } tr
                ? utc + TicksToSpan(Math.Max(tr.TotalDuration * 1000.0 / _map.TickMs * _cfg.EvasionTripFactor, _cfg.EvasionTripMinTicks))
                : null;
            SaveContinuation(v, c with { ManualRequired = false, EligibleSinceUtc = null, TripDeadlineUtc = trip });
        }
        if (v.ReqProgress is { } rp) SetReqProgress(v, rp with { Exhausted = false, NoProgressRecoveries = 0, RecoverySinceUtc = null });
        v.NextRetryTick = _ticks.Now;
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"人工恢复车{v.RmsId} 请求 {CurrentRequestId(v) ?? "-"} 的自动处理");
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】本车执行槽当前持有的请求号（路线 / 排队 / 续程；不含进展记账）</summary>
    public static IEnumerable<string> SlotRequestIds(VehicleRuntime v) {
        if (v.Route?.Job?.RequestId is string a) yield return a;
        if (v.Pending?.Job.RequestId is string b) yield return b;
        if (v.Continuation?.Job.RequestId is string c) yield return c;
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】写入点声明结局（只在请求真的离开全部执行槽时生效；同一操作内先声明者优先，
    /// yzc: 故"完成"在 FinishRequest 里先声明，FinishRoute 的路线终态声明不会覆盖它）
    /// </summary>
    public static void DeclareEnd(VehicleRuntime v, string? requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (requestId != null) v.EndHints.TryAdd(requestId, (outcome, routeId, detail));
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】给本车当前全部执行槽里的请求声明同一结局（人工取消 / 人工登记用；仍留在槽里的声明会被丢弃）</summary>
    public static void DeclareEndAll(VehicleRuntime v, RequestOutcome outcome, string detail) {
        foreach (var rid in SlotRequestIds(v).ToList()) DeclareEnd(v, rid, outcome, v.Route?.Job?.RequestId == rid ? v.Route.RouteId : null, detail);
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】内核操作收尾的请求清扫（门锁内调用）：离开全部执行槽的请求 → 唯一出口；
    /// yzc: 只剩进展记账的请求（旧数据 / 漏清）同样视为结束。清扫自身异常只告警，不影响操作结果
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
    /// yzc: 【章节12-Shk-策略模块】E-13 请求结束的唯一出口：清该请求的进展记账（同步落库）、完成时记 LastCompletedRequestId、记墓碑、发 RequestEnded。
    /// yzc: Dropped（无声明）另发 Critical：这是实现缺陷的证据
    /// </summary>
    public void EndRequest(VehicleRuntime v, string requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (v.ReqProgress?.RequestId == requestId) SetReqProgress(v, null);
        if (outcome == RequestOutcome.Completed) v.LastCompletedRequestId = requestId;
        v.LastEndedRequestId = requestId;
        v.LastEndedOutcome = outcome;
        // shk：请求墓碑落库（缺口 G-4）：重启后据此还原，同号再提交仍确定拒绝（已结束未完成）或幂等返回（已完成），不会被当成新请求重新执行。
        // shk：同步写；失败只告警不冻结——墓碑丢失只影响"重启后同号重复提交"的识别，不影响占用安全（写权被接管时 WaitStore 已转 fail-closed）【v0.4 §4.3】
        try { _io.WaitStore(_io.SaveVehicleTask(v, VehicleWriteKind.RequestEnded), "请求墓碑"); }   // shk：线 B：墓碑已在内存，随整行快照写【迁移方案§2.3.8】
        catch (Exception ex) {
            _journal.Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, v.RmsId, $"车{v.RmsId} 请求 {requestId} 墓碑落库失败（{ex.Message}），重启后同号再提交可能被当成新请求");
        }
        _state.ChangeVersion++;
        if (outcome == RequestOutcome.Dropped)
            _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"车{v.RmsId} 请求 {requestId} 离开全部执行槽却没有声明结局（实现缺陷，按 Dropped 结束，请排查新增的写入点）");
        _journal.Audit((seq, tick, utc) => new RequestEnded(seq, tick, utc, v.RmsId, requestId, outcome, routeId, detail));
    }

    /// <summary>yzc: 避让规格 §16.6：请求结束（业务移动在原目标完成）——记下请求号供业务判完成，清除进展记账（同步落库）</summary>
    // yzc: 【章节12-Shk-策略模块】E-13：完成在这里声明（先于路线终态声明，故优先），由操作收尾的唯一出口 EndRequest 发 RequestEnded(Completed)
    public void FinishRequest(VehicleRuntime v, string requestId, string? routeId = null) {
        v.LastCompletedRequestId = requestId;
        if (v.ReqProgress?.RequestId == requestId) SetReqProgress(v, null);
        RequestTracker.DeclareEnd(v, requestId, RequestOutcome.Completed, routeId, routeId != null ? $"路线 {routeId} 在原目标完成" : "续程时已在原终点");
    }

    /// <summary>
    /// yzc: 清除续程请求：避让规格 §6.4——先同步落库再改内存，写失败保留内存里的续程（不先清空后继续派车），告警并返回 false；
    /// yzc: why 非空时记一条撤销日志
    /// </summary>
    public bool ClearContinuation(VehicleRuntime v, string? why) {
        if (v.Continuation is not { } c) return true;
        try { _io.WaitStore(_io.SaveVehicleTask(v, VehicleWriteKind.Continuation, s => s with { Continuation = null }), "SaveContinuationAsync"); }   // shk：线 B 整行快照写【迁移方案§2.3.8】   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        catch (Exception ex) {
            _journal.Raise(AlarmLevel.Critical, AlarmKind.EvasionContinuation, v.RmsId, $"车{v.RmsId} 清除续程（原终点 Cell{c.GoalCell}）落库失败，续程保留：{ex.Message}");
            return false;
        }
        v.Continuation = null;
        if (why != null)
            _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionContinuation, v.RmsId, $"车{v.RmsId} 临时退让续程（原终点 Cell{c.GoalCell}）已撤销：{why}");
        return true;
    }
}
