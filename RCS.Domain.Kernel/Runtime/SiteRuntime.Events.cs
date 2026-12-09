// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Events.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 上行事件处理（方案 §6.3 位置判据见 SiteRuntime.Position.cs、§8.3 车辆状态机、§10 补充表）。都在门锁内被调用。
public sealed partial class SiteRuntime {

    // yzc: 【章节6.3-Shk-位置事件】位置事件的过滤 / 定位 / 处置已移到 SiteRuntime.Position.cs（方案 v0.7E §6.3，E-3 重构）；
    // yzc: 这里只保留水位推进（Advance / AdvanceResidual）、越界（MarkOutOfRange）与其它上行事件。

    /// <summary>yzc: Confirmed 推进水位：唯一能缩小执行期占用的操作（方案 §8.4）</summary>
    private void Advance(VehicleRuntime v, int step) {
        var r = v.Route!;
        v.ConfirmedStep = step;
        v.LastConfirmed = r.Poses[step];
        v.ConfirmedAtTick = Now;
        v.LastGrantTick = Math.Max(v.LastGrantTick, Now);
        UpdateProgressOnConfirm(v, r.Poses[step].CellIdx);                    // yzc: 避让规格 §16.2：只有原目标静态距离创新低才重置预算（任意推进不再清零）
        UpdateDelay(v, Now);                                                    // yzc: 编排层 #23：确认后立即刷新顺延量，随后的重评估 / 规划按实际进度投影
        // yzc: 编排层 #25：牺牲车新路线的有效确认水位从第 0 步前推（跳步也算）→ 解除环内可见性豁免；旧残余推进走 AdvanceResidual，不算
        if (v.YieldExempt is { } ye && ye.RouteId == r.RouteId && step >= 1) v.YieldExempt = null;
        _changeVersion++;                                                       // yzc: 占用缩小，排队请求可以重试
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：本路线的位置确认是执行证据——已规划 / 已下发 → 执行中（经唯一入口；收尾中不变）
        if (v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched)
            ChangeRouteState(v, RouteStatus.Executing, RouteStateCause.ExecutionEvidence, $"位置确认第 {step} 步");
        v.DispatchUnconfirmed = false;                                         // yzc: 段许可更新 §8.9 开发规格：新路线的位置确认 = 车已收到路线
        OnDispatchEvidence(v, r.RouteId);                                       // yzc: 避让规格 §16.5：新路线的位置确认也是接收证据，下发结果未知就此对账
        // yzc: UpdateKUn D-1 车尾格随确认更新（B：停在段尾不算）。
        // yzc: 编排层 #14b：末步的位置确认不是停稳证据（本车型不报运动状态），按"仍在行进"算车尾、不清尾；清尾只在完成判据成立时由 EndRoute 做
        v.UpdateTailCells(r, step, step < v.GrantedStep || step == r.LastStep, _cfg.TailCells);
        // yzc: 新 Route 已经走出第 0 步，说明旧 Route 的残余段一定走完了
        if (v.Residual != null && step >= 1) { _table.RemoveRoute(v.Residual.Route.RouteId); v.Residual = null; }
        SaveProgress(v, sync: false);   // yzc: 编排层 #16：步号 / 车尾 / 残余清除同一组写；只缩小占用，可异步（带版本，旧写不会覆盖新写）
        ReconcileLeases(v);
        // yzc: 编排层 #14b：走到末步不再直接结束路线（要等 Completed，见 TryFinishCompleted）；
        // yzc: 编排层 #14a：收尾中的路线 C=G 也不再推断"整车停稳"而结束，只认停稳证据
    }

