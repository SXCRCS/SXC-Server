using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 执行跟踪（上行事件的领域处理）：
/// ① 位置事件（【章节6.3-Shk-位置事件】E-9，§6.2 / §6.3）：过滤（排序 F0/F1）→ 定位 Locate → 按车辆状态应用（推进确认步 / 残余 / 越界 / 定位中自洽判定）；
/// ② 任务进度（§8.4、§10，E-11）：接受 / 执行 / 完成 / 失败 / 拒绝 / 取消、停稳证据（含被覆盖旧路线的停稳步）、收尾中与收尾滞留扫描；
/// ③ 执行期占用收回出口与审计（【章节8.4-Shk-执行期占用】）：残余占用合法化、换路线后记下被替换旧路线；
/// ④ 在线性事件（离线 / 上线 / 设备故障）、下发证据对账（待发命令状态 SetCommandStatus / OnDispatchEvidence）、单车顺延量 UpdateDelay。
/// 原 Events / Occupancy / Position 三个 partial 互相调用（强连通），合成一个服务；
/// 只在循环线程上调用，只依赖车辆状态机、路线状态机、段许可、请求记账、资源租约、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 10 步）自 SiteRuntime.Events / Occupancy / Position（及主文件 SetCommandStatus / OnDispatchEvidence、
/// Liveness.UpdateDelay）抽出，方法体原样搬移，逻辑不变。
/// </summary>
internal sealed class ExecutionTracker
{
    private readonly KernelConfig _cfg;
    private readonly IVehicleCommandPort _cmd;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ReservationTable _table;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;
    private readonly VehicleFlags _flags;
    private readonly LeaseService _leases;
    private readonly PermitService _permits;
    private readonly RequestTracker _requests;
    private readonly RouteLifecycle _routes;
    private readonly VehicleLifecycle _life;

    public ExecutionTracker(RuntimeContext ctx, VehicleFlags flags, LeaseService leases, PermitService permits, RequestTracker requests, RouteLifecycle routes, VehicleLifecycle life)
    {
        _cfg = ctx.Cfg;
        _cmd = ctx.Cmd;
        _vehicles = ctx.Vehicles;
        _table = ctx.Table;
        _state = ctx.State;
        _ticks = ctx.Ticks;
        _io = ctx.Io;
        _journal = ctx.Journal;
        _flags = flags;
        _leases = leases;
        _permits = permits;
        _requests = requests;
        _routes = routes;
        _life = life;
    }

    /// <summary>yzc: Confirmed 推进水位：唯一能缩小执行期占用的操作（方案 §8.4）</summary>
    public async Task AdvanceAsync(VehicleRuntime v, int step) {
        var r = v.Route!;
        v.ConfirmedStep = step;
        v.LastConfirmed = r.Poses[step];
        v.ConfirmedAtTick = _ticks.Now;
        v.LastGrantTick = Math.Max(v.LastGrantTick, _ticks.Now);
        _requests.UpdateProgressOnConfirm(v, r.Poses[step].CellIdx);                    // yzc: 避让规格 §16.2：只有原目标静态距离创新低才重置预算（任意推进不再清零）
        UpdateDelay(v, _ticks.Now);                                                    // yzc: 编排层 #23：确认后立即刷新顺延量，随后的重评估 / 规划按实际进度投影
        // yzc: 编排层 #25：牺牲车新路线的有效确认水位从第 0 步前推（跳步也算）→ 解除环内可见性豁免；旧残余推进走 AdvanceResidual，不算
        if (v.YieldExempt is { } ye && ye.RouteId == r.RouteId && step >= 1) v.YieldExempt = null;
        _state.ChangeVersion++;                                                       // yzc: 占用缩小，排队请求可以重试
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：本路线的位置确认是执行证据——已规划 / 已下发 → 执行中（经唯一入口；收尾中不变）
        if (v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched)
            await _routes.ChangeRouteStateAsync(v, RouteStatus.Executing, RouteStateCause.ExecutionEvidence, $"位置确认第 {step} 步").ConfigureAwait(false);
        v.DispatchUnconfirmed = false;                                         // yzc: 段许可更新 §8.9 开发规格：新路线的位置确认 = 车已收到路线
        await OnDispatchEvidenceAsync(v, r.RouteId).ConfigureAwait(false);                                       // yzc: 避让规格 §16.5：新路线的位置确认也是接收证据，下发结果未知就此对账
        // yzc: UpdateKUn D-1 车尾格随确认更新（B：停在段尾不算）。
        // yzc: 编排层 #14b：末步的位置确认不是停稳证据（本车型不报运动状态），按"仍在行进"算车尾、不清尾；清尾只在完成判据成立时由 EndRoute 做
        v.UpdateTailCells(r, step, step < v.GrantedStep || step == r.LastStep, _cfg.TailCells);
        // yzc: 新 Route 已经走出第 0 步，说明旧 Route 的残余段一定走完了
        if (v.Residual != null && step >= 1) { _table.RemoveRoute(v.Residual.Route.RouteId); v.Residual = null; }
        await _io.SaveProgressAsync(v, sync: false).ConfigureAwait(false);   // yzc: 编排层 #16：步号 / 车尾 / 残余清除同一组写；只缩小占用，可异步（带版本，旧写不会覆盖新写）
        _leases.ReconcileLeases(v);
        // yzc: 编排层 #14b：走到末步不再直接结束路线（要等 Completed，见 TryFinishCompleted）；
        // yzc: 编排层 #14a：收尾中的路线 C=G 也不再推断"整车停稳"而结束，只认停稳证据
    }

    /// <summary>
    /// yzc: 编排层 #14b/#14c：严格完成判据（合取）——收到本路线的 Completed、有效确认水位 c* = G = 末步、无残余、无附加冻结格。
    /// yzc: Completed 先到时只记"待终点确认"（CompletedReported），之后每次位置确认 / 残余走完都重查；有附加冻结格时不采信，只认人工登记。
    /// yzc: 成立即以末步位姿结束路线（Completed 本身就是停稳证据，可清车尾）。返回是否结束
    /// </summary>
    public async Task<bool> TryFinishCompletedAsync(VehicleRuntime v) {
        if (!v.CompletedReported || v.Route is not { } r) return false;
        // yzc: 【章节8.4-Shk-执行期占用】S1：完成判据的"走到末步"改用有效确认步 c*（路线以原地步收尾时 c 永远到不了末步，Completed 永远不被采信）
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：完成进度视同"已完成步 = 末步"——c* = 末步，或末步通过已完成步校验（第 c 步到末步全部同格，占格可含别的格）都算走到
        if (!v.ReachedStep(r.LastStep) || v.GrantedStep != r.LastStep || v.Residual != null || v.ExtraCells.Count > 0) return false;
        // yzc: 【章节8.3-Shk-车辆状态机】E-10 R4：不再按车辆状态排除——§8.4 收回规则③：冻结车（故障 / 维护 / 定位中 / 离线）照常按证据结束路线、车辆状态不变
        // yzc: （故障仍是故障，等人工）。冻结车的位置事件不推进水位，只有冻结前已走到末步的车会命中——正是"完成滞留超时转故障后才补到 Completed"那一类
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：经进终态的唯一入口（收尾中 / 取消中的路线设备报完成同样按完成收口：设备事实优先，审计标"取消未生效"）
        bool done = await _routes.FinishRouteAsync(v, r.Poses[r.LastStep], RouteStatus.Completed, RouteStateCause.DeviceCompleted,
                           "完成判据成立（c* = G = 末步、无残余、无附加冻结格）", stopStep: r.LastStep).ConfigureAwait(false);
        if (done) _journal.ClearVehicle(v);   // 正常走完一条路线：途中的重规划、等待类告警到此复位
        return done;
    }

