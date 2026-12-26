using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>定位结果</summary>
internal enum LocateKind {
    InPlace,   // 原地：格 ∈ 原地集 A*（锚点格；无活跃路线时并上车尾格）
    Advance,   // 推进：格在待走区 W 中第一次出现（段 = 残余 / 当前路线，步 = s）
    Stale,     // 迟到：只在已走区 H，或歧义（H ∩ W）且不能证明更新
    Outside,   // 窗外：以上都不是（作业中 = 越界；空闲 / 定位中 = 不自洽）
}

internal readonly record struct LocateResult(LocateKind Kind, bool OnResidual = false, int Step = -1, string Why = "");

/// <summary>处置的结果：不处理 / 只算"已看到" / 状态或占用已变（重评估）</summary>
internal enum ApplyOutcome { Ignored, Seen, Changed }

/// <summary>
/// 一条位置事件的处理上下文（过滤段产出，定位 / 处置 / 审计共用）：
/// Key = 规范化后的排序键；BasisBefore = 处理前的排序基准；ProvenNewer = F1 已证明它比该车见过的所有事件都新
/// </summary>
internal readonly record struct PositionInput(VehiclePositionEvent E, PositionOrderKey Key, PositionOrderKey BasisBefore,
                                              bool ProvenNewer, VehicleState StateBefore, int ConfirmedBefore);

/// <summary>位置事件：过滤（只看事件本身与排序基准，和车辆状态无关）→ 定位（纯函数，只读车辆记录）→ 处置（按 车辆状态 × 定位结果 查表）。新旧只有一个口径：排序基准（PositionOrdering）</summary>
internal sealed partial class ExecutionTracker
{
    /// <summary>Confirmed 推进水位：唯一能缩小执行期占用的操作</summary>
    public async Task AdvanceAsync(VehicleRuntime v, int step) {
        var r = v.Route!;
        v.ConfirmStep(step, _ticks.Now);
        _requests.UpdateProgressOnConfirm(v, r.Poses[step].CellIdx);                    // 只有原目标静态距离创新低才算进展
        UpdateDelay(v, _ticks.Now);                                                    // 确认后立即刷新顺延量，随后的重评估 / 规划按实际进度投影
        // 牺牲车新路线的有效确认水位从第 0 步前推（跳步也算）→ 解除环内可见性豁免；旧残余推进走 AdvanceResidual，不算
        if (v.YieldExempt is { } ye && ye.RouteId == r.RouteId && step >= 1) v.YieldExempt = null;
        _state.ChangeVersion++;                                                       // 占用缩小，排队请求可以重试
        // 本路线的位置确认是执行证据——已规划 / 已下发 → 执行中（经唯一入口；收尾中不变）
        if (v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched)
            await _routes.ChangeRouteStateAsync(v, RouteStatus.Executing, RouteStateCause.ExecutionEvidence, $"位置确认第 {step} 步").ConfigureAwait(false);
        v.DispatchUnconfirmed = false;                                         // 新路线的位置确认 = 车已收到路线
        await OnDispatchEvidenceAsync(v, r.RouteId).ConfigureAwait(false);                                       // 新路线的位置确认也是接收证据，下发结果未知就此对账
        // 末步的位置确认不是停稳证据（本车型不报运动状态），按"仍在行进"算车尾、不清尾；清尾只在完成判据成立、路线结束时做
        v.UpdateTailCells(r, step, step < v.GrantedStep || step == r.LastStep, _cfg.TailCells);
        // 新 Route 已经走出第 0 步，说明旧 Route 的残余段一定走完了
        if (step >= 1) _routes.DropResidual(v);
        await _io.SaveProgressAsync(v, sync: false).ConfigureAwait(false);   // 步号 / 车尾 / 残余清除同一组写；只缩小占用，可异步（带版本，旧写不会覆盖新写）
        _leases.ReconcileLeases(v);
        // 走到末步也不直接结束路线（要等 Completed，见 TryFinishCompleted）；收尾中的路线只认停稳证据
    }

