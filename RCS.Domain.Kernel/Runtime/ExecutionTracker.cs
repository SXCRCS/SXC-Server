using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 执行跟踪（上行事件的领域处理）：
/// ① 位置事件：过滤（排序 F0/F1）→ 定位 Locate → 按车辆状态应用（推进确认步 / 残余 / 越界 / 定位中自洽判定），见 ExecutionTracker.Position.cs；
/// ② 任务进度：接受 / 执行 / 完成 / 失败 / 拒绝 / 取消、停稳证据（含被覆盖旧路线的停稳步）、收尾中与收尾滞留扫描；
/// ③ 执行期占用收回出口与审计：残余占用合法化、换路线后记下被替换旧路线；
/// ④ 在线性事件（离线 / 上线 / 设备故障）、下发证据对账（待发命令状态 SetCommandStatus / OnDispatchEvidence）、单车顺延量 UpdateDelay。
/// 只在循环线程上调用，只依赖车辆状态机、路线状态机、段许可、请求记账、资源租约、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// </summary>
internal sealed partial class ExecutionTracker(RuntimeContext ctx, VehicleFlags flags, LeaseService leases, PermitService permits, RequestTracker requests, RouteLifecycle routes, VehicleLifecycle life)
{
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly IVehicleCommandPort _cmd = ctx.Cmd;
    private readonly IClock _clock = ctx.Clock;
    private readonly SiteMap _map = ctx.Map;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelIo _io = ctx.Io;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly VehicleFlags _flags = flags;
    private readonly LeaseService _leases = leases;
    private readonly PermitService _permits = permits;
    private readonly RequestTracker _requests = requests;
    private readonly RouteLifecycle _routes = routes;
    private readonly VehicleLifecycle _life = life;

    /// <summary>
    /// 严格完成判据（合取）——收到本路线的 Completed、有效确认水位 c* = G = 末步、无残余、无附加冻结格。
    /// Completed 先到时只记"待终点确认"（CompletedReported），之后每次位置确认 / 残余走完都重查；有附加冻结格时不采信，只认人工登记。
    /// 成立即以末步位姿结束路线（Completed 本身就是停稳证据，可清车尾）。返回是否结束
    /// </summary>
    public async Task<bool> TryFinishCompletedAsync(VehicleRuntime v) {
        if (!v.CompletedReported || v.Route is not { } r) return false;
        // 走到末步按有效确认步 c* 算（路线以原地步收尾时 c 到不了末步）；完成进度视同"已完成步 = 末步"：末步通过已完成步校验（第 c 步到末步全部同格，占格可含别的格）也算走到
        if (!v.ReachedStep(r.LastStep) || v.GrantedStep != r.LastStep || v.Residual != null || v.ExtraCells.Count > 0) return false;
        // 不看车辆状态：冻结车（故障 / 维护 / 定位中 / 离线）照常按证据结束路线、车辆状态不变。冻结车的位置事件不推进水位，只有冻结前已走到末步的车会命中（完成滞留超时转故障后才补到 Completed 的那一类）。
        // 收尾中 / 取消中的路线设备报完成同样按完成收口：设备事实优先，审计标"取消未生效"
        bool done = await _routes.FinishRouteAsync(v, r.Poses[r.LastStep], RouteStatus.Completed, RouteStateCause.DeviceCompleted,
                           "完成判据成立（c* = G = 末步、无残余、无附加冻结格）", stopStep: r.LastStep).ConfigureAwait(false);
        if (done) _journal.ClearVehicle(v);   // 正常走完一条路线：途中的重规划、等待类告警到此复位
        return done;
    }