    /// <summary>yzc: 推进旧 Route 的残余占用；走到旧许可末端（= 新 Route 第 0 步）时残余清除</summary>
    public async Task AdvanceResidualAsync(VehicleRuntime v, int step, Pose pose) {
        var res = v.Residual!;
        res.Confirmed = step;
        v.LastConfirmed = pose; v.ConfirmedAtTick = _ticks.Now;
        _requests.UpdateProgressOnConfirm(v, pose.CellIdx);   // yzc: 避让规格 §16.2：残余段上的确认位置同样参与进展判定
        _state.ChangeVersion++;   // yzc: 残余占用缩小
        bool resDone = v.EffectiveResidualStep() >= res.Granted;   // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：残余走完按 rc* == rg（残余以原地步收尾时 rc 推不到 rg）
        if (resDone) { _table.RemoveRoute(res.Route.RouteId); v.Residual = null; }
        v.UpdateTailCells(res.Route, step, !resDone, _cfg.TailCells);           // yzc: UpdateKUn D-1 残余推进也更新车尾格
        await _io.SaveProgressAsync(v, sync: false).ConfigureAwait(false);   // yzc: v0.7A / 编排层 #16：残余推进 / 清除与车尾同一组写，只缩小占用，可异步（带版本）
        _leases.ReconcileLeases(v);
    }