    /// <summary>推进旧 Route 的残余占用；走到旧许可末端（= 新 Route 第 0 步）时残余清除</summary>
    public async Task AdvanceResidualAsync(VehicleRuntime v, int step, Pose pose) {
        var res = v.Residual!;
        v.ConfirmResidual(step, pose, _ticks.Now);
        _requests.UpdateProgressOnConfirm(v, pose.CellIdx);   // 残余段上的确认位置同样参与进展判定
        _state.ChangeVersion++;   // 残余占用缩小
        bool resDone = v.EffectiveResidualStep() >= res.Granted;   // 残余走完按 rc* == rg（残余以原地步收尾时 rc 推不到 rg）
        if (resDone) _routes.DropResidual(v);
        v.UpdateTailCells(res.Route, step, !resDone, _cfg.TailCells);           // 残余推进也更新车尾格
        await _io.SaveProgressAsync(v, sync: false).ConfigureAwait(false);   // 残余推进 / 清除与车尾同一组写，只缩小占用，可异步（带版本）
        _leases.ReconcileLeases(v);
    }

    /// <summary>推进到第 step 步：onResidual = 还在走旧路线那段；落在当前路线段 = 残余已走完，Advance 内清残余</summary>
    private Task AdvanceToAsync(VehicleRuntime v, bool onResidual, int step, Pose pose) =>
        onResidual ? AdvanceResidualAsync(v, step, pose) : AdvanceAsync(v, step);