    /// <summary>
    /// yzc: 编排层 #14b/#14c：严格完成判据（合取）——收到本路线的 Completed、有效确认水位 c* = G = 末步、无残余、无附加冻结格。
    /// yzc: Completed 先到时只记"待终点确认"（CompletedReported），之后每次位置确认 / 残余走完都重查；有附加冻结格时不采信，只认人工登记。
    /// yzc: 成立即以末步位姿结束路线（Completed 本身就是停稳证据，可清车尾）。返回是否结束
    /// </summary>
    private bool TryFinishCompleted(VehicleRuntime v) {
        if (!v.CompletedReported || v.Route is not { } r) return false;
        // yzc: 【章节8.4-Shk-执行期占用】S1：完成判据的"走到末步"改用有效确认步 c*（路线以原地步收尾时 c 永远到不了末步，Completed 永远不被采信）
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：完成进度视同"已完成步 = 末步"——c* = 末步，或末步通过已完成步校验（第 c 步到末步全部同格，占格可含别的格）都算走到
        if (!v.ReachedStep(r.LastStep) || v.GrantedStep != r.LastStep || v.Residual != null || v.ExtraCells.Count > 0) return false;
        // yzc: 【章节8.3-Shk-车辆状态机】E-10 R4：不再按车辆状态排除——§8.4 收回规则③：冻结车（故障 / 维护 / 定位中 / 离线）照常按证据结束路线、车辆状态不变
        // yzc: （故障仍是故障，等人工）。冻结车的位置事件不推进水位，只有冻结前已走到末步的车会命中——正是"完成滞留超时转故障后才补到 Completed"那一类
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：经进终态的唯一入口（收尾中 / 取消中的路线设备报完成同样按完成收口：设备事实优先，审计标"取消未生效"）
        return FinishRoute(v, r.Poses[r.LastStep], RouteStatus.Completed, RouteStateCause.DeviceCompleted,
                           "完成判据成立（c* = G = 末步、无残余、无附加冻结格）", stopStep: r.LastStep);
    }

    /// <summary>yzc: 推进旧 Route 的残余占用；走到旧许可末端（= 新 Route 第 0 步）时残余清除</summary>
    private void AdvanceResidual(VehicleRuntime v, int step, Pose pose) {
        var res = v.Residual!;
        res.Confirmed = step;
        v.LastConfirmed = pose; v.ConfirmedAtTick = Now;
        UpdateProgressOnConfirm(v, pose.CellIdx);   // yzc: 避让规格 §16.2：残余段上的确认位置同样参与进展判定
        _changeVersion++;   // yzc: 残余占用缩小
        bool resDone = v.EffectiveResidualStep() >= res.Granted;   // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：残余走完按 rc* == rg（残余以原地步收尾时 rc 推不到 rg）
        if (resDone) { _table.RemoveRoute(res.Route.RouteId); v.Residual = null; }
        v.UpdateTailCells(res.Route, step, !resDone, _cfg.TailCells);           // yzc: UpdateKUn D-1 残余推进也更新车尾格
        SaveProgress(v, sync: false);   // yzc: v0.7A / 编排层 #16：残余推进 / 清除与车尾同一组写，只缩小占用，可异步（带版本）
        ReconcileLeases(v);
    }

    /// <summary>
    /// yzc: 越界（判据⑦）：车上报了已许可范围之外的位置 = 硬件失控信号。车转故障，占用冻结为"原范围 ∪ 上报格"，
    /// yzc: 软预约删除（不留幽灵占用），CRITICAL 告警等人工（方案 §6.2，修复对照评审 D10）。
    /// </summary>
    private void MarkOutOfRange(VehicleRuntime v, int cell) {
        var r = v.Route!;
        v.ExtraCells.Add(cell);
        // yzc: 【章节8.4-Shk-执行期占用】S4：内存已加格（更保守）；落库失败不抛出，进 PersistFault 对账（对账会补写附加冻结格）
        TryPersistSync(v, () => SaveExtraCells(v, sync: true), "附加冻结格");   // yzc: v0.7A：越界上报格扩大占用，同步落库再转故障
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：路线经唯一入口转收尾中（原来只改状态值，不删已许可步之后的软预约、不落库、不停重发）
        EnterClosing(v, RouteStateCause.OutOfRange, null, $"越界上报 Cell{cell}");
        // yzc: 【章节8.3-Shk-车辆状态机】经唯一迁移入口转故障：出待重评估清单、删除该车全部软预约（含残余旧路线，原来只删当前路线）、落库、审计
        EnterFault(v, VehicleStateCause.OutOfRange, $"越界上报 Cell{cell}");
        Raise(AlarmLevel.Critical, AlarmKind.OutOfRange, v.RmsId,
            $"越界：车{v.RmsId} 上报 Cell{cell}，不在已许可范围（第 {v.ConfirmedStep}~{v.GrantedStep} 步）内，原范围与上报格均已封锁，需人工处理");
    }