    /// <summary>
    /// yzc: 越界（判据⑦）：车上报了已许可范围之外的位置 = 硬件失控信号。车转故障，占用冻结为"原范围 ∪ 上报格"，
    /// yzc: 软预约删除（不留幽灵占用），CRITICAL 告警等人工（方案 §6.2，修复对照评审 D10）。
    /// </summary>
    public async Task MarkOutOfRangeAsync(VehicleRuntime v, int cell) {
        var r = v.Route!;
        v.ExtraCells.Add(cell);
        // yzc: 【章节8.4-Shk-执行期占用】S4：内存已加格（更保守）；落库失败不抛出，进 PersistFault 对账（对账会补写附加冻结格）
        await _flags.TryPersistSyncAsync(v, () => _io.SaveExtraCellsAsync(v, sync: true), "附加冻结格").ConfigureAwait(false);   // yzc: v0.7A：越界上报格扩大占用，同步落库再转故障
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：路线经唯一入口转收尾中（原来只改状态值，不删已许可步之后的软预约、不落库、不停重发）
        await EnterClosingAsync(v, RouteStateCause.OutOfRange, null, $"越界上报 Cell{cell}").ConfigureAwait(false);
        // yzc: 【章节8.3-Shk-车辆状态机】经唯一迁移入口转故障：出待重评估清单、删除该车全部软预约（含残余旧路线，原来只删当前路线）、落库、审计
        await _life.EnterFaultAsync(v, VehicleStateCause.OutOfRange, $"越界上报 Cell{cell}").ConfigureAwait(false);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.OutOfRange, v.RmsId,
            $"越界：车{v.RmsId} 上报 Cell{cell}，不在已许可范围（第 {v.ConfirmedStep}~{v.GrantedStep} 步）内，原范围与上报格均已封锁，需人工处理");
    }

    /// <summary>
    /// yzc: 任务进度（方案 §10 补充表）。编排层 #14a/#14b/#14c：只按有效停稳证据收回占用，完成按严格判据结束；
    /// yzc: 旧残余路线的结束类进度单独处理（OnResidualStopped）。
    /// </summary>
    public async Task OnTaskProgressAsync(VehicleTaskProgress e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5：进度带已完成步的，先按 (c, g] + 同格校验推进当前路线 / 残余的水位（不过即不采信、告警、审计），再按状态走原流程
        await ApplyCompletedStepAsync(v, e).ConfigureAwait(false);
        // yzc: 【章节8.4-Shk-执行期占用】S3（E-7 定稿）：冻结车（故障 / 维护 / 定位中 / 离线）的结束类进度按与作业中的车**同一套**收回规则判定——
        // yzc: §8.4 收回规则②③写明"故障 / 维护 / 离线 / 定位中保持原状态"而路线照常结束：停稳步是设备对自身位置的唯一证据，车辆状态不是占用来源；
        // yzc: 附加冻结格（越界 / 不自洽）仍一律不采信（OnRouteStopped / OnResidualStopped 第一关）。合法化后车辆状态不变、不续原作业（LegalizeStop 只对空闲车重排队）。
        // yzc: 曾试行"冻结车一律不采信"，与收回规则③冲突，且让停滞转故障的车停稳后路线卡在收尾（P1-10 / S-2 回退），已撤回

        if (v.Residual != null && e.RouteId == v.Residual.Route.RouteId) {
            if (e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled) {
                await OnResidualStoppedAsync(v, e).ConfigureAwait(false);
                await _permits.ReevaluateAsync().ConfigureAwait(false);
            } else if (e.Status == KernelTaskStatus.Completed) {
                // yzc: 【章节8.4-Shk-执行期占用】S6：残余旧路线报完成：设备已改走新路线，丢弃但留审计与告警（原来静默 return）
                AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, OccSnapshot(v), false, "残余旧路线报完成：设备已改走新路线，不改变占用");
                _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 残余旧路线 {e.RouteId} 报完成：设备已改走新路线，不改变占用，丢弃");
            }
            return;
        }
        if (v.Route == null || v.Route.RouteId != e.RouteId) {
            // yzc: 【章节8.4-Shk-执行期占用】已被替换的旧路线送来的停稳步不再静默丢弃：残余已走完 / 替换时没有残余时，
            // yzc: 停稳步承诺同样作废了已收下的新路线，要按 §8.4 判断是否合法化为停步（OnSupersededStopped）
            if (e.StopStep is int && e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled
                && v.SupersededRoutes.FindIndex(x => x.RouteId == e.RouteId) is int si and >= 0) {
                await OnSupersededStoppedAsync(v, e, v.SupersededRoutes[si].GrantedAtReplace).ConfigureAwait(false);
                await _permits.ReevaluateAsync().ConfigureAwait(false);
            } else if (e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled or KernelTaskStatus.Completed) {
                // yzc: 【章节8.4-Shk-执行期占用】S6：非当前、非残余路线且不满足旧路线停稳步条件的结束类进度：丢弃但记 Stale 审计 + Info 告警（原来静默 return，现场排查看不到证据链）
                AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, OccSnapshot(v), false, $"已结束路线 {e.RouteId} 的 {e.Status} 已丢弃（不是当前路线 / 残余，也不满足旧路线停稳步条件）");
                _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 已结束路线 {e.RouteId} 的 {e.Status} 已丢弃");
            }
            return;
        }
        switch (e.Status) {
            // yzc: 段许可更新 §8.9 开发规格 Defer 条件 2：Accepted / Executing 即"车已确认收到路线"，解除下发未确认；
            // yzc: 不在这里调 Reevaluate（可能正处在 PlanAndDispatch 的下发调用里重入），待重评估的车下一拍兜底重算
            // yzc: 避让规格 §16.5：Accepted / Executing 是本路线的接收证据——命令记为已接受，"下发结果未知"冻结就此对账解除（确认新路线有效）
            case KernelTaskStatus.Accepted: v.DispatchUnconfirmed = false; await OnDispatchEvidenceAsync(v, e.RouteId).ConfigureAwait(false); break;
            case KernelTaskStatus.Executing:
                v.DispatchUnconfirmed = false; await OnDispatchEvidenceAsync(v, e.RouteId).ConfigureAwait(false);
                // yzc: 【章节10-Shk-指令与任务状态机】E-11：经唯一入口；收尾中 / 终态后迟到的执行中不改状态（不复活）
                if (v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched)
                    await _routes.ChangeRouteStateAsync(v, RouteStatus.Executing, RouteStateCause.ExecutionEvidence, "适配层上报执行中").ConfigureAwait(false);
                break;
            case KernelTaskStatus.Completed:
                // yzc: 编排层 #14c：先记账，判据不满足就等之后的确认重查（不丢）；重复的 Completed 只是重复记账
                v.CompletedReported = true;
                if (!await TryFinishCompletedAsync(v).ConfigureAwait(false))
                    _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId,
                          $"车{v.RmsId} 路线 {e.RouteId} 的 Completed 先到（已确认第 {v.ConfirmedStep} 步 / 已许可第 {v.GrantedStep} 步 / 末步 {v.Route.LastStep}"
                          + $"{(v.Residual != null ? " / 残余未走完" : "")}{(v.ExtraCells.Count > 0 ? " / 有附加冻结格" : "")}），记为待终点确认");
                break;
            case KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled:
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 路线 {e.RouteId} {e.Status}{(e.Reason != null ? "：" + e.Reason : "")}");
                await OnRouteStoppedAsync(v, e).ConfigureAwait(false);
                await _permits.ReevaluateAsync().ConfigureAwait(false);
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
    public async Task OnRouteStoppedAsync(VehicleRuntime v, VehicleTaskProgress e) {
        var r = v.Route!;
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：原因按进度原话分型；终态 / 收尾意图按 RouteStateRules.TerminalOnStop（取消中 → 已取消；已在收尾 → 沿用意图；否则失败 / 拒绝 / 已取消）。
        // yzc: 原来拒绝记成失败、取消中的失败记成失败、收尾意图丢失
        var cause = RouteStateRules.CauseOf(e.Status);
        var status = RouteStateRules.TerminalOnStop(v.RouteState?.Intent, v.RouteState?.CancelMode, e.Status);
        var before = OccSnapshot(v);   // yzc: 【章节8.4-Shk-执行期占用】每个分支都记一条停稳证据审计（处理前后占用）
        if (v.ExtraCells.Count > 0) {
            await EnterClosingAsync(v, cause, e.Status, $"{e.Status}：有附加冻结格，停稳步不采信，只认人工登记位置").ConfigureAwait(false);
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "有附加冻结格");
            return;
        }
        if (e.StopStep is int st) {
            if (st < v.ConfirmedStep || st > v.GrantedStep) {
                await StopStepOutOfRangeAsync(v, r, st, $"{e.Status}").ConfigureAwait(false);
                AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} 不在 [{v.ConfirmedStep},{v.GrantedStep}]");
                return;
            }
            if (v.Residual != null) {
                await EnterClosingAsync(v, cause, e.Status, $"{e.Status} 停稳步 {st}：旧路线残余还没走完，当前路线的停稳步不采信").ConfigureAwait(false);
                AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "旧路线残余还没走完（按新路线步号收回会丢掉残余）");
                return;
            }
            await _routes.FinishRouteAsync(v, r.Poses[st], status, cause, $"{e.Status} 停稳步 {st}{(e.Reason != null ? "：" + e.Reason : "")}", stopStep: st).ConfigureAwait(false);
            AuditStop(v, e, r.Poses[st].CellIdx, StopEvidenceOutcome.Legalized, r.RouteId, before, false, "当前路线停稳步，c = g = 停稳步");
            return;
        }
        // yzc: 【章节10-Shk-指令与任务状态机】从未执行即被拒绝（C=G=0、无残余、没进执行中）→ 车没动过，以第 0 步结束为"拒绝"（取消中则已取消），不清车尾
        if (e.Status == KernelTaskStatus.Rejected && v.ConfirmedStep == 0 && v.GrantedStep == 0 && v.Residual == null
            && v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched) {
            await _routes.FinishRouteAsync(v, r.Poses[0], status, cause, $"从未执行即被拒绝{(e.Reason != null ? "：" + e.Reason : "")}", stopEvidence: false).ConfigureAwait(false);
            return;
        }
        await EnterClosingAsync(v, cause, e.Status, $"{e.Status} 未带停稳步").ConfigureAwait(false);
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
    public async Task OnResidualStoppedAsync(VehicleRuntime v, VehicleTaskProgress e) {
        var res = v.Residual!;
        var before = OccSnapshot(v);
        _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 旧路线（残余）{e.RouteId} {e.Status}{(e.Reason != null ? "：" + e.Reason : "")}");
        if (v.ExtraCells.Count > 0) {
            await EnterClosingAsync(v, RouteStateRules.CauseOf(e.Status), e.Status, $"残余路线 {e.Status}：有附加冻结格，停稳步不采信").ConfigureAwait(false);
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "有附加冻结格");
            return;
        }
        if (e.StopStep is not int st) {
            await EnterClosingAsync(v, RouteStateRules.CauseOf(e.Status), e.Status, $"残余路线 {e.Status} 未带停稳步").ConfigureAwait(false);
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, "残余路线未带停稳步：占用不缩，转收尾中");
            return;
        }
        if (st < res.Confirmed || st > res.Granted) {
            await StopStepOutOfRangeAsync(v, res.Route, st, $"残余路线 {e.Status}").ConfigureAwait(false);
            AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} 不在残余 [{res.Confirmed},{res.Granted}]");
            return;
        }
        await LegalizeStopAsync(v, e, res.Route.Poses[st],
                     st == res.Granted ? "停在残余末端，但停稳步承诺已作废新路线" : $"走不到多许可点（残余已许可到第 {res.Granted} 步）").ConfigureAwait(false);
    }

    /// <summary>yzc: 编排层 #14a：停稳步越界——不钳位，车转故障，路线不结束，占用不缩小，Critical 告警等人工</summary>
    public async Task StopStepOutOfRangeAsync(VehicleRuntime v, Route r, int st, string what) {
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：当前路线经唯一入口转收尾中（原来只改状态值）
        if (v.Route != null) await EnterClosingAsync(v, RouteStateCause.StopStepOutOfRange, null, $"{what} 停稳步 {st} 越界").ConfigureAwait(false);
        // yzc: 【章节8.3-Shk-车辆状态机】软预约随转故障由迁移入口统一删除（冻结 ⇒ 无窗口）；已冻结的车本来就没有窗口
        await _life.EnterFaultAsync(v, VehicleStateCause.StopStepOutOfRange, $"{what} 停稳步越界").ConfigureAwait(false);   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口；维护车不降级
        _journal.Raise(AlarmLevel.Critical, AlarmKind.OutOfRange, v.RmsId,
              $"车{v.RmsId} {what} 上报停稳步 {st}，不在 {r.RouteId} 的已确认~已许可范围内；不钳位，转故障，占用保持，需人工处理");
    }

    /// <summary>
    /// yzc: 编排层 #14a：转收尾中——不再签发新增许可，删掉已许可步之后的软预约，占用（水位 / 车尾 / 残余 / 冻结格）全部保持，
    /// yzc: 只等有效停稳证据（之后的进度事件）或人工登记位置才结束。已是收尾中则只审计 + 告警（意图与计时不变）。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：经唯一入口 ChangeRouteState（显式状态 Closing + 收尾意图）。收尾意图 = RouteStateRules.TerminalOnStop：
    /// yzc: 取消中 → 已取消；否则按结束类进度的原话（失败 / 拒绝 / 已取消），越界 / 停稳步越界 / 下发超时（evt 为空）→ 失败。
    /// yzc: 副作用（停止签发、删已许可步之后的软预约、计时起点、停止同号重发、同步落库）都在入口里统一做
    /// </summary>
    public async Task EnterClosingAsync(VehicleRuntime v, RouteStateCause cause, KernelTaskStatus? evt, string why) {
        var r = v.Route!;
        var cur = v.RouteState!;
        var intent = RouteStateRules.TerminalOnStop(cur.Intent, cur.CancelMode, evt ?? KernelTaskStatus.Failed);
        await _routes.ChangeRouteStateAsync(v, RouteStatus.Closing, cause, why, intent).ConfigureAwait(false);
        _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 路线 {r.RouteId} 收尾中（{why}；收尾意图 {v.RouteState?.Intent}）：占用保持在第 {v.ConfirmedStep}~{v.GrantedStep} 步，等停稳证据或人工登记位置");
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】失联（§8.3.3）：置不在线；可调度的车同时转定位中（回来必须先证明位置），
    /// yzc: 定位中 / 故障 / 维护只置标志、生命周期不变（修复：原实现把故障 / 维护车改成离线，上线后经自洽自动恢复 = 绕过人工）。占用冻结不缩小
    /// </summary>
    public async Task OnOfflineAsync(int rmsId) {
        if (!_vehicles.TryGetValue(rmsId, out var v)) return;
        if (!await _life.SetOnlineAsync(v, false, VehicleStateCause.WentOffline, "失联").ConfigureAwait(false)) return;
        _journal.Raise(AlarmLevel.Warning, AlarmKind.VehicleOffline, rmsId,
              v.Life is VehicleLife.Fault or VehicleLife.Maintenance
                  ? $"车{rmsId} 失联：保持{v.State}（人工处置态不变），只置不在线标志，占用冻结不释放"
                  : $"车{rmsId} 失联：占用冻结在第 {v.ConfirmedStep}~{v.GrantedStep} 步，不释放");
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】重新上线（§8.3.3）：只置在线；定位中的车等第一条确认判自洽，故障 / 维护车仍等人工</summary>
    public async Task OnOnlineAsync(int rmsId) {
        if (!_vehicles.TryGetValue(rmsId, out var v)) return;
        // yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.2 兼容口径：车型未声明会话号时只清排序基准的序号维（设备时间维保留），声明了会话号不清
        OnOnlineOrderBasis(v);
        if (!await _life.SetOnlineAsync(v, true, VehicleStateCause.CameOnline, "重新上线").ConfigureAwait(false)) return;
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, rmsId,
              v.Life == VehicleLife.Locating ? $"车{rmsId} 重新上线，等待位置确认" : $"车{rmsId} 重新上线，保持{v.State}，等人工处置");
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】设备故障事件：经 EnterFault 转故障（Critical 告警）；维护车不降级（EnterFault 内已报 ManualAction 告警）；
    /// 已在故障态的车再报新的设备故障：状态不变，但每条都记一条 Warning 告警（vehicle_alarm + T_SYS_LOG），保证后续故障（如 SendUnknown 之后的 StopUnknown）不丢。
    /// 同一故障不会重复刷：执行器侧只在故障码组合变化时才上报
    /// </summary>
    public async Task OnFaultedAsync(VehicleFaulted e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        var code = KernelAlarmCodes.VehicleFault(e.Code);
        var args = new Dictionary<string, object?> { ["faultCode"] = e.Code, ["detail"] = e.Message };
        bool wasFault = v.Life == VehicleLife.Fault;
        if (e.Code == "Manual") v.SwitchedManual = true;
        if (await _life.EnterFaultAsync(v, VehicleStateCause.DeviceFault, $"设备故障 {e.Code}").ConfigureAwait(false))
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, e.RmsId, $"车{e.RmsId} 设备故障 {e.Code}：{e.Message}", code, args);
        else if (wasFault) {
            args["stateUnchanged"] = true;
            _journal.Raise(AlarmLevel.Warning, AlarmKind.VehicleStalled, e.RmsId, $"车{e.RmsId} 已处于故障，又报设备故障 {e.Code}：{e.Message}（状态不变，等人工处置）", code, args);
        }
    }

    // yzc: 【章节8.4-Shk-执行期占用】每车最多记住几条已被替换的旧路线（够覆盖"残余 + 第 0 步再覆盖"的嵌套）
    private const int SupersededKeep = 4;

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】执行期占用的有序快照（审计用）</summary>
    public static IReadOnlyList<int> OccSnapshot(VehicleRuntime v) => v.OccupiedCells().OrderBy(c => c).ToList();

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】记一条停稳证据处理结果</summary>
    public void AuditStop(VehicleRuntime v, VehicleTaskProgress e, int? stopCell, StopEvidenceOutcome outcome, string? endedRouteId,
                           IReadOnlyList<int> before, bool requeued, string detail) =>
        _journal.Audit((seq, tick, utc) => new StopEvidenceHandled(seq, tick, utc, v.RmsId, e.RouteId, e.Status, e.StopStep, stopCell, outcome,
                                                          endedRouteId, before, OccSnapshot(v), requeued, detail));

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】换路线写组成功后：记下被替换的旧路线（供迟到的旧路线停稳步识别），发 RouteReplaced（策略规格 A1）。
    /// yzc: oldC / oldG = 替换瞬间旧路线水位；残余是否保留看当前残余是否就是这条旧路线
    /// </summary>
    public void OnRouteReplacedCommitted(VehicleRuntime v, Route oldRoute, int oldC, int oldG, Route newRoute, string label) {
        v.SupersededRoutes.RemoveAll(x => x.RouteId == oldRoute.RouteId);
        v.SupersededRoutes.Add((oldRoute.RouteId, oldG));
        if (v.SupersededRoutes.Count > SupersededKeep) v.SupersededRoutes.RemoveAt(0);
        bool residualKept = v.Residual?.Route.RouteId == oldRoute.RouteId;
        int oldGoal = oldRoute.Poses[oldRoute.LastStep].CellIdx, newGoal = newRoute.Poses[newRoute.LastStep].CellIdx;
        int oldEta = VehicleRuntime.PlannedArrival(oldRoute, oldRoute.LastStep), newEta = VehicleRuntime.PlannedArrival(newRoute, newRoute.LastStep);
        bool etaInvalidated = oldGoal != newGoal || oldEta != newEta;
        string? rid = newRoute.Job?.RequestId ?? oldRoute.Job?.RequestId;
        _journal.Audit((seq, tick, utc) => new RouteReplaced(seq, tick, utc, v.RmsId, rid, oldRoute.RouteId, newRoute.RouteId, newRoute.CommitVersion,
                                                    etaInvalidated, newRoute.Purpose, oldC, oldG, residualKept, label));
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 换路线 {oldRoute.RouteId} → {newRoute.RouteId}（请求 {rid ?? "-"}，提交版本 {newRoute.CommitVersion}，旧水位 {oldC}~{oldG}" +
              $"{(residualKept ? $"，旧路线第 {oldC}~{oldG} 步转残余占用" : "")}）");
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】采信一条停稳证据并收缩占用（§8.4 收回规则②、§10 L1949"采信残余旧路线的停稳步 → 失败，直接结束，不经收尾"）：
    /// yzc: 车停在 stopPose——清残余、以停稳位姿结束当前路线（清车尾、删软预约、释放方向锁），向适配层补发取消（停稳步承诺已作废它，取消只防万一），
    /// yzc: 再从停稳位姿重新排队到原终点（临时退让有续程槽的由续程接续；人工取消中的不续）。调用方已核实证据有效
    /// </summary>
    public async Task LegalizeStopAsync(VehicleRuntime v, VehicleTaskProgress e, Pose stopPose, string why) {
        var before = OccSnapshot(v);
        var cur = v.Route!;
        bool cancelJob = v.CancelRequested;   // yzc: 人工取消中 → 作业已取消，不再续原终点
        int goal = cur.Poses[cur.LastStep].CellIdx;
        var curJob = cur.Job;
        bool wasClosing = v.IsClosing || v.CancelRequested;
        if (v.Residual != null) { _table.RemoveRoute(v.Residual.Route.RouteId); v.Residual = null; }
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：经进终态的唯一入口——当前路线直接结束（不经收尾），终态 = 取消中则已取消、否则失败（原来写死失败，人工取消的作业显示为失败）；
        // yzc: 重新排队在结束写组之后、审计之前做，审计带 Requeued（作业存储据此判"指令失败、作业仍在执行"）
        bool requeue = false;
        await _routes.FinishRouteAsync(v, stopPose, RouteStateRules.TerminalOnSupersededStop(v.RouteState?.CancelMode), RouteStateCause.SupersededStop,
                    $"{e.RouteId} 第 {e.StopStep} 步停稳证据合法化：{why}", stopStep: e.StopStep, afterEnd: async () => {
            requeue = !cancelJob && curJob != null && v.Continuation == null && v.State == VehicleState.Idle && v.LastConfirmed.CellIdx != goal;
            if (requeue)
                await _requests.SetPendingAsync(v, _requests.NewPending(goal, curJob!, RouteFailReason.None, cur.Purpose)).ConfigureAwait(false);   // yzc: 沿用原作业的完整定序键与路线用途重试（编排层 #7、避让规格 §16.4）
            return requeue;
        }).ConfigureAwait(false);
        // yzc: 先改完内存再通知适配层取消（同线程重入回来的旧事件按路线号已对不上，会被丢弃）
        if (!wasClosing) {
            await _io.TryDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, CancelMode.Immediate, ct), "取消路线", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} 取消路线 {cur.RouteId} 失败：{ex.Message}").ConfigureAwait(false);   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
        }
        AuditStop(v, e, stopPose.CellIdx, StopEvidenceOutcome.Legalized, cur.RouteId, before, requeue, why);
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 停稳证据合法化：{e.RouteId} 第 {e.StopStep} 步（Cell{stopPose.CellIdx}）定为停步，占用 {before.Count} → {v.OccupiedCells().Count} 格，" +
              $"当前路线 {cur.RouteId} 直接结束{(requeue ? $"，从停稳位置重新排队到 Cell{goal}" : "")}（{why}）");
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】已被替换、且残余已走完（或替换时 G=C 根本没有残余）的旧路线送来停稳步。原实现按"路线号对不上"静默丢弃——
    /// yzc: 但停稳步承诺覆盖该车全部后续命令，新路线在适配层已经作废，内核却还等它执行：没有任何出口，只能人工。按 §8.4 处理：
    /// yzc: ① 车已在新路线上确认前进（C ≥ 1）→ 迟到证据，丢弃并记审计；② 有附加冻结格 / 另一条残余未走完 → 不采信，转收尾中；
    /// yzc: ③ 停稳步 ≠ 替换瞬间的已许可步（新路线第 0 步）→ 与内核已确认的位置矛盾，不钳位，转故障；④ 否则车就停在新路线第 0 步：合法化为停步
    /// </summary>
    public async Task OnSupersededStoppedAsync(VehicleRuntime v, VehicleTaskProgress e, int grantedAtReplace) {
        var before = OccSnapshot(v);
        int st = e.StopStep!.Value;
        if (v.Route is not { } cur) {
            AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, before, false, "车已无活跃路线，旧路线停稳步不再改变占用");
            _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 已替换路线 {e.RouteId} 的停稳步 {st} 迟到（车已无活跃路线），丢弃");
            return;
        }
        if (v.ConfirmedStep >= 1) {
            AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, before, false, $"车已在新路线 {cur.RouteId} 上确认到第 {v.ConfirmedStep} 步");
            _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 已替换路线 {e.RouteId} 的停稳步 {st} 迟到（新路线已确认前进），丢弃");
            return;
        }
        _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 已替换路线 {e.RouteId} {e.Status}（停稳步 {st}）：停稳步承诺作废了已收下的新路线 {cur.RouteId}");
        if (v.ExtraCells.Count > 0 || v.Residual != null) {
            string why = v.ExtraCells.Count > 0 ? "有附加冻结格，停稳步不采信" : "另一条旧路线残余还没走完，停稳步不采信";
            await EnterClosingAsync(v, RouteStateRules.CauseOf(e.Status), e.Status, $"已替换路线 {e.RouteId} {e.Status}：{why}").ConfigureAwait(false);
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, why);
            return;
        }
        if (st != grantedAtReplace) {
            await StopStepOutOfRangeAsync(v, cur, st, $"已替换路线 {e.RouteId} {e.Status}（替换时已许可到第 {grantedAtReplace} 步，残余已确认走完）").ConfigureAwait(false);
            AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} ≠ 替换时已许可步 {grantedAtReplace}");
            return;
        }
        await LegalizeStopAsync(v, e, cur.Poses[0], "旧路线停稳在新路线第 0 步，新路线已在适配层作废").ConfigureAwait(false);
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】§9.4 收尾滞留：收尾中（路线已失败 / 拒绝 / 取消，无有效停稳证据）、手里已没有未走完的许可且一直不动——
    /// yzc: 超过 ClosingStallTicks → Warning 告警 + 向适配层发一次取消要停稳证据（做得到的设备据此回报停稳步，内核照常按收回规则②采信）；
    /// yzc: 再超 ClosingFaultTicks（附录 A #30）→ 转故障、占用冻结（原范围一格不缩）、Critical 告警转人工（人工登记位置是唯一出口）。
    /// yzc: 仍有未走完的许可 / 残余的，由停滞检测（DetectStalls）负责。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：扩为"等停稳证据滞留"——收尾中与**已请求取消**同一套计时与处置（原来取消发出后设备不回停稳步，
    /// yzc: 车停在许可末端永远占着、无告警）；取消中要证据时按原取消方式再发一次。待确认人工登记的车由登记超时（#39）处理，这里跳过
    /// </summary>
    public async Task ScanClosingAsync(int now) {
        foreach (var v in _vehicles.Values.Where(x => x.AwaitsStopEvidence && !x.IsFrozen && x.PendingRegistration == null).ToList()) {
            if (v.HasUnwalkedGrant || v.HasUnwalkedResidual) continue;   // yzc: 【章节8.4-Shk-执行期占用】S1：跳过条件改用 c* 口径（原用 c，许可末端是原地步时收尾滞留永远不计）
            int since = Math.Max(v.ClosingSinceTick, v.ConfirmedAtTick);
            var r = v.Route!;
            string what = v.IsClosing ? "收尾" : "取消";
            if (!v.ClosingEvidenceRequested && now - since > _cfg.ClosingStallTicks) {
                v.ClosingEvidenceRequested = true;
                _journal.Raise(AlarmLevel.Warning, AlarmKind.VehicleStalled, v.RmsId,
                      $"车{v.RmsId} {what}滞留：路线 {r.RouteId} {what}中已 {now - since} 拍没有停稳证据（阈值 {_cfg.ClosingStallTicks}），占用保持，要求适配层补报停稳步");
                _journal.Audit((seq, tick, utc) => new ClosingStalled(seq, tick, utc, v.RmsId, r.RouteId, since, OccSnapshot(v), false, $"{what}中：要求适配层补报停稳步"));
                await _io.TryDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, v.RouteState?.CancelMode ?? CancelMode.FinishCurrentSegment, ct), "取消路线", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} {what}要证据的取消调用失败：{ex.Message}").ConfigureAwait(false);   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
                continue;   // yzc: 取消调用里同线程重入的停稳证据可能已经结束了路线，下一拍再看
            }
            if (now - since <= _cfg.ClosingStallTicks + _cfg.ClosingFaultTicks) continue;
            await _life.EnterFaultAsync(v, VehicleStateCause.ClosingTimeout, $"{what}滞留超时").ConfigureAwait(false);   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口
            var occ = OccSnapshot(v);
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                  $"车{v.RmsId} {what}滞留超时：路线 {r.RouteId} {what} {now - since} 拍仍无停稳证据（阈值 {_cfg.ClosingStallTicks}+{_cfg.ClosingFaultTicks}），" +
                  $"转故障，占用冻结在 {occ.Count} 格不释放，需人工到现场确认后登记位置");
            _journal.Audit((seq, tick, utc) => new ClosingStalled(seq, tick, utc, v.RmsId, r.RouteId, since, occ, true, $"{what}中：转故障，待人工登记位置"));
        }
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】位置事件入口（§6.3.2 → §6.3.3 → §6.3.4）</summary>
    public async Task OnPositionAsync(VehiclePositionEvent e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        if (FilterPosition(v, e) is not PositionInput input) return;
        var r = Locate(v, e, input.ProvenNewer, _cfg.BackwardReportIsOutOfRange);
        if (await ApplyPositionAsync(v, input, r).ConfigureAwait(false) == ApplyOutcome.Changed) {
            await TryFinishCompletedAsync(v).ConfigureAwait(false);   // yzc: 编排层 #14c：Completed 先到的，确认 / 残余走完后重查完成判据
            await _permits.ReevaluateAsync().ConfigureAwait(false);            // yzc: 事件驱动放行（§8.7A）
        }
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】§6.3.2 过滤（与车辆状态无关）。返回 null = 不再往下看。
    /// yzc: F0 契约规范化：只采信车型声明过的排序字段，缺了声明的主维度 = 违约丢弃（每车每种原因告警一次，审计每条）；
    /// yzc: F1 统一排序：排序键 ≤ 基准 → 丢弃（计连续回退，达 #37 阈值 Critical 一次）；否则基准前进——对所有事件、任何车辆状态都执行；
    /// yzc:    序号证明更新而同会话设备时间更旧 → 按序号采信，记违约审计；
    /// yzc: F2 未确认 → 只进监控；F3 路线号既不是当前路线也不是残余所属旧路线 → 已结束路线，丢弃
    /// </summary>
    public PositionInput? FilterPosition(VehicleRuntime v, VehiclePositionEvent e) {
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
            _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"已结束路线 {e.RouteId} 的位置事件 Cell{e.Pose.CellIdx} 已丢弃");
            AuditPosition(v, input, PositionEventOutcome.EndedRoute, "路线号既不是当前路线也不是残余所属旧路线");
            return null;
        }
        return input;
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】F1 回退：丢弃并计连续回退；达到附录 A #37 阈值 Critical 一次（之后不再逐条 Info，避免刷屏）</summary>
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

    /// <summary>yzc: 【章节6.3-Shk-位置事件】适配层违约：每条都审计；同一车同一原因只告警一次（人工登记位置后重新计）</summary>
    public void ReportViolation(VehicleRuntime v, PositionInput input, PositionEventOutcome outcome, string why, string action) {
        AuditPosition(v, input, outcome, $"{why}；{action}");
        if (v.ViolationAlarmed.Add(why))
            _journal.Raise(AlarmLevel.Warning, AlarmKind.AdapterContractViolation, v.RmsId,
                  $"车{v.RmsId}（车型 {v.ModelId}）适配层违约：{why}（事件 Cell{input.E.Pose.CellIdx} {input.Key}）；{action}。同类违约此后只记审计");
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】位置事件审计（只记非常规结果，见 PositionEventOutcome）；Count = 该车同类累计</summary>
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

    /// <summary>yzc: 【章节6.3-Shk-位置事件】E-9 重启重建：排序基准随位置组恢复（旧数据为 null → 空基准，之后歧义按迟到）</summary>
    public static void RestoreOrderBasis(VehicleRuntime v, VehicleSnapshot sv) => v.OrderBasis = sv.OrderBasis ?? PositionOrderKey.Empty;

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】E-9 重新上线：车型未声明会话号（兼容口径）时只清序号维，防设备重启后序号归零被永久丢弃；
    /// yzc: 设备时间维保留——失联期间积压的旧事件仍能按设备时间证明更旧（原实现整个清零 S，旧事件被当成"已证明更新"）。
    /// yzc: 声明了会话号的车型不清（由会话号区分重启前后）。只改内存：下一次位置组写入带上
    /// </summary>
    public static void OnOnlineOrderBasis(VehicleRuntime v) {
        if (!v.Model.PositionReporting.HasSeqEpoch) v.OrderBasis = PositionOrdering.ClearSequence(v.OrderBasis);
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】§6.3.3 定位：在执行视图上查一次。纯函数，只读车辆记录。
    /// yzc: 执行视图：锚点格 A = 有残余 ? 旧路线第 rc 步格 : 有路线 ? 当前路线第 c 步格 : 最后确认格；无路线时原地集并上车尾格；
    /// yzc: 待走区 W = 旧路线 (rc, rg] 依次接当前路线 (c, g]；已走区 H = 旧路线 [0, rc) ∪ 当前路线 [0, c)；
    /// yzc: 路线号 = 旧路线时 W、H 只取旧路线部分。
    /// yzc: L1 原地 → L2 W 中第一次出现（歧义且不能证明更新 = 迟到）→ L3 H = 迟到（#34 可改越界）→ 否则窗外。
    /// yzc: E-9：新旧只用 provenNewer 一个量（F1 已丢弃能证明更旧的事件，原 L4"设备时间更旧 → 迟到"前移到 F1）
    /// </summary>
    public static LocateResult Locate(VehicleRuntime v, VehiclePositionEvent e, bool provenNewer, bool backwardIsOutOfRange) {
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
    public static int FindStep(Route r, int cell, int from, int to) {
        for (int s = Math.Max(0, from); s <= to && s < r.Poses.Count; s++)
            if (r.Poses[s].CellIdx == cell) return s;
        return -1;
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】§6.3.4 处置表（车辆状态 × 定位结果）。
    /// yzc: 不对称是有意的：作业中窗外 = 越界 → 故障；空闲 / 定位中窗外 = 不自洽 → 维护。两者都只扩大占用、不缩小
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
    /// yzc: 【章节6.3-Shk-位置事件】故障 / 维护（人工处置态）：位置只进监控，生命周期不变，等人工。
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.3.3 有效确认即证明在线：只清"不在线"标志。
    /// yzc: E-9：每条留审计；报到冻结占用之外的格时 Warning（同一格只告警一次）——人工处置期间车被推走 / 自行移动要有证据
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

    public async Task<ApplyOutcome> ApplyWorkingAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        var e = input.E;
        int cell = e.Pose.CellIdx;
        switch (r.Kind) {
            case LocateKind.InPlace:
                // yzc: 重复上报：不推进，也不刷新停滞计时（停滞看的是推进）。声明"停稳上报 = 整车就位"的车型，
                // yzc: Moving=否、c* = g、无残余 → 停稳确认，只清车尾格、不收回许可（§8.4）
                if (await TryStopConfirmAsync(v, e).ConfigureAwait(false)) return ApplyOutcome.Changed;
                return ApplyOutcome.Seen;
            case LocateKind.Advance:
                if (r.OnResidual) await AdvanceResidualAsync(v, r.Step, e.Pose).ConfigureAwait(false);
                else await AdvanceAsync(v, r.Step).ConfigureAwait(false);   // yzc: 落在当前路线段 = 残余已走完，Advance 内清残余
                return ApplyOutcome.Changed;
            case LocateKind.Stale:
                _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"位置事件 Cell{cell} 已丢弃：{r.Why}");
                AuditPosition(v, input, PositionEventOutcome.Stale, r.Why);
                return ApplyOutcome.Ignored;
            default:
                await MarkOutOfRangeAsync(v, cell).ConfigureAwait(false);
                AuditPosition(v, input, PositionEventOutcome.OutOfRange, $"作业中上报 Cell{cell}，不在 [{v.ConfirmedStep},{v.GrantedStep}] 与残余内{(r.Why != "" ? "：" + r.Why : "")}");
                return ApplyOutcome.Changed;
        }
    }

    public async Task<ApplyOutcome> ApplyIdleAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        int cell = input.E.Pose.CellIdx;
        switch (r.Kind) {
            case LocateKind.InPlace:
                v.ConfirmedAtTick = _ticks.Now;
                _leases.ReconcileLeases(v);
                return ApplyOutcome.Seen;
            case LocateKind.Stale:
                _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"空闲车位置事件 Cell{cell} 已丢弃：{r.Why}");
                AuditPosition(v, input, PositionEventOutcome.Stale, r.Why);
                return ApplyOutcome.Ignored;
            default:
                // yzc: 空闲车无路线却报了别的格：不搬占用（不改最后确认格），上报格冻结，转维护（修复：原实现把最后确认格改成上报格 = 悄悄放掉原位置占用）
                await MarkInconsistentAsync(v, cell, $"空闲车{v.RmsId} 无路线却上报 Cell{cell}（最后确认 Cell{v.LastConfirmed.CellIdx}）").ConfigureAwait(false);
                AuditPosition(v, input, PositionEventOutcome.Inconsistent, "空闲车上报原地集之外的格");
                return ApplyOutcome.Changed;
        }
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】定位中 / 离线：原地或推进 = 自洽；窗外 = 不自洽；迟到 = 无结论（不算隐式上线）</summary>
    public async Task<ApplyOutcome> ApplyLocatingAsync(VehicleRuntime v, PositionInput input, LocateResult r) {
        var e = input.E;
        int cell = e.Pose.CellIdx;
        if (r.Kind == LocateKind.Stale) {
            _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"定位中的位置事件 Cell{cell} 已丢弃，不作自洽结论：{r.Why}");
            AuditPosition(v, input, PositionEventOutcome.Stale, $"定位中：{r.Why}（不作自洽结论）");
            return ApplyOutcome.Ignored;
        }
        // yzc: 【章节8.3-Shk-车辆状态机】§8.3.3 有效确认 = 隐式上线（只改在线性）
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
        // yzc: 自洽：车已证明在水位范围内 → 清附加冻结格，转可调度（有活跃路线即作业中、否则空闲，由路线派生）
        await _life.ClearExtraCellsAsync(v).ConfigureAwait(false);
        bool onResidual = r.OnResidual || (r.Kind == LocateKind.InPlace && v.Residual != null);
        await _life.TransitAsync(v, VehicleLife.Schedulable, VehicleStateCause.SelfConsistent,
                v.Route == null ? "定位自洽，空闲" : onResidual ? "定位自洽（旧路线残余段），恢复作业" : "定位自洽，恢复作业").ConfigureAwait(false);
        if (v.Route == null) {
            v.ConfirmedAtTick = _ticks.Now;
            AuditPosition(v, input, PositionEventOutcome.SelfConsistent, "原地自洽，空闲");
            return ApplyOutcome.Changed;
        }
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} 位置自洽（Cell{cell}），自动恢复作业");
        if (r.Kind == LocateKind.Advance) {
            if (r.OnResidual) await AdvanceResidualAsync(v, r.Step, e.Pose).ConfigureAwait(false); else await AdvanceAsync(v, r.Step).ConfigureAwait(false);
        } else {
            v.ConfirmedAtTick = _ticks.Now; v.LastGrantTick = _ticks.Now;   // yzc: 恢复后停滞从此刻起算
        }
        AuditPosition(v, input, PositionEventOutcome.SelfConsistent,
                      r.Kind == LocateKind.Advance ? $"推进自洽（{(r.OnResidual ? "残余" : "当前路线")}第 {r.Step} 步）{(input.ProvenNewer ? "" : "，排序基准为空（不能证明更新）")}" : "原地自洽");
        // yzc: 【章节8.3-Shk-车辆状态机】解冻后的重规划（重启 / 掉线 / 人工恢复后这条路线已没有软预约）由迁移入口统一排队（§8.3.2 解冻）
        return ApplyOutcome.Changed;
    }

    /// <summary>
    /// 空闲证据（KernelConfig.AutoRecoverOnReconnect 打开时）：车已证明空闲停稳，内核却还卡在故障 / 收尾 / 重启待续 / 停滞 / 待人工等状态 →
    /// 走人工登记位置的同一条路径（校验格不在他车占用内、作废设备命令、结束旧路线、占用收成脚下一格），随后报位自洽即可派。
    /// 人工转的维护不动；落库待对账的先等对账；做作业连续出问题、恢复 IdleRecoverLimit 次都没走完一段 → 停止自动恢复，等人工
    /// </summary>
    public async Task OnIdleConfirmedAsync(VehicleIdleConfirmed e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        v.IdleAtTick = _ticks.Now;
        v.IdleCarrying = e.Carrying;
        v.IdleGoodsAbove = e.GoodsAbove;
        v.LastReportedCell = e.Cell;
        if (!_cfg.AutoRecoverOnReconnect || v.PendingRegistration != null || v.PersistFaulted || !NeedsIdleRecovery(v, e)) return;
        string state = v.Life is VehicleLife.Fault or VehicleLife.Maintenance ? $"{v.State}（{v.StateDetail}）"
            : v.AwaitsIdle ? "重启待续" : v.IsClosing ? "收尾中" : v.CancelPending ? "取消中" : v.IsStalled ? "停滞" : v.State.ToString();
        // 只是排队 / 续程等过了期限、车上带着货（或说不清）：车没毛病，保留原请求继续等目标腾空；空车则往下走，作业回池、车去接别的单
        if (v.State == VehicleState.Idle && RequestTracker.IsManualRequired(v) && e.Carrying != false) {
            await _requests.ResumeRequestAsync(v).ConfigureAwait(false);
            return;
        }
        string? job = VehicleLifecycle.RecoverJobOf(v);
        if (job != null && v.IdleRecoverCount >= IdleRecoverLimit) {
            if (v.ViolationAlarmed.Add("idle-limit"))
                _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId, $"车{v.RmsId} 连续自动恢复 {IdleRecoverLimit} 次仍{state}（作业 {job}），停止自动恢复，需人工处理");
            return;
        }
        if (_life.ValidateRegisterCell(v, e.Cell) is { } bad) {
            if (v.ViolationAlarmed.Add($"idle-cell:{e.Cell}"))
                _journal.Raise(AlarmLevel.Warning, AlarmKind.PositionInconsistent, v.RmsId, $"车{v.RmsId} {state}，已报空闲但{bad}，暂不自动恢复，占用不变");
            return;
        }
        await _life.SetOnlineAsync(v, true, VehicleStateCause.CameOnline, "上报空闲证据").ConfigureAwait(false);
        var res = await _life.ManualRegisterPositionAsync(v, e.Cell, VehicleLifecycle.AutoOperator, invalidate: !e.Clean).ConfigureAwait(false);
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} {state}，车端已空闲停稳在 Cell{e.Cell}，自动恢复：{res.Message}");
    }

    private const int IdleRecoverLimit = 3;

    /// <summary>空闲的车是否需要自动恢复。执行器侧还有活动路线 / 任务（Clean = false）时，只处理已判故障或停滞的，正常收尾、取消让它自己走完</summary>
    private static bool NeedsIdleRecovery(VehicleRuntime v, VehicleIdleConfirmed e) => v.Life switch {
        VehicleLife.Fault => true,
        VehicleLife.Maintenance => v.StateCause is VehicleStateCause.OfflineTimeout or VehicleStateCause.PositionInconsistent,
        VehicleLife.Locating => true,   // 车停着不动不会再报位置，空闲证据就是位置确认（如人工退出维护之后）
        _ => v.AwaitsIdle || v.IsStalled || (e.Clean && (v.AwaitsStopEvidence || RequestTracker.IsManualRequired(v))),
    };

    /// <summary>yzc: 【章节6.3-Shk-位置事件】位置不自洽（空闲 / 定位中窗外）：上报格同步落库为附加冻结格，车转维护，严重告警；最后确认格不动</summary>
    public async Task MarkInconsistentAsync(VehicleRuntime v, int cell, string what) {
        await AddExtraCellAsync(v, cell).ConfigureAwait(false);   // yzc: 附加冻结格扩大占用，同步落库
        await _life.TransitAsync(v, VehicleLife.Maintenance, VehicleStateCause.PositionInconsistent, $"位置不自洽：上报 Cell{cell}").ConfigureAwait(false);   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口
        if (_cfg.AutoRecoverOnReconnect) _journal.Raise(AlarmLevel.Warning, AlarmKind.PositionInconsistent, v.RmsId, $"{what}，原占用与上报格一起封锁，等车空闲后自动恢复");
        else _journal.Raise(AlarmLevel.Critical, AlarmKind.PositionInconsistent, v.RmsId, $"{what}，转维护，原占用与上报格一起封锁，需人工到现场确认");
    }

    /// <summary>上报格并入附加冻结格（只扩大占用）。yzc: 【章节8.4-Shk-执行期占用】S4：内存先加（更保守），同步落库失败不抛出，进 PersistFault 对账</summary>
    private async Task AddExtraCellAsync(VehicleRuntime v, int cell) {
        if (!v.ExtraCells.Add(cell)) return;
        _state.ChangeVersion++;
        await _flags.TryPersistSyncAsync(v, () => _io.SaveExtraCellsAsync(v, sync: true), "附加冻结格").ConfigureAwait(false);
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】停稳确认（§6.3.4 作业中 × 原地，§8.4）：车型声明 ReportsMovingState 且"停稳上报 = 整车就位"，
    /// yzc: 事件 Moving=否、c* = 已许可步、无残余、有车尾格 → 只清车尾格，不收回许可、不结束路线
    /// </summary>
    public async Task<bool> TryStopConfirmAsync(VehicleRuntime v, VehiclePositionEvent e) {
        var cap = v.Model.PositionReporting;
        if (!cap.ReportsMovingState || !cap.StopReportMeansSettled || e.Moving) return false;
        if (v.Residual != null || v.TailCells.Count == 0 || v.EffectiveConfirmedStep() != v.GrantedStep) return false;
        v.TailCells.Clear();
        _state.ChangeVersion++;   // yzc: 占用缩小
        await _io.SaveProgressAsync(v, sync: false).ConfigureAwait(false);
        _leases.ReconcileLeases(v);
        return true;
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】E-9 §6.3.5 已完成步：推进取放等"不换格"的步（占格含别的格的同格步，c* 不计，只能靠它推进）。
    /// yzc: 校验：须在 (c, g]（残余为 (rc, rg]）内，且第 c 步到该步全部同格；不过 → 不采信，Warning（每车每种原因一次）+ 审计。
    /// yzc: 只对作业中的车生效（冻结车的占用不因进度缩小，与位置事件"只进监控 / 定位自洽"一致）；同格推进不换车尾格（UpdateTailCells 同格步不变）。
    /// yzc: 推进只缩小占用 → 位置组异步写（Advance / AdvanceResidual 内）。不在这里重评估（OnTaskProgress 可能处在下发调用里重入），下一拍兜底。
    /// yzc: 返回是否推进了水位
    /// </summary>
    public async Task<bool> ApplyCompletedStepAsync(VehicleRuntime v, VehicleTaskProgress e) {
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
                _journal.Raise(AlarmLevel.Warning, AlarmKind.AdapterContractViolation, v.RmsId,
                      $"车{v.RmsId} 路线 {e.RouteId} 上报{why}，不采信（§6.3.5 已完成步须在 (c, g] 内且不跨格），占用不变");
            return false;
        }
        if (onResidual) await AdvanceResidualAsync(v, s, route.Poses[s]).ConfigureAwait(false); else await AdvanceAsync(v, s).ConfigureAwait(false);
        AuditPositionRaw(v, PositionEventOutcome.CompletedStepAccepted, route.Poses[s].CellIdx, e.RouteId, PositionOrderKey.Empty, v.OrderBasis, state, cBefore,
                         $"{(onResidual ? "残余" : "当前路线")}已完成步 {s} 通过校验，水位推进");
        return true;
    }

    /// <summary>yzc: 编排层 #23：单车顺延量。有效位置确认后立即刷新（不等下一拍），规划前也整体刷新一次，投影按实际进度</summary>
    public static void UpdateDelay(VehicleRuntime v, int now) {
        if (v.Route == null || v.State != VehicleState.Working) { v.DelayTicks = 0; return; }
        var r = v.Route; int c = v.ConfirmedStep;
        int delay = Math.Max(0, v.ConfirmedAtTick - VehicleRuntime.PlannedArrival(r, c));
        if (c < r.LastStep) delay = Math.Max(delay, now - VehicleRuntime.PlannedArrival(r, c + 1));
        v.DelayTicks = delay;
    }

    /// <summary>yzc: 避让规格 §16.5：更新待发命令状态（只更新当前路线的命令；Unknown 同步写，其余可异步）</summary>
    public async Task SetCommandStatusAsync(VehicleRuntime v, string routeId, DispatchStatus status, bool sync) {
        if (v.Command is not { } cmd || cmd.RouteId != routeId || cmd.Status == status) return;
        if (!RouteStateRules.CommandCanAdvance(cmd.Status, status)) return;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：按待发命令边表推进（已接受是吸收态，不被"发送返回 / 抛异常"降级）
        var upd = cmd with { Status = status };
        var task = _io.SaveVehicleTask(v, VehicleWriteKind.DispatchCommand, s => s with { Command = upd });   // shk：线 B 整行快照写【迁移方案§2.3.8】
        if (sync) await _io.WaitStoreAsync(task, "待发命令").ConfigureAwait(false);   // shk：同步写限时等待【迁移方案§5-C-2】
        else _io.ObserveAsyncWrite(task, v.RmsId, "待发命令");   // shk：异步写原来发出后无人观察，失败被吞；改为入观测队列，Pump 里告警并补写【迁移方案§5-C-2】
        v.Command = upd;
    }

    /// <summary>
    /// yzc: 避让规格 §16.5 对账：收到当前路线的接受 / 执行 / 位置证据——命令记为已接受；正处在"下发结果未知"冻结的就此解冻（确认新路线有效），不必再重发
    /// </summary>
    public async Task OnDispatchEvidenceAsync(VehicleRuntime v, string routeId) {
        if (v.Route?.RouteId != routeId) return;
        await SetCommandStatusAsync(v, routeId, DispatchStatus.Accepted, sync: false).ConfigureAwait(false);
        if (v.DispatchUnknown) _flags.ClearDispatchUnknown(v, $"收到路线 {routeId} 的接受 / 执行证据，对账确认新路线有效");
    }

    /// <summary>yzc: Delay = max(0, 最近确认步实际拍 − 计划拍, 当前拍 − 下一步计划拍)，只影响投影（方案 §7.3）</summary>
    public void UpdateDelays(int now) {
        foreach (var v in _vehicles.Values) ExecutionTracker.UpdateDelay(v, now);
    }
}
