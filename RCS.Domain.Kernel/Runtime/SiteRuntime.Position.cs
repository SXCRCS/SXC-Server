// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Position.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节6.3-Shk-位置事件】位置事件处理（方案 v0.7E §6.3，E-3 重构，E-9 第二轮）：过滤 → 定位 → 处置 三段。
// yzc: 过滤只看事件本身与排序基准（与车辆状态无关）：F0 契约规范化 → F1 统一排序 → F2 未确认 → F3 已结束路线；
// yzc: 定位是纯函数（只读车辆记录 + 一个布尔量"已证明更新"，返回 原地 / 推进 / 迟到 / 窗外）；处置按（车辆状态 × 定位结果）查表。
// yzc: E-9：新旧只有一个口径（排序基准，PositionOrdering），原"有序号在 F1 判、只有设备时间在 L2/L4 判"两套口径合一；
// yzc: 基准随位置组落库；非常规结果写结构化审计 PositionEventHandled；另含 §6.3.5 已完成步校验。

/// <summary>yzc: 【章节6.3-Shk-位置事件】§6.3.3 定位结果</summary>
internal enum LocateKind {
    InPlace,   // yzc: 原地：格 ∈ 原地集 A*（锚点格；无活跃路线时并上车尾格）
    Advance,   // yzc: 推进：格在待走区 W 中第一次出现（段 = 残余 / 当前路线，步 = s）
    Stale,     // yzc: 迟到：只在已走区 H，或歧义（H ∩ W）且不能证明更新
    Outside,   // yzc: 窗外：以上都不是（作业中 = 越界；空闲 / 定位中 = 不自洽）
}

internal readonly record struct LocateResult(LocateKind Kind, bool OnResidual = false, int Step = -1, string Why = "");

/// <summary>yzc: 【章节6.3-Shk-位置事件】处置的结果：不处理 / 只算"已看到" / 状态或占用已变（重评估）</summary>
internal enum ApplyOutcome { Ignored, Seen, Changed }

/// <summary>
/// yzc: 【章节6.3-Shk-位置事件】E-9 一条位置事件的处理上下文（过滤段产出，定位 / 处置 / 审计共用）：
/// yzc: Key = 规范化后的排序键；BasisBefore = 处理前的排序基准；ProvenNewer = F1 已证明它比该车见过的所有事件都新
/// </summary>
internal readonly record struct PositionInput(VehiclePositionEvent E, PositionOrderKey Key, PositionOrderKey BasisBefore,
                                              bool ProvenNewer, VehicleState StateBefore, int ConfirmedBefore);