    /// <summary>
    /// 越界（判据⑦）：没开自动恢复时，车上报了已许可范围之外的位置就转故障（开了的见 ApplyWorkingAsync，不转故障），占用冻结为"原范围 ∪ 上报格"，
    /// 软预约删除（不留幽灵占用），CRITICAL 告警等人工。
    /// </summary>
    public async Task MarkOutOfRangeAsync(VehicleRuntime v, int cell) {
        v.ExtraCells.Add(cell);
        // 内存已加格（更保守）；落库失败不抛出，进 PersistFault 对账（对账会补写附加冻结格）
        await _flags.TryPersistSyncAsync(v, () => _io.SaveProgressAsync(v, sync: true, "附加冻结格"), "附加冻结格").ConfigureAwait(false);   // 越界上报格扩大占用，同步落库再转故障
        await EnterClosingAsync(v, RouteStateCause.OutOfRange, null, $"越界上报 Cell{cell}").ConfigureAwait(false);
        // 转故障：出待重评估清单、删除该车全部软预约（含残余旧路线）、落库、审计
        await _life.EnterFaultAsync(v, VehicleStateCause.OutOfRange, $"越界上报 Cell{cell}").ConfigureAwait(false);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.OutOfRange, v.RmsId,
            $"越界：车{v.RmsId} 上报 Cell{cell}，不在已许可范围（第 {v.ConfirmedStep}~{v.GrantedStep} 步）内，原范围与上报格均已封锁，需人工处理");
    }

    /// <summary>读到了路线上的格，刚才的是误读：放开多占的格，接着放行。返回有没有要放开的</summary>
    private async Task<bool> PositionAgreesAsync(VehicleRuntime v, int cell) {
        if (!v.PositionUnsure) return false;
        string wrong = string.Join("、", v.ExtraCells.Order().Select(c => $"Cell{c}"));
        v.StallMark = null;
        await _life.ClearExtraCellsAsync(v).ConfigureAwait(false);
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.OutOfRange, v.RmsId, $"车{v.RmsId} 又读到路线上的 Cell{cell}，刚才的 {wrong} 是误读，接着走。同一格常出现请检查二维码");
        return true;
    }

    /// <summary>位置事件入口：过滤 → 定位 → 处置</summary>
    public async Task OnPositionAsync(VehiclePositionEvent e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        if (FilterPosition(v, e) is not PositionInput input) return;
        var r = Locate(v, e, input.ProvenNewer);
        if (await ApplyPositionAsync(v, input, r).ConfigureAwait(false) == ApplyOutcome.Changed) {
            await TryFinishCompletedAsync(v).ConfigureAwait(false);   // Completed 先到的，确认 / 残余走完后重查完成判据
            await _permits.ReevaluateAsync().ConfigureAwait(false);            // 事件驱动放行
        }
    }

    /// <summary>
    /// 过滤（与车辆状态无关）。返回 null = 不再往下看。
    /// F0 契约规范化：只采信车型声明过的排序字段，缺了声明的主维度 = 违约丢弃（每车每种原因告警一次，审计每条）；
    /// F1 统一排序：排序键 ≤ 基准 → 丢弃（计连续回退，达到阈值 Critical 一次）；否则基准前进——对所有事件、任何车辆状态都执行；
    /// 序号证明更新而同会话设备时间更旧 → 按序号采信，记违约审计；
    /// F2 未确认 → 只进监控；F3 路线号既不是当前路线也不是残余所属旧路线 → 已结束路线，丢弃
    /// </summary>
    public PositionInput? FilterPosition(VehicleRuntime v, VehiclePositionEvent e) {
        var basis = v.OrderBasis;
        var state = v.State;
        int cBefore = v.Route != null ? v.ConfirmedStep : -1;
        var n = PositionOrdering.Normalize(e, v.Model.PositionReporting);
        var input = new PositionInput(e, n.Key, basis, false, state, cBefore);

        // F0
        if (n.Violation is string why) {
            ReportViolation(v, input, PositionEventOutcome.ContractViolation, why, "位置事件已丢弃");
            return null;
        }
        // F1
        var cmp = PositionOrdering.Compare(n.Key, basis);
        if (cmp.Verdict == OrderVerdict.Older) {
            OnOrderRegressed(v, input);
            return null;
        }
        v.OrderBasis = PositionOrdering.Advance(basis, n.Key);
        v.OrderRegressionStreak = 0; v.OrderRegressionAlarmed = false;
        if (cmp.TimeContradicts)
            ReportViolation(v, input, PositionEventOutcome.OrderInconsistent, "序号证明更新，同会话设备时间却早于基准",
                            "按序号采信（主维度），设备时钟或序号实现需排查");
        input = input with { ProvenNewer = cmp.Verdict == OrderVerdict.Newer };
        // F2
        if (!e.Confirmed) return null;
        // F3
        if (e.RouteId != null && e.RouteId != v.Route?.RouteId && e.RouteId != v.Residual?.Route.RouteId) {
            _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"已结束路线 {e.RouteId} 的位置事件 Cell{e.Pose.CellIdx} 已丢弃");
            AuditPosition(v, input, PositionEventOutcome.EndedRoute, "路线号既不是当前路线也不是残余所属旧路线");
            return null;
        }
        return input;
    }

    /// <summary>F1 回退：丢弃并计连续回退；达到阈值 Critical 一次（之后不再逐条 Info，避免刷屏）</summary>
    public void OnOrderRegressed(VehicleRuntime v, PositionInput input) {
        v.OrderRegressionStreak++;
        AuditPosition(v, input, PositionEventOutcome.OrderRegressed, $"排序键 {input.Key} ≤ 基准 {input.BasisBefore}");
        if (!v.OrderRegressionAlarmed)
            _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId,
                  $"排序键回退的位置事件 Cell{input.E.Pose.CellIdx} 已丢弃（{input.Key} ≤ 基准 {input.BasisBefore}）");
        if (_cfg.OrderRegressionAlarmCount > 0 && !v.OrderRegressionAlarmed && v.OrderRegressionStreak >= _cfg.OrderRegressionAlarmCount) {
            v.OrderRegressionAlarmed = true;
            string what = $"车{v.RmsId} 连续 {v.OrderRegressionStreak} 条位置事件排序键回退（基准 {input.BasisBefore}，最近 {input.Key}）：" +
                          "疑似设备重启后适配层未把会话号加一、或设备时钟回拨；位置无法更新，占用保持不缩。请排查适配层；人工确认车辆位置后登记位置会重置排序基准";
            _journal.Raise(AlarmLevel.Critical, AlarmKind.AdapterContractViolation, v.RmsId, what);
            AuditPosition(v, input, PositionEventOutcome.OrderRegressionStreak, what);
        }
    }

    /// <summary>适配层违约：每条都审计；同一车同一原因只告警一次（人工登记位置后重新计）</summary>
    public void ReportViolation(VehicleRuntime v, PositionInput input, PositionEventOutcome outcome, string why, string action) {
        AuditPosition(v, input, outcome, $"{why}；{action}");
        if (v.ViolationAlarmed.Add(why))
            _journal.Raise(AlarmLevel.Warning, AlarmKind.AdapterContractViolation, v.RmsId,
                  $"车{v.RmsId}（车型 {v.ModelId}）适配层违约：{why}（事件 Cell{input.E.Pose.CellIdx} {input.Key}）；{action}。同类违约此后只记审计");
    }

    /// <summary>位置事件审计（只记非常规结果，见 PositionEventOutcome）；Count = 该车同类累计</summary>
    public void AuditPosition(VehicleRuntime v, PositionInput input, PositionEventOutcome outcome, string detail) =>
        AuditPositionRaw(v, outcome, input.E.Pose.CellIdx, input.E.RouteId, input.Key, input.BasisBefore, input.StateBefore, input.ConfirmedBefore, detail);

    public void AuditPositionRaw(VehicleRuntime v, PositionEventOutcome outcome, int? cell, string? routeId, PositionOrderKey key,
                                  PositionOrderKey basisBefore, VehicleState stateBefore, int confirmedBefore, string detail) {
        long count = v.PositionOutcomeCounts.TryGetValue(outcome, out var c) ? c + 1 : 1;
        v.PositionOutcomeCounts[outcome] = count;
        int confirmedAfter = v.Route != null ? v.ConfirmedStep : -1;
        _journal.Audit((seq, tick, utc) => new PositionEventHandled(seq, tick, utc, v.RmsId, outcome, cell, routeId, key, basisBefore,
                                                           stateBefore, confirmedBefore, confirmedAfter, count, detail));
    }

    /// <summary>重启重建：排序基准随位置组恢复（旧数据为 null → 空基准，之后歧义按迟到）</summary>
    public static void RestoreOrderBasis(VehicleRuntime v, VehicleSnapshot sv) => v.OrderBasis = sv.OrderBasis ?? PositionOrderKey.Empty;

    /// <summary>
    /// 重新上线：车型未声明会话号（兼容口径）时只清序号维，防设备重启后序号归零被永久丢弃；
    /// 设备时间维保留——失联期间积压的旧事件仍能按设备时间证明更旧。
    /// 声明了会话号的车型不清（由会话号区分重启前后）。只改内存：下一次位置组写入带上
    /// </summary>
    public static void OnOnlineOrderBasis(VehicleRuntime v) {
        if (!v.Model.PositionReporting.HasSeqEpoch) v.OrderBasis = PositionOrdering.ClearSequence(v.OrderBasis);
    }

    /// <summary>
    /// 定位：在执行视图上查一次。纯函数，只读车辆记录。
    /// 执行视图：锚点格 A = 有残余 ? 旧路线第 rc 步格 : 有路线 ? 当前路线第 c 步格 : 最后确认格；无路线时原地集并上车尾格；
    /// 待走区 W = 旧路线 (rc, rg] 依次接当前路线 (c, g]；已走区 H = 旧路线 [0, rc) ∪ 当前路线 [0, c)；
    /// 路线号 = 旧路线时 W、H 只取旧路线部分。
    /// L1 原地 → L2 W 中第一次出现（歧义且不能证明更新 = 迟到）→ L3 H = 迟到 → 否则窗外。
    /// 新旧只用 provenNewer 一个量（能证明更旧的事件 F1 已丢弃）
    /// </summary>
    public static LocateResult Locate(VehicleRuntime v, VehiclePositionEvent e, bool provenNewer) {
        int cell = e.Pose.CellIdx;
        var res = v.Residual;
        var route = v.Route;
        bool oldOnly = res != null && e.RouteId == res.Route.RouteId;

        // L1 原地
        int anchor = res != null ? res.Route.Poses[res.Confirmed].CellIdx
                   : route != null && v.ConfirmedStep >= 0 ? route.Poses[v.ConfirmedStep].CellIdx
                   : v.LastConfirmed.CellIdx;
        if (cell == anchor || (route == null && v.TailCells.Contains(cell))) return new LocateResult(LocateKind.InPlace);

        // 已走区 H（不含锚点）
        bool inH = (res != null && FindStep(res.Route, cell, 0, res.Confirmed - 1) >= 0)
                || (!oldOnly && route != null && FindStep(route, cell, 0, v.ConfirmedStep - 1) >= 0);

        // L2 待走区 W：先旧路线 (rc, rg]，再当前路线 (c, g]（有残余时当前路线第 0 步 = rg 的格，从第 1 步起不重复）
        int rs = res != null ? FindStep(res.Route, cell, res.Confirmed + 1, res.Granted) : -1;
        int cs = rs < 0 && !oldOnly && route != null ? FindStep(route, cell, Math.Max(v.ConfirmedStep + 1, res != null ? 1 : 0), v.GrantedStep) : -1;
        if (rs >= 0 || cs >= 0) {
            if (inH && !provenNewer)
                return new LocateResult(LocateKind.Stale, Why: "格在已走区与待走区都出现，且不能证明是新事件（歧义）");
            return new LocateResult(LocateKind.Advance, OnResidual: rs >= 0, Step: rs >= 0 ? rs : cs);
        }

        // L3 已走区
        return inH ? new LocateResult(LocateKind.Stale, Why: "格只在已走区（迟到的旧事件）") : new LocateResult(LocateKind.Outside);
    }

    /// <summary>在 Route 的 [from, to] 步里找该格第一次出现的步序；找不到返回 -1</summary>
    public static int FindStep(Route r, int cell, int from, int to) {
        for (int s = Math.Max(0, from); s <= to && s < r.Poses.Count; s++)
            if (r.Poses[s].CellIdx == cell) return s;
        return -1;
    }

    /// <summary>
    /// 处置表（车辆状态 × 定位结果）。
    /// 不对称是有意的：作业中窗外 = 越界 → 故障；空闲 / 定位中窗外 = 不自洽 → 维护。两者都只扩大占用、不缩小
    /// </summary>
    public Task<ApplyOutcome> ApplyPositionAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        if (r.Kind != LocateKind.Stale) v.LastReportedCell = input.E.Pose.CellIdx;   // 一键登记用：记下车自己报的位置
        switch (v.State) {
            case VehicleState.Fault or VehicleState.Maintenance:
                return ApplyHandledAsync(v, input, r);
            case VehicleState.Offline or VehicleState.Locating:
                return ApplyLocatingAsync(v, input, r);
            case VehicleState.Idle:
                return ApplyIdleAsync(v, input, r);
            case VehicleState.Working:
                return ApplyWorkingAsync(v, input, r);
            default:
                return Task.FromResult(ApplyOutcome.Ignored);
        }
    }

    /// <summary>
    /// 故障 / 维护（人工处置态）：位置只进监控，生命周期不变，等人工。
    /// 有效确认即证明在线：只清"不在线"标志。
    /// 每条留审计；报到冻结占用之外的格时 Warning（同一格只告警一次）——人工处置期间车被推走 / 自行移动要有证据
    /// </summary>
    public async Task<ApplyOutcome> ApplyHandledAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        if (r.Kind == LocateKind.Stale) return ApplyOutcome.Ignored;
        await _life.SetOnlineAsync(v, true, VehicleStateCause.CameOnline, "上报有效确认").ConfigureAwait(false);
        int cell = input.E.Pose.CellIdx;
        bool outside = !v.OccupiedCells().Contains(cell);
        // 自动恢复打开时：故障 / 自动转的维护期间车自己（或被人手动）走到别的格 → 把实际所在格一并占住，停稳空闲后由空闲证据收成一格
        if (outside && _cfg.AutoRecoverOnReconnect && v.StateCause != VehicleStateCause.ManualEnterMaintenance) {
            await AddExtraCellAsync(v, cell).ConfigureAwait(false);
            AuditPosition(v, input, PositionEventOutcome.Inconsistent, $"{input.StateBefore}车上报 Cell{cell}，在冻结占用之外，已并入占用，等车空闲后自动恢复");
            return ApplyOutcome.Changed;
        }
        AuditPosition(v, input, PositionEventOutcome.MonitorOnly,
                      outside ? $"{input.StateBefore}车上报 Cell{cell}，在冻结占用之外；只进监控，占用不变" : $"{input.StateBefore}车上报 Cell{cell}；只进监控");
        if (outside && v.ViolationAlarmed.Add($"monitor:{cell}"))
            _journal.Raise(AlarmLevel.Warning, AlarmKind.PositionInconsistent, v.RmsId,
                  $"{input.StateBefore}车{v.RmsId} 上报 Cell{cell}，不在冻结占用内（人工处置期间车辆位置变化？）；占用不变，处置时请核对实际位置");
        return ApplyOutcome.Ignored;
    }

    /// <summary>迟到的位置事件：丢弃，留审计与日志</summary>
    private ApplyOutcome DropPosition(VehicleRuntime v, PositionInput input, string msg, string audit) {
        _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, msg);
        AuditPosition(v, input, PositionEventOutcome.Stale, audit);
        return ApplyOutcome.Ignored;
    }

    public async Task<ApplyOutcome> ApplyWorkingAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        var e = input.E;
        int cell = e.Pose.CellIdx;
        bool cleared = r.Kind is LocateKind.InPlace or LocateKind.Advance && await PositionAgreesAsync(v, cell).ConfigureAwait(false);
        switch (r.Kind) {
            case LocateKind.InPlace:
                // 重复上报：不推进，也不刷新停滞计时（停滞看的是推进）
                return cleared ? ApplyOutcome.Changed : ApplyOutcome.Seen;
            case LocateKind.Advance:
                await AdvanceToAsync(v, r.OnResidual, r.Step, e.Pose).ConfigureAwait(false);
                return ApplyOutcome.Changed;
            case LocateKind.Stale:
                return DropPosition(v, input, $"位置事件 Cell{cell} 已丢弃：{r.Why}", r.Why);
            // 读到放行范围以外的格：不转故障，以车下次报的位置为准（用户 2026-12-25 定，同老程序）。读到的格先占住，不放行、不换路线：
            // 又读到路线上的格 = 误读，放开接着走；一直在外面的，车停稳后按它报的格登记（OnIdleConfirmedAsync）
            case var _ when _cfg.AutoRecoverOnReconnect:
                if (v.ExtraCells.Contains(cell)) return ApplyOutcome.Seen;
                await AddExtraCellAsync(v, cell).ConfigureAwait(false);
                _journal.Raise(AlarmLevel.Info, AlarmKind.OutOfRange, v.RmsId, $"车{v.RmsId} 读到 Cell{cell}，不在已放行范围（第 {v.ConfirmedStep}~{v.GrantedStep} 步）内：先占住这一格、不再放行，以下次上报的位置为准");
                AuditPosition(v, input, PositionEventOutcome.Inconsistent, $"作业中上报 Cell{cell}，不在 [{v.ConfirmedStep},{v.GrantedStep}] 与残余内：先占住、不放行，以下次上报的位置为准");
                return ApplyOutcome.Changed;
            default:
                await MarkOutOfRangeAsync(v, cell).ConfigureAwait(false);
                AuditPosition(v, input, PositionEventOutcome.OutOfRange, $"作业中上报 Cell{cell}，不在 [{v.ConfirmedStep},{v.GrantedStep}] 与残余内");
                return ApplyOutcome.Changed;
        }
    }

    public async Task<ApplyOutcome> ApplyIdleAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        int cell = input.E.Pose.CellIdx;
        switch (r.Kind) {
            case LocateKind.InPlace:
                v.TouchConfirmed(_ticks.Now);
                _leases.ReconcileLeases(v);
                return ApplyOutcome.Seen;
            case LocateKind.Stale:
                return DropPosition(v, input, $"空闲车位置事件 Cell{cell} 已丢弃：{r.Why}", r.Why);
            default:
                // 空闲车无路线却报了别的格：不搬占用（不改最后确认格，否则等于悄悄放掉原位置占用），上报格冻结，转维护
                await MarkInconsistentAsync(v, cell, $"空闲车{v.RmsId} 无路线却上报 Cell{cell}（最后确认 Cell{v.LastConfirmed.CellIdx}）").ConfigureAwait(false);
                AuditPosition(v, input, PositionEventOutcome.Inconsistent, "空闲车上报原地集之外的格");
                return ApplyOutcome.Changed;
        }
    }

    /// <summary>定位中 / 离线：原地或推进 = 自洽；窗外 = 不自洽；迟到 = 无结论（不算隐式上线）</summary>
    public async Task<ApplyOutcome> ApplyLocatingAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        var e = input.E;
        int cell = e.Pose.CellIdx;
        if (r.Kind == LocateKind.Stale) return DropPosition(v, input, $"定位中的位置事件 Cell{cell} 已丢弃，不作自洽结论：{r.Why}", $"定位中：{r.Why}（不作自洽结论）");
        // 有效确认 = 隐式上线（只改在线性）
        if (await _life.SetOnlineAsync(v, true, VehicleStateCause.CameOnline, "失联期间上报有效确认（隐式上线）").ConfigureAwait(false))
            _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} 失联期间上报位置，按重新上线处理");
        if (r.Kind == LocateKind.Outside) {
            if (_cfg.AutoRecoverOnReconnect) {   // 车可能还在动：先把上报格并入占用、保持定位中，等空闲证据再登记
                await AddExtraCellAsync(v, cell).ConfigureAwait(false);
                AuditPosition(v, input, PositionEventOutcome.Inconsistent, $"定位中上报 Cell{cell}，在冻结占用之外，已并入占用，等车空闲后自动恢复");
                return ApplyOutcome.Changed;
            }
            await MarkInconsistentAsync(v, cell, $"车{v.RmsId} 上报 Cell{cell}，不在冻结占用范围内").ConfigureAwait(false);
            AuditPosition(v, input, PositionEventOutcome.Inconsistent, "定位中上报冻结占用之外的格");
            return ApplyOutcome.Changed;
        }
        // 自洽：车已证明在水位范围内 → 清附加冻结格，转可调度（有活跃路线即作业中、否则空闲，由路线派生）
        await _life.ClearExtraCellsAsync(v).ConfigureAwait(false);
        bool onResidual = r.OnResidual || (r.Kind == LocateKind.InPlace && v.Residual != null);
        await _life.TransitAsync(v, VehicleLife.Schedulable, VehicleStateCause.SelfConsistent,
                v.Route == null ? "定位自洽，空闲" : onResidual ? "定位自洽（旧路线残余段），恢复作业" : "定位自洽，恢复作业").ConfigureAwait(false);
        if (v.Route == null) {
            v.TouchConfirmed(_ticks.Now);
            AuditPosition(v, input, PositionEventOutcome.SelfConsistent, "原地自洽，空闲");
            return ApplyOutcome.Changed;
        }
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} 位置自洽（Cell{cell}），自动恢复作业");
        if (r.Kind == LocateKind.Advance) await AdvanceToAsync(v, r.OnResidual, r.Step, e.Pose).ConfigureAwait(false);
        else v.RestartStallTimer(_ticks.Now);   // 恢复后停滞从此刻起算
        AuditPosition(v, input, PositionEventOutcome.SelfConsistent,
                      r.Kind == LocateKind.Advance ? $"推进自洽（{(r.OnResidual ? "残余" : "当前路线")}第 {r.Step} 步）{(input.ProvenNewer ? "" : "，排序基准为空（不能证明更新）")}" : "原地自洽");
        return ApplyOutcome.Changed;
    }

    /// <summary>位置不自洽（空闲 / 定位中窗外）：上报格同步落库为附加冻结格，车转维护，严重告警；最后确认格不动</summary>
    public async Task MarkInconsistentAsync(VehicleRuntime v, int cell, string what) {
        await AddExtraCellAsync(v, cell).ConfigureAwait(false);   // 附加冻结格扩大占用，同步落库
        await _life.TransitAsync(v, VehicleLife.Maintenance, VehicleStateCause.PositionInconsistent, $"位置不自洽：上报 Cell{cell}").ConfigureAwait(false);
        if (_cfg.AutoRecoverOnReconnect) _journal.Raise(AlarmLevel.Warning, AlarmKind.PositionInconsistent, v.RmsId, $"{what}，原占用与上报格一起封锁，等车空闲后自动恢复");
        else _journal.Raise(AlarmLevel.Critical, AlarmKind.PositionInconsistent, v.RmsId, $"{what}，转维护，原占用与上报格一起封锁，需人工到现场确认");
    }

    /// <summary>上报格并入附加冻结格（只扩大占用）。内存先加（更保守），同步落库失败不抛出，进 PersistFault 对账</summary>
    private async Task AddExtraCellAsync(VehicleRuntime v, int cell) {
        if (!v.ExtraCells.Add(cell)) return;
        _state.ChangeVersion++;
        await _flags.TryPersistSyncAsync(v, () => _io.SaveProgressAsync(v, sync: true, "附加冻结格"), "附加冻结格").ConfigureAwait(false);
    }

    /// <summary>
    /// 已完成步：推进取放等"不换格"的步（占格含别的格的同格步，c* 不计，只能靠它推进）。
    /// 校验：须在 (c, g]（残余为 (rc, rg]）内，且第 c 步到该步全部同格；不过 → 不采信，Warning（每车每种原因一次）+ 审计。
    /// 只对作业中的车生效（冻结车的占用不因进度缩小）；同格推进不换车尾格（UpdateTailCells 同格步不变）。
    /// 推进只缩小占用 → 位置组异步写（Advance / AdvanceResidual 内）。不在这里重评估（OnTaskProgress 可能处在下发调用里重入），下一拍兜底。
    /// 返回是否推进了水位
    /// </summary>
    public async Task<bool> ApplyCompletedStepAsync(VehicleRuntime v, VehicleTaskProgress e) {
        if (e.CompletedStep is not int s || v.State != VehicleState.Working) return false;
        var state = v.State;
        int cBefore = v.ConfirmedStep;
        bool onResidual = v.Residual != null && e.RouteId == v.Residual.Route.RouteId;
        if (!onResidual && v.Route?.RouteId != e.RouteId) return false;   // 已结束路线：由任务进度的路线号规则处理
        var route = onResidual ? v.Residual!.Route : v.Route!;
        int c = onResidual ? v.Residual!.Confirmed : v.ConfirmedStep;
        int g = onResidual ? v.Residual!.Granted : v.GrantedStep;
        if (s <= c) return false;   // 重复 / 已被位置确认覆盖的已完成步（迟到）：无事可做，不算违约（与位置事件 L3 迟到同理）
        if (!VehicleRuntime.IsValidCompletedStep(route, c, g, s)) {
            string why = s > g ? $"已完成步 {s} 超出已许可步 {g}" : $"已完成步 {s}：第 {c} 步到第 {s} 步跨格";
            AuditPositionRaw(v, PositionEventOutcome.CompletedStepRejected, null, e.RouteId, PositionOrderKey.Empty, v.OrderBasis, state, cBefore,
                             $"{(onResidual ? "残余" : "当前路线")}{why}，不采信");
            if (v.ViolationAlarmed.Add($"completed:{why.Split(' ')[0]}"))
                _journal.Raise(AlarmLevel.Warning, AlarmKind.AdapterContractViolation, v.RmsId,
                      $"车{v.RmsId} 路线 {e.RouteId} 上报{why}，不采信（已完成步须在 (c, g] 内且不跨格），占用不变");
            return false;
        }
        await AdvanceToAsync(v, onResidual, s, route.Poses[s]).ConfigureAwait(false);
        AuditPositionRaw(v, PositionEventOutcome.CompletedStepAccepted, route.Poses[s].CellIdx, e.RouteId, PositionOrderKey.Empty, v.OrderBasis, state, cBefore,
                         $"{(onResidual ? "残余" : "当前路线")}已完成步 {s} 通过校验，水位推进");
        return true;
    }

    /// <summary>单车顺延量。有效位置确认后立即刷新（不等下一拍），规划前也整体刷新一次，投影按实际进度</summary>
    public static void UpdateDelay(VehicleRuntime v, int now) {
        if (v.Route == null || v.State != VehicleState.Working) { v.DelayTicks = 0; return; }
        var r = v.Route; int c = v.ConfirmedStep;
        int delay = Math.Max(0, v.ConfirmedAtTick - VehicleRuntime.PlannedArrival(r, c));
        if (c < r.LastStep) delay = Math.Max(delay, now - VehicleRuntime.PlannedArrival(r, c + 1));
        v.DelayTicks = delay;
    }

    /// <summary>Delay = max(0, 最近确认步实际拍 − 计划拍, 当前拍 − 下一步计划拍)，只影响投影</summary>
    public void UpdateDelays(int now) {
        foreach (var v in _vehicles.Values) UpdateDelay(v, now);
    }
}