    /// <summary>
    /// 任务进度。只按有效停稳证据收回占用，完成按严格判据结束；
    /// 旧残余路线的结束类进度单独处理（OnResidualStopped）。
    /// </summary>
    public async Task OnTaskProgressAsync(VehicleTaskProgress e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        // 进度带已完成步的，先按 (c, g] + 同格校验推进当前路线 / 残余的水位（不过即不采信、告警、审计），再按状态处理
        await ApplyCompletedStepAsync(v, e).ConfigureAwait(false);
        // 冻结车（故障 / 维护 / 定位中 / 离线）的结束类进度按与作业中的车**同一套**收回规则判定：停稳步是设备对自身位置的唯一证据，车辆状态不是占用来源；
        // 附加冻结格（越界 / 不自洽）仍一律不采信（OnRouteStopped / OnResidualStopped 第一关）。合法化后车辆状态不变、不续原作业（LegalizeStop 只对空闲车重排队）

        bool stopped = e.Status is KernelTaskStatus.Failed or KernelTaskStatus.Rejected or KernelTaskStatus.Cancelled;
        if (v.Residual != null && e.RouteId == v.Residual.Route.RouteId) {
            if (stopped) {
                await OnResidualStoppedAsync(v, e).ConfigureAwait(false);
                await _permits.ReevaluateAsync().ConfigureAwait(false);
            } else if (e.Status == KernelTaskStatus.Completed) {
                DropStop(v, e, $"车{v.RmsId} 残余旧路线 {e.RouteId} 报完成：设备已改走新路线，不改变占用，丢弃", "残余旧路线报完成：设备已改走新路线，不改变占用");
            }
            return;
        }
        if (v.Route == null || v.Route.RouteId != e.RouteId) {
            // 已被替换的旧路线送来的停稳步不能静默丢弃：残余已走完 / 替换时没有残余时，
            // 停稳步承诺同样作废了已收下的新路线，要按判断是否合法化为停步（OnSupersededStopped）
            if (e.StopStep is int && stopped
                && v.SupersededRoutes.FindIndex(x => x.RouteId == e.RouteId) is int si and >= 0) {
                await OnSupersededStoppedAsync(v, e, v.SupersededRoutes[si].GrantedAtReplace).ConfigureAwait(false);
                await _permits.ReevaluateAsync().ConfigureAwait(false);
            } else if (stopped || e.Status == KernelTaskStatus.Completed) {
                DropStop(v, e, $"车{v.RmsId} 已结束路线 {e.RouteId} 的 {e.Status} 已丢弃", $"已结束路线 {e.RouteId} 的 {e.Status} 已丢弃（不是当前路线 / 残余，也不满足旧路线停稳步条件）");
            }
            return;
        }
        switch (e.Status) {
            // Defer 条件 2：Accepted / Executing 即"车已确认收到路线"，解除下发未确认；
            // 不在这里调 Reevaluate（可能正处在 PlanAndDispatch 的下发调用里重入），待重评估的车下一拍兜底重算
            // Accepted / Executing 是本路线的接收证据——命令记为已接受，"下发结果未知"冻结就此对账解除（确认新路线有效）
            case KernelTaskStatus.Accepted or KernelTaskStatus.Executing:
                v.DispatchUnconfirmed = false; await OnDispatchEvidenceAsync(v, e.RouteId).ConfigureAwait(false);
                // 经唯一入口；收尾中 / 终态后迟到的执行中不改状态（不复活）
                if (e.Status == KernelTaskStatus.Executing && v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched)
                    await _routes.ChangeRouteStateAsync(v, RouteStatus.Executing, RouteStateCause.ExecutionEvidence, "适配层上报执行中").ConfigureAwait(false);
                break;
            case KernelTaskStatus.Completed:
                // 先记账，判据不满足就等之后的确认重查（不丢）；重复的 Completed 只是重复记账
                v.MarkCompleted();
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
    /// 当前路线的失败 / 拒绝 / 取消。只按有效停稳证据收回占用：
    /// ① 有附加冻结格 → 不采信，占用不变，只认人工登记；② 停稳步越出 [C, G] → 不钳位，转故障告警；
    /// ③ 残余未走完 → 当前路线的停稳步不采信；④ 以上都过 → 按停稳位姿结束；
    /// ⑤ 没有停稳步：路线从未执行就被拒绝（C=G=0、无残余、没收到 Executing）→ 车没动过，以第 0 步结束（不清车尾）；
    /// 否则转收尾中，不以 C=G 推断整车停稳。时间到、失联都不释放占用。
    /// </summary>
    public async Task OnRouteStoppedAsync(VehicleRuntime v, VehicleTaskProgress e) {
        var r = v.Route!;
        // 终态 / 收尾意图按 RouteStateRules.TerminalOnStop（取消中 → 已取消；已在收尾 → 沿用意图；否则失败 / 拒绝 / 已取消）
        var cause = RouteStateRules.CauseOf(e.Status);
        var status = RouteStateRules.TerminalOnStop(v.RouteState?.Intent, v.RouteState?.CancelMode, e.Status);
        var before = OccSnapshot(v);   // 每个分支都记一条停稳证据审计（处理前后占用）
        if (v.ExtraCells.Count > 0) {
            await NotTrustedAsync(v, e, before, $"{e.Status}：有附加冻结格，停稳步不采信，只认人工登记位置", "有附加冻结格").ConfigureAwait(false);
            return;
        }
        if (e.StopStep is int st) {
            if (st < v.ConfirmedStep || st > v.GrantedStep) {
                await StopStepOutOfRangeAsync(v, r, st, $"{e.Status}").ConfigureAwait(false);
                AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} 不在 [{v.ConfirmedStep},{v.GrantedStep}]");
                return;
            }
            if (v.Residual != null) {
                await NotTrustedAsync(v, e, before, $"{e.Status} 停稳步 {st}：旧路线残余还没走完，当前路线的停稳步不采信", "旧路线残余还没走完（按新路线步号收回会丢掉残余）").ConfigureAwait(false);
                return;
            }
            await _routes.FinishRouteAsync(v, r.Poses[st], status, cause, $"{e.Status} 停稳步 {st}{(e.Reason != null ? "：" + e.Reason : "")}", stopStep: st).ConfigureAwait(false);
            AuditStop(v, e, r.Poses[st].CellIdx, StopEvidenceOutcome.Legalized, r.RouteId, before, false, "当前路线停稳步，c = g = 停稳步");
            return;
        }
        // 从未执行即被拒绝（C=G=0、无残余、没进执行中）→ 车没动过，以第 0 步结束为"拒绝"（取消中则已取消），不清车尾
        if (e.Status == KernelTaskStatus.Rejected && v.ConfirmedStep == 0 && v.GrantedStep == 0 && v.Residual == null
            && v.RouteStatus is RouteStatus.Planned or RouteStatus.Dispatched) {
            await _routes.FinishRouteAsync(v, r.Poses[0], status, cause, $"从未执行即被拒绝{(e.Reason != null ? "：" + e.Reason : "")}", stopEvidence: false).ConfigureAwait(false);
            return;
        }
        await NotTrustedAsync(v, e, before, $"{e.Status} 未带停稳步", "未带停稳步：占用不缩，转收尾中").ConfigureAwait(false);
    }

    /// <summary>停稳证据不采信：转收尾中，占用不缩，记审计</summary>
    private async Task NotTrustedAsync(VehicleRuntime v, VehicleTaskProgress e, IReadOnlyList<int> before, string why, string audit) {
        await EnterClosingAsync(v, RouteStateRules.CauseOf(e.Status), e.Status, why).ConfigureAwait(false);
        AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, audit);
    }