    /// <summary>
    /// yzc: 任务进度（方案 §10 补充表）。编排层 #14a/#14b/#14c：只按有效停稳证据收回占用，完成按严格判据结束；
    /// yzc: 旧残余路线的结束类进度单独处理（OnResidualStopped）。
    /// </summary>
    private void OnTaskProgress(VehicleTaskProgress e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：进度带已完成步的，先按 (c, g] + 同格校验推进当前路线 / 残余的水位（不过即不采信、告警、审计），再按状态走原流程
        ApplyCompletedStep(v, e);
        // yzc: 【章节8.4-Shk-执行期占用】S3（E-7 定稿）：冻结车（故障 / 维护 / 定位中 / 离线）的结束类进度按与作业中的车**同一套**收回规则判定——
        // yzc: §8.4 收回规则②③写明"故障 / 维护 / 离线 / 定位中保持原状态"而路线照常结束：停稳步是设备对自身位置的唯一证据，车辆状态不是占用来源；
        // yzc: 附加冻结格（越界 / 不自洽）仍一律不采信（OnRouteStopped / OnResidualStopped 第一关）。合法化后车辆状态不变、不续原作业（LegalizeStop 只对空闲车重排队）。
        // yzc: 曾试行"冻结车一律不采信"，与收回规则③冲突，且让停滞转故障的车停稳后路线卡在收尾（P1-10 / S-2 回退），已撤回

        if (v.Residual != null && e.RouteId == v.Residual.Route.RouteId) {
            if (e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled) {
                OnResidualStopped(v, e);
                Reevaluate();
            } else if (e.Status == KernelTaskStatus.Completed) {
                // yzc: 【章节8.4-Shk-执行期占用】S6：残余旧路线报完成：设备已改走新路线，丢弃但留审计与告警（原来静默 return）
                AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, OccSnapshot(v), false, "残余旧路线报完成：设备已改走新路线，不改变占用");
                Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 残余旧路线 {e.RouteId} 报完成：设备已改走新路线，不改变占用，丢弃");
            }
            return;
        }
        if (v.Route == null || v.Route.RouteId != e.RouteId) {
            // yzc: 【章节8.4-Shk-执行期占用】已被替换的旧路线送来的停稳步不再静默丢弃：残余已走完 / 替换时没有残余时，
            // yzc: 停稳步承诺同样作废了已收下的新路线，要按 §8.4 判断是否合法化为停步（OnSupersededStopped）
            if (e.StopStep is int && e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled
                && v.SupersededRoutes.FindIndex(x => x.RouteId == e.RouteId) is int si and >= 0) {
                OnSupersededStopped(v, e, v.SupersededRoutes[si].GrantedAtReplace);
                Reevaluate();
            } else if (e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled or KernelTaskStatus.Completed) {
                // yzc: 【章节8.4-Shk-执行期占用】S6：非当前、非残余路线且不满足旧路线停稳步条件的结束类进度：丢弃但记 Stale 审计 + Info 告警（原来静默 return，现场排查看不到证据链）
                AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, OccSnapshot(v), false, $"已结束路线 {e.RouteId} 的 {e.Status} 已丢弃（不是当前路线 / 残余，也不满足旧路线停稳步条件）");
                Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 已结束路线 {e.RouteId} 的 {e.Status} 已丢弃");
            }
            return;
        }
        switch (e.Status) {
            // yzc: 段许可更新 §8.9 开发规格 Defer 条件 2：Accepted / Executing 即"车已确认收到路线"，解除下发未确认；
            // yzc: 不在这里调 Reevaluate（可能正处在 PlanAndDispatch 的下发调用里重入），待重评估的车下一拍兜底重算
            // yzc: 避让规格 §16.5：Accepted / Executing 是本路线的接收证据——命令记为已接受，"下发结果未知"冻结就此对账解除（确认新路线有效）
            case KernelTaskStatus.Accepted: v.DispatchUnconfirmed = false; OnDispatchEvidence(v, e.RouteId); break;
            case KernelTaskStatus.Executing:
                v.DispatchUnconfirmed = false; OnDispatchEvidence(v, e.RouteId);
                // yzc: 【章节10-Shk-指令与任务状态机】E-11：经唯一入口；收尾中 / 终态后迟到的执行中不改状态（不复活）
                if (v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched)
                    ChangeRouteState(v, RouteStatus.Executing, RouteStateCause.ExecutionEvidence, "适配层上报执行中");
                break;
            case KernelTaskStatus.Completed:
                // yzc: 编排层 #14c：先记账，判据不满足就等之后的确认重查（不丢）；重复的 Completed 只是重复记账
                v.CompletedReported = true;
                if (!TryFinishCompleted(v))
                    Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId,
                          $"车{v.RmsId} 路线 {e.RouteId} 的 Completed 先到（已确认第 {v.ConfirmedStep} 步 / 已许可第 {v.GrantedStep} 步 / 末步 {v.Route.LastStep}"
                          + $"{(v.Residual != null ? " / 残余未走完" : "")}{(v.ExtraCells.Count > 0 ? " / 有附加冻结格" : "")}），记为待终点确认");
                break;
            case KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled:
                Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 路线 {e.RouteId} {e.Status}{(e.Reason != null ? "：" + e.Reason : "")}");
                OnRouteStopped(v, e);
                Reevaluate();
                break;
        }
    }

    /// <summary>
    /// yzc: 编排层 #14a：当前路线的失败 / 拒绝 / 取消。只按有效停稳证据收回占用（13-编排层 §2.3）：
    /// yzc: ① 有附加冻结格 → 不采信，占用不变，只认人工登记；② 停稳步越出 [C, G] → 不钳位，转故障告警；
    /// yzc: ③ 残余未走完 → 当前路线的停稳步不采信；④ 以上都过 → 按停稳位姿结束；
    /// yzc: ⑤ 没有停稳步：路线从未执行就被拒绝（C=G=0、无残余、没收到 Executing）→ 车没动过，以第 0 步结束（不清车尾）；
    /// yzc:    否则转收尾中，不以 C=G 推断整车停稳。时间到、失联都不释放占用。
    /// </summary>
    private void OnRouteStopped(VehicleRuntime v, VehicleTaskProgress e) {
        var r = v.Route!;
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：原因按进度原话分型；终态 / 收尾意图按 RouteStateRules.TerminalOnStop（取消中 → 已取消；已在收尾 → 沿用意图；否则失败 / 拒绝 / 已取消）。
        // yzc: 原来拒绝记成失败、取消中的失败记成失败、收尾意图丢失
        var cause = RouteStateRules.CauseOf(e.Status);
        var status = RouteStateRules.TerminalOnStop(v.RouteState?.Intent, v.RouteState?.CancelMode, e.Status);
        var before = OccSnapshot(v);   // yzc: 【章节8.4-Shk-执行期占用】每个分支都记一条停稳证据审计（处理前后占用）
        if (v.ExtraCells.Count > 0) {
            EnterClosing(v, cause, e.Status, $"{e.Status}：有附加冻结格，停稳步不采信，只认人工登记位置");
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "有附加冻结格");
            return;
        }
        if (e.StopStep is int st) {
            if (st < v.ConfirmedStep || st > v.GrantedStep) {
                StopStepOutOfRange(v, r, st, $"{e.Status}");
                AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} 不在 [{v.ConfirmedStep},{v.GrantedStep}]");
                return;
            }
            if (v.Residual != null) {
                EnterClosing(v, cause, e.Status, $"{e.Status} 停稳步 {st}：旧路线残余还没走完，当前路线的停稳步不采信");
                AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "旧路线残余还没走完（按新路线步号收回会丢掉残余）");
                return;
            }
            FinishRoute(v, r.Poses[st], status, cause, $"{e.Status} 停稳步 {st}{(e.Reason != null ? "：" + e.Reason : "")}", stopStep: st);
            AuditStop(v, e, r.Poses[st].CellIdx, StopEvidenceOutcome.Legalized, r.RouteId, before, false, "当前路线停稳步，c = g = 停稳步");
            return;
        }
        // yzc: 【章节10-Shk-指令与任务状态机】从未执行即被拒绝（C=G=0、无残余、没进执行中）→ 车没动过，以第 0 步结束为"拒绝"（取消中则已取消），不清车尾
        if (e.Status == KernelTaskStatus.Rejected && v.ConfirmedStep == 0 && v.GrantedStep == 0 && v.Residual == null
            && v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched) {
            FinishRoute(v, r.Poses[0], status, cause, $"从未执行即被拒绝{(e.Reason != null ? "：" + e.Reason : "")}", stopEvidence: false);
            return;
        }
        EnterClosing(v, cause, e.Status, $"{e.Status} 未带停稳步");
        AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "未带停稳步：占用不缩，转收尾中");
    }

    /// <summary>
    /// yzc: 编排层 #14a：旧残余路线的失败 / 拒绝 / 取消。停稳步须落在残余的 [C, G] 内、且无附加冻结格；
    /// yzc: 【章节8.4-Shk-执行期占用】有效 → 按 §8.4 L1485：残余收回到停稳步，**无论停稳步是否等于残余末端**，当前路线在适配层均已作废
    /// yzc: （停稳步承诺覆盖该车全部后续命令）→ 直接结束当前路线（§10：失败，不经收尾），以停稳位姿接续作业（重新排队到原终点）。
    /// yzc: 原实现在"停稳步 = 残余末端且当前路线正常"时只把残余当走完、保留新路线——可新路线已被设备作废，不会再有人执行它，
    /// yzc: 内核却一直等它（不签不缩、只能人工）；停稳证据也没清车尾格。现统一走 LegalizeStop。
    /// yzc: 无停稳步 / 越界 → 与当前路线同样处理（收尾 / 故障），占用不缩小。
    /// </summary>
    private void OnResidualStopped(VehicleRuntime v, VehicleTaskProgress e) {
        var res = v.Residual!;
        var before = OccSnapshot(v);
        Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 旧路线（残余）{e.RouteId} {e.Status}{(e.Reason != null ? "：" + e.Reason : "")}");
        if (v.ExtraCells.Count > 0) {
            EnterClosing(v, RouteStateRules.CauseOf(e.Status), e.Status, $"残余路线 {e.Status}：有附加冻结格，停稳步不采信");
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "有附加冻结格");
            return;
        }
        if (e.StopStep is not int st) {
            EnterClosing(v, RouteStateRules.CauseOf(e.Status), e.Status, $"残余路线 {e.Status} 未带停稳步");
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "残余路线未带停稳步：占用不缩，转收尾中");
            return;
        }
        if (st < res.Confirmed || st > res.Granted) {
            StopStepOutOfRange(v, res.Route, st, $"残余路线 {e.Status}");
            AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} 不在残余 [{res.Confirmed},{res.Granted}]");
            return;
        }
        LegalizeStop(v, e, res.Route.Poses[st],
                     st == res.Granted ? "停在残余末端，但停稳步承诺已作废新路线" : $"走不到多许可点（残余已许可到第 {res.Granted} 步）");
    }

    /// <summary>yzc: 编排层 #14a：停稳步越界——不钳位，车转故障，路线不结束，占用不缩小，Critical 告警等人工</summary>
    private void StopStepOutOfRange(VehicleRuntime v, Route r, int st, string what) {
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：当前路线经唯一入口转收尾中（原来只改状态值）
        if (v.Route != null) EnterClosing(v, RouteStateCause.StopStepOutOfRange, null, $"{what} 停稳步 {st} 越界");
        // yzc: 【章节8.3-Shk-车辆状态机】软预约随转故障由迁移入口统一删除（冻结 ⇒ 无窗口）；已冻结的车本来就没有窗口
        EnterFault(v, VehicleStateCause.StopStepOutOfRange, $"{what} 停稳步越界");   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口；维护车不降级
        Raise(AlarmLevel.Critical, AlarmKind.OutOfRange, v.RmsId,
              $"车{v.RmsId} {what} 上报停稳步 {st}，不在 {r.RouteId} 的已确认~已许可范围内；不钳位，转故障，占用保持，需人工处理");
    }

    /// <summary>
    /// yzc: 编排层 #14a：转收尾中——不再签发新增许可，删掉已许可步之后的软预约，占用（水位 / 车尾 / 残余 / 冻结格）全部保持，
    /// yzc: 只等有效停稳证据（之后的进度事件）或人工登记位置才结束。已是收尾中则只审计 + 告警（意图与计时不变）。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：经唯一入口 ChangeRouteState（显式状态 Closing + 收尾意图）。收尾意图 = RouteStateRules.TerminalOnStop：
    /// yzc: 取消中 → 已取消；否则按结束类进度的原话（失败 / 拒绝 / 已取消），越界 / 停稳步越界 / 下发超时（evt 为空）→ 失败。
    /// yzc: 副作用（停止签发、删已许可步之后的软预约、计时起点、停止同号重发、同步落库）都在入口里统一做
    /// </summary>
    private void EnterClosing(VehicleRuntime v, RouteStateCause cause, KernelTaskStatus? evt, string why) {
        var r = v.Route!;
        var cur = v.RouteState!;
        var intent = RouteStateRules.TerminalOnStop(cur.Intent, cur.CancelMode, evt ?? KernelTaskStatus.Failed);
        ChangeRouteState(v, RouteStatus.Closing, cause, why, intent);
        Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 路线 {r.RouteId} 收尾中（{why}；收尾意图 {v.RouteState?.Intent}）：占用保持在第 {v.ConfirmedStep}~{v.GrantedStep} 步，等停稳证据或人工登记位置");
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】失联（§8.3.3）：置不在线；可调度的车同时转定位中（回来必须先证明位置），
    /// yzc: 定位中 / 故障 / 维护只置标志、生命周期不变（修复：原实现把故障 / 维护车改成离线，上线后经自洽自动恢复 = 绕过人工）。占用冻结不缩小
    /// </summary>
    private void OnOffline(int rmsId) {
        if (!_vehicles.TryGetValue(rmsId, out var v)) return;
        if (!SetOnline(v, false, VehicleStateCause.WentOffline, "失联")) return;
        Raise(AlarmLevel.Warning, AlarmKind.VehicleOffline, rmsId,
              v.Life is VehicleLife.Fault or VehicleLife.Maintenance
                  ? $"车{rmsId} 失联：保持{v.State}（人工处置态不变），只置不在线标志，占用冻结不释放"
                  : $"车{rmsId} 失联：占用冻结在第 {v.ConfirmedStep}~{v.GrantedStep} 步，不释放");
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】重新上线（§8.3.3）：只置在线；定位中的车等第一条确认判自洽，故障 / 维护车仍等人工</summary>
    private void OnOnline(int rmsId) {
        if (!_vehicles.TryGetValue(rmsId, out var v)) return;
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.2 兼容口径：车型未声明会话号时只清排序基准的序号维（设备时间维保留），声明了会话号不清
        OnOnlineOrderBasis(v);
        if (!SetOnline(v, true, VehicleStateCause.CameOnline, "重新上线")) return;
        Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, rmsId,
              v.Life == VehicleLife.Locating ? $"车{rmsId} 重新上线，等待位置确认" : $"车{rmsId} 重新上线，保持{v.State}，等人工处置");
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】设备故障事件：经 EnterFault 转故障；维护车不降级（只告警）</summary>
    private void OnFaulted(VehicleFaulted e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        if (EnterFault(v, VehicleStateCause.DeviceFault, $"设备故障 {e.Code}"))
            Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, e.RmsId, $"车{e.RmsId} 设备故障 {e.Code}：{e.Message}");
    }
    // yzc: 【章节8.1-Shk-资源类型】原 ReleaseLanes（只管巷道）移到 SiteRuntime.Resources.cs 的 ReconcileLeases：按类别的统一释放规则
}