public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节6.3-Shk-位置事件】位置事件入口（§6.3.2 → §6.3.3 → §6.3.4）</summary>
    private void OnPosition(VehiclePositionEvent e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        if (FilterPosition(v, e) is not PositionInput input) return;
        var r = Locate(v, e, input.ProvenNewer, _cfg.BackwardReportIsOutOfRange);
        if (ApplyPosition(v, input, r) == ApplyOutcome.Changed) {
            TryFinishCompleted(v);   // yzc: 编排层 #14c：Completed 先到的，确认 / 残余走完后重查完成判据
            Reevaluate();            // yzc: 事件驱动放行（§8.7A）
        }
    }

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.2 过滤
    // =====================================================================

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】§6.3.2 过滤（与车辆状态无关）。返回 null = 不再往下看。
    /// yzc: F0 契约规范化：只采信车型声明过的排序字段，缺了声明的主维度 = 违约丢弃（每车每种原因告警一次，审计每条）；
    /// yzc: F1 统一排序：排序键 ≤ 基准 → 丢弃（计连续回退，达 #37 阈值 Critical 一次）；否则基准前进——对所有事件、任何车辆状态都执行；
    /// yzc:    序号证明更新而同会话设备时间更旧 → 按序号采信，记违约审计；
    /// yzc: F2 未确认 → 只进监控；F3 路线号既不是当前路线也不是残余所属旧路线 → 已结束路线，丢弃
    /// </summary>
    private PositionInput? FilterPosition(VehicleRuntime v, VehiclePositionEvent e) {
        var basis = v.OrderBasis;
        var state = v.State;
        int cBefore = v.Route != null ? v.ConfirmedStep : -1;
        var n = PositionOrdering.Normalize(e, v.Model.PositionReporting);
        var input = new PositionInput(e, n.Key, basis, false, state, cBefore);

        // yzc: F0
        if (n.Violation is string why) {
            ReportViolation(v, input, PositionEventOutcome.ContractViolation, why, "位置事件已丢弃（§6.3.1 适配层义务）");
            return null;
        }
        // yzc: F1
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
        // yzc: F2
        if (!e.Confirmed) return null;
        // yzc: F3
        if (e.RouteId != null && e.RouteId != v.Route?.RouteId && e.RouteId != v.Residual?.Route.RouteId) {
            Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"已结束路线 {e.RouteId} 的位置事件 Cell{e.Pose.CellIdx} 已丢弃");
            AuditPosition(v, input, PositionEventOutcome.EndedRoute, "路线号既不是当前路线也不是残余所属旧路线");
            return null;
        }
        return input;
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】F1 回退：丢弃并计连续回退；达到附录 A #37 阈值 Critical 一次（之后不再逐条 Info，避免刷屏）</summary>
    private void OnOrderRegressed(VehicleRuntime v, PositionInput input) {
        v.OrderRegressionStreak++;
        AuditPosition(v, input, PositionEventOutcome.OrderRegressed, $"排序键 {input.Key} ≤ 基准 {input.BasisBefore}");
        if (!v.OrderRegressionAlarmed)
            Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId,
                  $"排序键回退的位置事件 Cell{input.E.Pose.CellIdx} 已丢弃（{input.Key} ≤ 基准 {input.BasisBefore}）");
        if (_cfg.OrderRegressionAlarmCount > 0 && !v.OrderRegressionAlarmed && v.OrderRegressionStreak >= _cfg.OrderRegressionAlarmCount) {
            v.OrderRegressionAlarmed = true;
            string what = $"车{v.RmsId} 连续 {v.OrderRegressionStreak} 条位置事件排序键回退（基准 {input.BasisBefore}，最近 {input.Key}）：" +
                          "疑似设备重启后适配层未把会话号加一、或设备时钟回拨；位置无法更新，占用保持不缩。请排查适配层；人工确认车辆位置后登记位置会重置排序基准";
            Raise(AlarmLevel.Critical, AlarmKind.AdapterContractViolation, v.RmsId, what);
            AuditPosition(v, input, PositionEventOutcome.OrderRegressionStreak, what);
        }
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】适配层违约：每条都审计；同一车同一原因只告警一次（人工登记位置后重新计）</summary>
    private void ReportViolation(VehicleRuntime v, PositionInput input, PositionEventOutcome outcome, string why, string action) {
        AuditPosition(v, input, outcome, $"{why}；{action}");
        if (v.ViolationAlarmed.Add(why))
            Raise(AlarmLevel.Warning, AlarmKind.AdapterContractViolation, v.RmsId,
                  $"车{v.RmsId}（车型 {v.ModelId}）适配层违约：{why}（事件 Cell{input.E.Pose.CellIdx} {input.Key}）；{action}。同类违约此后只记审计");
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】位置事件审计（只记非常规结果，见 PositionEventOutcome）；Count = 该车同类累计</summary>
    private void AuditPosition(VehicleRuntime v, PositionInput input, PositionEventOutcome outcome, string detail) =>
        AuditPositionRaw(v, outcome, input.E.Pose.CellIdx, input.E.RouteId, input.Key, input.BasisBefore, input.StateBefore, input.ConfirmedBefore, detail);

    private void AuditPositionRaw(VehicleRuntime v, PositionEventOutcome outcome, int? cell, string? routeId, PositionOrderKey key,
                                  PositionOrderKey basisBefore, VehicleState stateBefore, int confirmedBefore, string detail) {
        long count = v.PositionOutcomeCounts.TryGetValue(outcome, out var c) ? c + 1 : 1;
        v.PositionOutcomeCounts[outcome] = count;
        int confirmedAfter = v.Route != null ? v.ConfirmedStep : -1;
        Audit((seq, tick, utc) => new PositionEventHandled(seq, tick, utc, v.RmsId, outcome, cell, routeId, key, basisBefore,
                                                           stateBefore, confirmedBefore, confirmedAfter, count, detail));
    }

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】排序基准的生命周期（落库随位置组，见 BuildProgressRecord；shk：线 B 起随整行快照 BuildSnapshot【迁移方案§2.3.8】）
    // =====================================================================

    /// <summary>yzc: 【章节6.3-Shk-位置事件】E-9 重启重建：排序基准随位置组恢复（旧数据为 null → 空基准，之后歧义按迟到）</summary>
    private static void RestoreOrderBasis(VehicleRuntime v, VehicleSnapshot sv) => v.OrderBasis = sv.OrderBasis ?? PositionOrderKey.Empty;

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】E-9 重新上线：车型未声明会话号（兼容口径）时只清序号维，防设备重启后序号归零被永久丢弃；
    /// yzc: 设备时间维保留——失联期间积压的旧事件仍能按设备时间证明更旧（原实现整个清零 S，旧事件被当成"已证明更新"）。
    /// yzc: 声明了会话号的车型不清（由会话号区分重启前后）。只改内存：下一次位置组写入带上
    /// </summary>
    private static void OnOnlineOrderBasis(VehicleRuntime v) {
        if (!v.Model.PositionReporting.HasSeqEpoch) v.OrderBasis = PositionOrdering.ClearSequence(v.OrderBasis);
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】E-9 人工登记位置（§8.13）时重置排序基准与违约 / 回退记账：人工登记的位置是新的真值，
    /// yzc: 登记后车无路线、待走区为空，迟到的旧事件只会落到"原地"或"窗外 → 维护"，不会少占；不重置的话，序号已重置却没加会话号的设备读回会被永久丢弃。
    /// yzc: 调用方随后同步写位置组（基准与位置同组落库）
    /// </summary>
    private static void ResetOrderBasis(VehicleRuntime v) {
        v.OrderBasis = PositionOrderKey.Empty;
        v.OrderRegressionStreak = 0;
        v.OrderRegressionAlarmed = false;
        v.ViolationAlarmed.Clear();
    }

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.3 定位
    // =====================================================================

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】§6.3.3 定位：在执行视图上查一次。纯函数，只读车辆记录。
    /// yzc: 执行视图：锚点格 A = 有残余 ? 旧路线第 rc 步格 : 有路线 ? 当前路线第 c 步格 : 最后确认格；无路线时原地集并上车尾格；
    /// yzc: 待走区 W = 旧路线 (rc, rg] 依次接当前路线 (c, g]；已走区 H = 旧路线 [0, rc) ∪ 当前路线 [0, c)；
    /// yzc: 路线号 = 旧路线时 W、H 只取旧路线部分。
    /// yzc: L1 原地 → L2 W 中第一次出现（歧义且不能证明更新 = 迟到）→ L3 H = 迟到（#34 可改越界）→ 否则窗外。
    /// yzc: E-9：新旧只用 provenNewer 一个量（F1 已丢弃能证明更旧的事件，原 L4"设备时间更旧 → 迟到"前移到 F1）
    /// </summary>
    internal static LocateResult Locate(VehicleRuntime v, VehiclePositionEvent e, bool provenNewer, bool backwardIsOutOfRange) {
        int cell = e.Pose.CellIdx;
        var res = v.Residual;
        var route = v.Route;
        bool oldOnly = res != null && e.RouteId == res.Route.RouteId;

        // yzc: L1 原地
        int anchor = res != null ? res.Route.Poses[res.Confirmed].CellIdx
                   : route != null && v.ConfirmedStep >= 0 ? route.Poses[v.ConfirmedStep].CellIdx
                   : v.LastConfirmed.CellIdx;
        if (cell == anchor || (route == null && v.TailCells.Contains(cell))) return new LocateResult(LocateKind.InPlace);

        // yzc: 已走区 H（不含锚点）
        bool inH = (res != null && FindStep(res.Route, cell, 0, res.Confirmed - 1) >= 0)
                || (!oldOnly && route != null && FindStep(route, cell, 0, v.ConfirmedStep - 1) >= 0);

        // yzc: L2 待走区 W：先旧路线 (rc, rg]，再当前路线 (c, g]（有残余时当前路线第 0 步 = rg 的格，从第 1 步起不重复）
        int rs = res != null ? FindStep(res.Route, cell, res.Confirmed + 1, res.Granted) : -1;
        int cs = rs < 0 && !oldOnly && route != null ? FindStep(route, cell, Math.Max(v.ConfirmedStep + 1, res != null ? 1 : 0), v.GrantedStep) : -1;
        if (rs >= 0 || cs >= 0) {
            if (inH && !provenNewer)
                return new LocateResult(LocateKind.Stale, Why: "格在已走区与待走区都出现，且不能证明是新事件（歧义）");
            return new LocateResult(LocateKind.Advance, OnResidual: rs >= 0, Step: rs >= 0 ? rs : cs);
        }

        // yzc: L3 已走区
        if (inH) {
            if (backwardIsOutOfRange && provenNewer) return new LocateResult(LocateKind.Outside, Why: "倒退上报（附录 A #34 = 越界）");
            return new LocateResult(LocateKind.Stale, Why: "格只在已走区（迟到的旧事件）");
        }
        return new LocateResult(LocateKind.Outside);
    }

    /// <summary>yzc: 在 Route 的 [from, to] 步里找该格第一次出现的步序；找不到返回 -1</summary>
    private static int FindStep(Route r, int cell, int from, int to) {
        for (int s = Math.Max(0, from); s <= to && s < r.Poses.Count; s++)
            if (r.Poses[s].CellIdx == cell) return s;
        return -1;
    }

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.4 处置
    // =====================================================================

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】§6.3.4 处置表（车辆状态 × 定位结果）。
    /// yzc: 不对称是有意的：作业中窗外 = 越界 → 故障；空闲 / 定位中窗外 = 不自洽 → 维护。两者都只扩大占用、不缩小
    /// </summary>
    private ApplyOutcome ApplyPosition(VehicleRuntime v, PositionInput input, LocateResult r) {
        switch (v.State) {
            case VehicleState.Fault or VehicleState.Maintenance:
                return ApplyHandled(v, input, r);
            case VehicleState.Offline or VehicleState.Locating:
                return ApplyLocating(v, input, r);
            case VehicleState.Idle:
                return ApplyIdle(v, input, r);
            case VehicleState.Working:
                return ApplyWorking(v, input, r);
            default:
                return ApplyOutcome.Ignored;
        }
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】故障 / 维护（人工处置态）：位置只进监控，生命周期不变，等人工。
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.3.3 有效确认即证明在线：只清"不在线"标志。
    /// yzc: E-9：每条留审计；报到冻结占用之外的格时 Warning（同一格只告警一次）——人工处置期间车被推走 / 自行移动要有证据
    /// </summary>
    private ApplyOutcome ApplyHandled(VehicleRuntime v, PositionInput input, LocateResult r) {
        if (r.Kind == LocateKind.Stale) return ApplyOutcome.Ignored;
        SetOnline(v, true, VehicleStateCause.CameOnline, "上报有效确认");
        int cell = input.E.Pose.CellIdx;
        bool outside = !v.OccupiedCells().Contains(cell);
        AuditPosition(v, input, PositionEventOutcome.MonitorOnly,
                      outside ? $"{input.StateBefore}车上报 Cell{cell}，在冻结占用之外；只进监控，占用不变" : $"{input.StateBefore}车上报 Cell{cell}；只进监控");
        if (outside && v.ViolationAlarmed.Add($"monitor:{cell}"))
            Raise(AlarmLevel.Warning, AlarmKind.PositionInconsistent, v.RmsId,
                  $"{input.StateBefore}车{v.RmsId} 上报 Cell{cell}，不在冻结占用内（人工处置期间车辆位置变化？）；占用不变，处置时请核对实际位置");
        return ApplyOutcome.Ignored;
    }

    private ApplyOutcome ApplyWorking(VehicleRuntime v, PositionInput input, LocateResult r) {
        var e = input.E;
        int cell = e.Pose.CellIdx;
        switch (r.Kind) {
            case LocateKind.InPlace:
                // yzc: 重复上报：不推进，也不刷新停滞计时（停滞看的是推进）。声明"停稳上报 = 整车就位"的车型，
                // yzc: Moving=否、c* = g、无残余 → 停稳确认，只清车尾格、不收回许可（§8.4）
                if (TryStopConfirm(v, e)) return ApplyOutcome.Changed;
                return ApplyOutcome.Seen;
            case LocateKind.Advance:
                if (r.OnResidual) AdvanceResidual(v, r.Step, e.Pose);
                else Advance(v, r.Step);   // yzc: 落在当前路线段 = 残余已走完，Advance 内清残余
                return ApplyOutcome.Changed;
            case LocateKind.Stale:
                Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"位置事件 Cell{cell} 已丢弃：{r.Why}");
                AuditPosition(v, input, PositionEventOutcome.Stale, r.Why);
                return ApplyOutcome.Ignored;
            default:
                MarkOutOfRange(v, cell);
                AuditPosition(v, input, PositionEventOutcome.OutOfRange, $"作业中上报 Cell{cell}，不在 [{v.ConfirmedStep},{v.GrantedStep}] 与残余内{(r.Why != "" ? "：" + r.Why : "")}");
                return ApplyOutcome.Changed;
        }
    }

    private ApplyOutcome ApplyIdle(VehicleRuntime v, PositionInput input, LocateResult r) {
        int cell = input.E.Pose.CellIdx;
        switch (r.Kind) {
            case LocateKind.InPlace:
                v.ConfirmedAtTick = Now;
                ReconcileLeases(v);
                return ApplyOutcome.Seen;
            case LocateKind.Stale:
                Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"空闲车位置事件 Cell{cell} 已丢弃：{r.Why}");
                AuditPosition(v, input, PositionEventOutcome.Stale, r.Why);
                return ApplyOutcome.Ignored;
            default:
                // yzc: 空闲车无路线却报了别的格：不搬占用（不改最后确认格），上报格冻结，转维护（修复：原实现把最后确认格改成上报格 = 悄悄放掉原位置占用）
                MarkInconsistent(v, cell, $"空闲车{v.RmsId} 无路线却上报 Cell{cell}（最后确认 Cell{v.LastConfirmed.CellIdx}）");
                AuditPosition(v, input, PositionEventOutcome.Inconsistent, "空闲车上报原地集之外的格");
                return ApplyOutcome.Changed;
        }
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】定位中 / 离线：原地或推进 = 自洽；窗外 = 不自洽；迟到 = 无结论（不算隐式上线）</summary>
    private ApplyOutcome ApplyLocating(VehicleRuntime v, PositionInput input, LocateResult r) {
        var e = input.E;
        int cell = e.Pose.CellIdx;
        if (r.Kind == LocateKind.Stale) {
            Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"定位中的位置事件 Cell{cell} 已丢弃，不作自洽结论：{r.Why}");
            AuditPosition(v, input, PositionEventOutcome.Stale, $"定位中：{r.Why}（不作自洽结论）");
            return ApplyOutcome.Ignored;
        }
        // yzc: 【章节8.3-Shk-车辆状态机】§8.3.3 有效确认 = 隐式上线（只改在线性）
        if (SetOnline(v, true, VehicleStateCause.CameOnline, "失联期间上报有效确认（隐式上线）"))
            Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} 失联期间上报位置，按重新上线处理");
        if (r.Kind == LocateKind.Outside) {
            MarkInconsistent(v, cell, $"车{v.RmsId} 上报 Cell{cell}，不在冻结占用范围内");
            AuditPosition(v, input, PositionEventOutcome.Inconsistent, "定位中上报冻结占用之外的格");
            return ApplyOutcome.Changed;
        }
        // yzc: 自洽：车已证明在水位范围内 → 清附加冻结格，转可调度（有活跃路线即作业中、否则空闲，由路线派生）
        ClearExtraCells(v);
        bool onResidual = r.OnResidual || (r.Kind == LocateKind.InPlace && v.Residual != null);
        Transit(v, VehicleLife.Schedulable, VehicleStateCause.SelfConsistent,
                v.Route == null ? "定位自洽，空闲" : onResidual ? "定位自洽（旧路线残余段），恢复作业" : "定位自洽，恢复作业");
        if (v.Route == null) {
            v.ConfirmedAtTick = Now;
            AuditPosition(v, input, PositionEventOutcome.SelfConsistent, "原地自洽，空闲");
            return ApplyOutcome.Changed;
        }
        Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} 位置自洽（Cell{cell}），自动恢复作业");
        if (r.Kind == LocateKind.Advance) {
            if (r.OnResidual) AdvanceResidual(v, r.Step, e.Pose); else Advance(v, r.Step);
        } else {
            v.ConfirmedAtTick = Now; v.LastGrantTick = Now;   // yzc: 恢复后停滞从此刻起算
        }
        AuditPosition(v, input, PositionEventOutcome.SelfConsistent,
                      r.Kind == LocateKind.Advance ? $"推进自洽（{(r.OnResidual ? "残余" : "当前路线")}第 {r.Step} 步）{(input.ProvenNewer ? "" : "，排序基准为空（不能证明更新）")}" : "原地自洽");
        // yzc: 【章节8.3-Shk-车辆状态机】解冻后的重规划（重启 / 掉线 / 人工恢复后这条路线已没有软预约）由迁移入口统一排队（§8.3.2 解冻）
        return ApplyOutcome.Changed;
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】位置不自洽（空闲 / 定位中窗外）：上报格同步落库为附加冻结格，车转维护，严重告警；最后确认格不动</summary>
    private void MarkInconsistent(VehicleRuntime v, int cell, string what) {
        v.ExtraCells.Add(cell);
        // yzc: 【章节8.4-Shk-执行期占用】S4：内存已加格（更保守）；同步落库失败不抛出，进 PersistFault 对账
        TryPersistSync(v, () => SaveExtraCells(v, sync: true), "附加冻结格");   // yzc: 附加冻结格扩大占用，同步落库
        Transit(v, VehicleLife.Maintenance, VehicleStateCause.PositionInconsistent, $"位置不自洽：上报 Cell{cell}");   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口
        Raise(AlarmLevel.Critical, AlarmKind.PositionInconsistent, v.RmsId, $"{what}，转维护，原占用与上报格一起封锁，需人工到现场确认");
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】停稳确认（§6.3.4 作业中 × 原地，§8.4）：车型声明 ReportsMovingState 且"停稳上报 = 整车就位"，
    /// yzc: 事件 Moving=否、c* = 已许可步、无残余、有车尾格 → 只清车尾格，不收回许可、不结束路线
    /// </summary>
    private bool TryStopConfirm(VehicleRuntime v, VehiclePositionEvent e) {
        var cap = v.Model.PositionReporting;
        if (!cap.ReportsMovingState || !cap.StopReportMeansSettled || e.Moving) return false;
        if (v.Residual != null || v.TailCells.Count == 0 || v.EffectiveConfirmedStep() != v.GrantedStep) return false;
        v.TailCells.Clear();
        _changeVersion++;   // yzc: 占用缩小
        SaveProgress(v, sync: false);
        ReconcileLeases(v);
        return true;
    }

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.5 已完成步（任务进度上的 CompletedStep）
    // =====================================================================

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5 已完成步：推进取放等"不换格"的步（占格含别的格的同格步，c* 不计，只能靠它推进）。
    /// yzc: 校验：须在 (c, g]（残余为 (rc, rg]）内，且第 c 步到该步全部同格；不过 → 不采信，Warning（每车每种原因一次）+ 审计。
    /// yzc: 只对作业中的车生效（冻结车的占用不因进度缩小，与位置事件"只进监控 / 定位自洽"一致）；同格推进不换车尾格（UpdateTailCells 同格步不变）。
    /// yzc: 推进只缩小占用 → 位置组异步写（Advance / AdvanceResidual 内）。不在这里重评估（OnTaskProgress 可能处在下发调用里重入），下一拍兜底。
    /// yzc: 返回是否推进了水位
    /// </summary>
    private bool ApplyCompletedStep(VehicleRuntime v, VehicleTaskProgress e) {
        if (e.CompletedStep is not int s || v.State != VehicleState.Working) return false;
        var state = v.State;
        int cBefore = v.ConfirmedStep;
        bool onResidual = v.Residual != null && e.RouteId == v.Residual.Route.RouteId;
        if (!onResidual && v.Route?.RouteId != e.RouteId) return false;   // yzc: 已结束路线：由任务进度的路线号规则处理
        var route = onResidual ? v.Residual!.Route : v.Route!;
        int c = onResidual ? v.Residual!.Confirmed : v.ConfirmedStep;
        int g = onResidual ? v.Residual!.Granted : v.GrantedStep;
        if (s <= c) return false;   // yzc: 重复 / 已被位置确认覆盖的已完成步（迟到）：无事可做，不算违约（与位置事件 L3 迟到同理）
        if (!VehicleRuntime.IsValidCompletedStep(route, c, g, s)) {
            string why = s > g ? $"已完成步 {s} 超出已许可步 {g}" : $"已完成步 {s}：第 {c} 步到第 {s} 步跨格";
            AuditPositionRaw(v, PositionEventOutcome.CompletedStepRejected, null, e.RouteId, PositionOrderKey.Empty, v.OrderBasis, state, cBefore,
                             $"{(onResidual ? "残余" : "当前路线")}{why}，不采信（§6.3.5）");
            if (v.ViolationAlarmed.Add($"completed:{why.Split(' ')[0]}"))
                Raise(AlarmLevel.Warning, AlarmKind.AdapterContractViolation, v.RmsId,
                      $"车{v.RmsId} 路线 {e.RouteId} 上报{why}，不采信（§6.3.5 已完成步须在 (c, g] 内且不跨格），占用不变");
            return false;
        }
        if (onResidual) AdvanceResidual(v, s, route.Poses[s]); else Advance(v, s);
        AuditPositionRaw(v, PositionEventOutcome.CompletedStepAccepted, route.Poses[s].CellIdx, e.RouteId, PositionOrderKey.Empty, v.OrderBasis, state, cBefore,
                         $"{(onResidual ? "残余" : "当前路线")}已完成步 {s} 通过校验，水位推进");
        return true;
    }
}