    /// <summary>迟到、对不上的结束类进度：丢弃，占用不变，留审计与日志</summary>
    private void DropStop(VehicleRuntime v, VehicleTaskProgress e, string msg, string audit) {
        AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, OccSnapshot(v), false, audit);
        _journal.Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, msg);
    }

    /// <summary>
    /// 旧残余路线的失败 / 拒绝 / 取消。停稳步须落在残余的 [C, G] 内、且无附加冻结格；
    /// 有效 → 残余收回到停稳步，**无论停稳步是否等于残余末端**，当前路线在适配层均已作废（停稳步承诺覆盖该车全部后续命令，不会再有人执行它）
    /// → 直接结束当前路线（失败，不经收尾），以停稳位姿接续作业（重新排队到原终点）。
    /// 无停稳步 / 越界 → 与当前路线同样处理（收尾 / 故障），占用不缩小。
    /// </summary>
    public async Task OnResidualStoppedAsync(VehicleRuntime v, VehicleTaskProgress e) {
        var res = v.Residual!;
        var before = OccSnapshot(v);
        _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 旧路线（残余）{e.RouteId} {e.Status}{(e.Reason != null ? "：" + e.Reason : "")}");
        if (v.ExtraCells.Count > 0) {
            await NotTrustedAsync(v, e, before, $"残余路线 {e.Status}：有附加冻结格，停稳步不采信", "有附加冻结格").ConfigureAwait(false);
            return;
        }
        if (e.StopStep is not int st) {
            await NotTrustedAsync(v, e, before, $"残余路线 {e.Status} 未带停稳步", "残余路线未带停稳步：占用不缩，转收尾中").ConfigureAwait(false);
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

    /// <summary>停稳步越界——不钳位，车转故障，路线不结束，占用不缩小，Critical 告警等人工</summary>
    public async Task StopStepOutOfRangeAsync(VehicleRuntime v, Route r, int st, string what) {
        if (v.Route != null) await EnterClosingAsync(v, RouteStateCause.StopStepOutOfRange, null, $"{what} 停稳步 {st} 越界").ConfigureAwait(false);
        await _life.EnterFaultAsync(v, VehicleStateCause.StopStepOutOfRange, $"{what} 停稳步越界").ConfigureAwait(false);   // 唯一迁移入口；维护车不降级
        _journal.Raise(AlarmLevel.Critical, AlarmKind.OutOfRange, v.RmsId,
              $"车{v.RmsId} {what} 上报停稳步 {st}，不在 {r.RouteId} 的已确认~已许可范围内；不钳位，转故障，占用保持，需人工处理");
    }

    /// <summary>
    /// 转收尾中——不再签发新增许可，删掉已许可步之后的软预约，占用（水位 / 车尾 / 残余 / 冻结格）全部保持，
    /// 只等有效停稳证据（之后的进度事件）或人工登记位置才结束。已是收尾中则只审计 + 告警（意图与计时不变）。
    /// 经唯一入口 ChangeRouteState（显式状态 Closing + 收尾意图）。收尾意图 = RouteStateRules.TerminalOnStop：
    /// 取消中 → 已取消；否则按结束类进度的原话（失败 / 拒绝 / 已取消），越界 / 停稳步越界 / 下发超时（evt 为空）→ 失败。
    /// 副作用（停止签发、删已许可步之后的软预约、计时起点、停止同号重发、同步落库）都在入口里统一做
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
    /// 失联：置不在线；可调度的车同时转定位中（回来必须先证明位置），
    /// 定位中 / 故障 / 维护只置标志、生命周期不变（故障 / 维护车上线后不能靠自洽自动恢复，那等于绕过人工）。占用冻结不缩小
    /// </summary>
    public async Task OnOfflineAsync(int rmsId) {
        if (!_vehicles.TryGetValue(rmsId, out var v)) return;
        if (!await _life.SetOnlineAsync(v, false, VehicleStateCause.WentOffline, "失联").ConfigureAwait(false)) return;
        v.OfflineUntold = true;   // 网络抖一下自己会好：先只记日志，满 3 分钟还没连回来才报警（ScanOfflineAlarms）
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOffline, rmsId,
              v.Life is VehicleLife.Fault or VehicleLife.Maintenance
                  ? $"车{rmsId} 失联：保持{v.State}（人工处置态不变），只置不在线标志，占用冻结不释放"
                  : $"车{rmsId} 失联：占用冻结在第 {v.ConfirmedStep}~{v.GrantedStep} 步，不释放");
    }

    /// <summary>断线满 3 分钟还没连回来的报警，每次断线报一次；中途连回来的不报，车接着做</summary>
    public void ScanOfflineAlarms() {
        foreach (var v in _vehicles.Values.Where(v => v.OfflineUntold)) {
            if (v.Online) { v.OfflineUntold = false; continue; }
            var gone = _clock.UtcNow - v.OnlineSinceUtc;
            if (gone < VehicleStateRules.OfflineAlarmAfter) continue;
            v.OfflineUntold = false;
            _journal.Raise(AlarmLevel.Warning, AlarmKind.VehicleOffline, v.RmsId, $"车{v.RmsId} 失联已 {(int)gone.TotalMinutes} 分钟，请检查车和网络；连回来后自动接着做");
        }
    }

    /// <summary>重新上线：只置在线；定位中的车等第一条确认判自洽，故障 / 维护车仍等人工</summary>
    public async Task OnOnlineAsync(int rmsId) {
        if (!_vehicles.TryGetValue(rmsId, out var v)) return;
        OnOnlineOrderBasis(v);
        if (!await _life.SetOnlineAsync(v, true, VehicleStateCause.CameOnline, "重新上线").ConfigureAwait(false)) return;
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, rmsId,
              v.Life == VehicleLife.Locating ? $"车{rmsId} 重新上线，等待位置确认" : $"车{rmsId} 重新上线，保持{v.State}，等人工处置");
    }

    /// <summary>
    /// 设备故障事件：经 EnterFault 转故障（Critical 告警）；维护车不降级（EnterFault 内已报 ManualAction 告警）；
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

    // 每车最多记住几条已被替换的旧路线（够覆盖"残余 + 第 0 步再覆盖"的嵌套）
    private const int SupersededKeep = 4;

    /// <summary>执行期占用的有序快照（审计用）</summary>
    public static IReadOnlyList<int> OccSnapshot(VehicleRuntime v) => v.OccupiedCells().OrderBy(c => c).ToList();

    /// <summary>记一条停稳证据处理结果</summary>
    public void AuditStop(VehicleRuntime v, VehicleTaskProgress e, int? stopCell, StopEvidenceOutcome outcome, string? endedRouteId,
                           IReadOnlyList<int> before, bool requeued, string detail) =>
        _journal.Audit((seq, tick, utc) => new StopEvidenceHandled(seq, tick, utc, v.RmsId, e.RouteId, e.Status, e.StopStep, stopCell, outcome,
                                                          endedRouteId, before, OccSnapshot(v), requeued, detail));

    /// <summary>
    /// 换路线写组成功后：记下被替换的旧路线（供迟到的旧路线停稳步识别），发 RouteReplaced。
    /// oldC / oldG = 替换瞬间旧路线水位；残余是否保留看当前残余是否就是这条旧路线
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
    /// 采信一条停稳证据并收缩占用：
    /// 车停在 stopPose——清残余、以停稳位姿结束当前路线（清车尾、删软预约、释放方向锁），向适配层补发取消（停稳步承诺已作废它，取消只防万一），
    /// 再从停稳位姿重新排队到原终点（临时退让有续程槽的由续程接续；人工取消中的不续）。调用方已核实证据有效
    /// </summary>
    public async Task LegalizeStopAsync(VehicleRuntime v, VehicleTaskProgress e, Pose stopPose, string why) {
        var before = OccSnapshot(v);
        var cur = v.Route!;
        bool cancelJob = v.CancelRequested;   // 人工取消中 → 作业已取消，不再续原终点
        int goal = cur.Poses[cur.LastStep].CellIdx;
        var curJob = cur.Job;
        bool wasClosing = v.IsClosing || cancelJob;
        _routes.DropResidual(v);
        // 当前路线直接结束（不经收尾），终态 = 取消中则已取消、否则失败；
        // 重新排队在结束写组之后、审计之前做，审计带 Requeued（作业存储据此判"指令失败、作业仍在执行"）
        bool requeue = false;
        await _routes.FinishRouteAsync(v, stopPose, RouteStateRules.TerminalOnSupersededStop(v.RouteState?.CancelMode), RouteStateCause.SupersededStop,
                    $"{e.RouteId} 第 {e.StopStep} 步停稳证据合法化：{why}", stopStep: e.StopStep, afterEnd: async () => {
            requeue = !cancelJob && curJob != null && v.Continuation == null && v.State == VehicleState.Idle && v.LastConfirmed.CellIdx != goal;
            if (requeue)
                await _requests.SetPendingAsync(v, _requests.NewPending(goal, curJob!, RouteFailReason.None, cur.Purpose)).ConfigureAwait(false);   // 沿用原作业的完整定序键与路线用途重试
            return requeue;
        }).ConfigureAwait(false);
        // 先改完内存再通知适配层取消（同线程重入回来的旧事件按路线号已对不上，会被丢弃）
        if (!wasClosing)
            await _io.TryDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, CancelMode.Immediate, ct), "取消路线", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} 取消路线 {cur.RouteId} 失败：{ex.Message}").ConfigureAwait(false);
        AuditStop(v, e, stopPose.CellIdx, StopEvidenceOutcome.Legalized, cur.RouteId, before, requeue, why);
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 停稳证据合法化：{e.RouteId} 第 {e.StopStep} 步（Cell{stopPose.CellIdx}）定为停步，占用 {before.Count} → {v.OccupiedCells().Count} 格，" +
              $"当前路线 {cur.RouteId} 直接结束{(requeue ? $"，从停稳位置重新排队到 Cell{goal}" : "")}（{why}）");
    }

    /// <summary>
    /// 已被替换、且残余已走完（或替换时 G=C 根本没有残余）的旧路线送来停稳步。停稳步承诺覆盖该车全部后续命令，新路线在适配层已经作废，
    /// 不能因为路线号对不上就丢弃（内核会一直等新路线执行，没有出口）。处理：
    /// ① 车已在新路线上确认前进（C ≥ 1）→ 迟到证据，丢弃并记审计；② 有附加冻结格 / 另一条残余未走完 → 不采信，转收尾中；
    /// ③ 停稳步 ≠ 替换瞬间的已许可步（新路线第 0 步）→ 与内核已确认的位置矛盾，不钳位，转故障；④ 否则车就停在新路线第 0 步：合法化为停步
    /// </summary>
    public async Task OnSupersededStoppedAsync(VehicleRuntime v, VehicleTaskProgress e, int grantedAtReplace) {
        var before = OccSnapshot(v);
        int st = e.StopStep!.Value;
        if (v.Route is not { } cur) {
            DropStop(v, e, $"车{v.RmsId} 已替换路线 {e.RouteId} 的停稳步 {st} 迟到（车已无活跃路线），丢弃", "车已无活跃路线，旧路线停稳步不再改变占用");
            return;
        }
        if (v.ConfirmedStep >= 1) {
            DropStop(v, e, $"车{v.RmsId} 已替换路线 {e.RouteId} 的停稳步 {st} 迟到（新路线已确认前进），丢弃", $"车已在新路线 {cur.RouteId} 上确认到第 {v.ConfirmedStep} 步");
            return;
        }
        _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 已替换路线 {e.RouteId} {e.Status}（停稳步 {st}）：停稳步承诺作废了已收下的新路线 {cur.RouteId}");
        if (v.ExtraCells.Count > 0 || v.Residual != null) {
            string why = v.ExtraCells.Count > 0 ? "有附加冻结格，停稳步不采信" : "另一条旧路线残余还没走完，停稳步不采信";
            await NotTrustedAsync(v, e, before, $"已替换路线 {e.RouteId} {e.Status}：{why}", why).ConfigureAwait(false);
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
    /// 收尾滞留：收尾中（路线已失败 / 拒绝 / 取消，无有效停稳证据）、手里已没有未走完的许可且一直不动——
    /// 超过 ClosingStallTicks → 只写日志（用户定）+ 向适配层发一次取消要停稳证据（做得到的设备据此回报停稳步，内核照常采信；取消中的按原取消方式再发一次）；
    /// 再超 ClosingFaultTicks → 转故障、占用冻结（原范围一格不缩）、Critical 告警转人工（人工登记位置是唯一出口）。
    /// 仍有未走完的许可 / 残余的，由停滞检测（DetectStalls）负责；待确认人工登记的车由登记超时处理，这里跳过
    /// </summary>
    public async Task ScanClosingAsync(int now) {
        foreach (var v in _vehicles.Values.Where(x => x.AwaitsStopEvidence && !x.IsFrozen && x.PendingRegistration == null).ToList()) await _guard.RunAsync("检查收尾", v.RmsId, async () => {
            if (v.HasUnwalkedGrant || v.HasUnwalkedResidual) return;   // 按 c* 算：许可末端是原地步时也计收尾滞留
            int since = Math.Max(v.ClosingSinceTick, v.ConfirmedAtTick);
            var r = v.Route!;
            string what = v.IsClosing ? "收尾" : "取消";
            if (!v.ClosingEvidenceRequested && now - since > _cfg.ClosingStallTicks) {
                v.MarkClosingEvidenceRequested();
                _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleStalled, v.RmsId,
                      $"车{v.RmsId} {what}滞留：路线 {r.RouteId} {what}中已 {now - since} 拍没有停稳证据（阈值 {_cfg.ClosingStallTicks}），占用保持，要求适配层补报停稳步");
                _journal.Audit((seq, tick, utc) => new ClosingStalled(seq, tick, utc, v.RmsId, r.RouteId, since, OccSnapshot(v), false, $"{what}中：要求适配层补报停稳步"));
                await _io.TryDeviceAsync(ct => _cmd.CancelRouteAsync(v.RmsId, v.RouteState?.CancelMode ?? CancelMode.FinishCurrentSegment, ct), "取消路线", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} {what}要证据的取消调用失败：{ex.Message}").ConfigureAwait(false);
                return;   // 取消调用里同线程重入的停稳证据可能已经结束了路线，下一拍再看
            }
            if (now - since <= _cfg.ClosingStallTicks + _cfg.ClosingFaultTicks) return;
            await _life.EnterFaultAsync(v, VehicleStateCause.ClosingTimeout, $"{what}滞留超时").ConfigureAwait(false);
            var occ = OccSnapshot(v);
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                  $"车{v.RmsId} {what}滞留超时：路线 {r.RouteId} {what} {now - since} 拍仍无停稳证据（阈值 {_cfg.ClosingStallTicks}+{_cfg.ClosingFaultTicks}），" +
                  $"转故障，占用冻结在 {occ.Count} 格不释放，需人工到现场确认后登记位置");
            _journal.Audit((seq, tick, utc) => new ClosingStalled(seq, tick, utc, v.RmsId, r.RouteId, since, occ, true, $"{what}中：转故障，待人工登记位置"));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 空闲证据（KernelConfig.AutoRecoverOnReconnect 打开时）：车已证明空闲停稳，内核却还卡在故障 / 收尾 / 重启待续 / 停滞 / 位置对不上 / 待人工等状态 →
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
            : v.AwaitsIdle ? "重启待续" : v.IsClosing ? "收尾中" : v.CancelPending ? "取消中" : v.PositionUnsure ? "位置对不上" : v.IsStalled ? "停滞" : v.State.ToString();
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
            // 位置对不上、停着又登记不了：自己走不了，按停滞算，别的车不等它；只在车上提示（用户定），那一格空出来就登记
            if (v.PositionUnsure && !v.IsStalled) { v.StallMark = v.ProgressMark; _state.ChangeVersion++; }
            if (v.ViolationAlarmed.Add($"idle-cell:{e.Cell}"))
                _journal.Raise(v.PositionUnsure ? AlarmLevel.Info : AlarmLevel.Warning, AlarmKind.PositionInconsistent, v.RmsId, $"车{v.RmsId} {state}，已报空闲但{bad}，暂不自动恢复，占用不变");
            return;
        }
        await _life.SetOnlineAsync(v, true, VehicleStateCause.CameOnline, "上报空闲证据").ConfigureAwait(false);
        var res = await _life.ManualRegisterPositionAsync(v, e.Cell, VehicleLifecycle.AutoOperator, invalidate: !e.Clean).ConfigureAwait(false);
        _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleOnline, v.RmsId, $"车{v.RmsId} {state}，车端已空闲停稳在 Cell{e.Cell}，自动恢复：{res.Message}");
    }

    private const int IdleRecoverLimit = 3;

    /// <summary>空闲的车是否需要自动恢复。执行器侧还有活动路线 / 任务（Clean = false）时，只处理已判故障、停滞或位置对不上的，正常收尾、取消让它自己走完</summary>
    private static bool NeedsIdleRecovery(VehicleRuntime v, VehicleIdleConfirmed e) => v.Life switch {
        VehicleLife.Fault => true,
        VehicleLife.Maintenance => v.StateCause is VehicleStateCause.OfflineTimeout or VehicleStateCause.PositionInconsistent,
        VehicleLife.Locating => true,   // 车停着不动不会再报位置，空闲证据就是位置确认（如人工退出维护之后）
        _ => v.AwaitsIdle || v.IsStalled || v.PositionUnsure || (e.Clean && (v.AwaitsStopEvidence || RequestTracker.IsManualRequired(v))),
    };

    /// <summary>更新待发命令状态（只更新当前路线的命令；Unknown 同步写，其余可异步）</summary>
    public async Task SetCommandStatusAsync(VehicleRuntime v, string routeId, DispatchStatus status, bool sync) {
        if (v.Command is not { } cmd || cmd.RouteId != routeId || cmd.Status == status) return;
        if (!RouteStateRules.CommandCanAdvance(cmd.Status, status)) return;   // 按待发命令边表推进（已接受是吸收态，不被"发送返回 / 抛异常"降级）
        var upd = cmd with { Status = status };
        var task = _io.SaveVehicleTask(v, s => s with { Command = upd });
        if (sync) await _io.WaitStoreAsync(task, "待发命令").ConfigureAwait(false);
        else _io.ObserveAsyncWrite(task, v.RmsId, "待发命令");   // 失败入观测队列，Pump 里告警并补写
        v.Command = upd;
    }

    /// <summary>
    /// 对账：收到当前路线的接受 / 执行 / 位置证据——命令记为已接受；正处在"下发结果未知"冻结的就此解冻（确认新路线有效），不必再重发
    /// </summary>
    public async Task OnDispatchEvidenceAsync(VehicleRuntime v, string routeId) {
        if (v.Route?.RouteId != routeId) return;
        await SetCommandStatusAsync(v, routeId, DispatchStatus.Accepted, sync: false).ConfigureAwait(false);
        _flags.ClearDispatchUnknown(v, $"收到路线 {routeId} 的接受 / 执行证据，对账确认新路线有效，解除下发结果未知冻结");
    }
}
