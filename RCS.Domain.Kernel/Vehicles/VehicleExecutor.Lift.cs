using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Vehicles;

/// <summary>换层：取车 → 进车 → 送车 → 出车，重启后接着做，人工结束换层（docs/提升机换层重构设计.md 第四～八节）</summary>
internal sealed partial class VehicleExecutor
{
    private bool _liftRiding;                 // 换层：车在轿厢里乘梯（写 5 送车到出车门控满足），停不下来
    private LiftRun? _lift;                   // 当前这次换层（同车最多一次）：取车 → 进车 → 送车 → 出车
    // 可能还占着、但没有换层记录的提升机（压过梯格、有乘梯路线但没开始换层、服务刚启动时全部提升机）：车停稳在梯格外且没有换层要做时报换层结束（内核只对真持有的生效）
    private readonly HashSet<int> _liftHint = new();
    private readonly Dictionary<int, int> _liftCells;                            // 提升机格 → 提升机
    private readonly HashSet<(int Cell, int LiftId)> _approach = new();          // 层间线格（conveyor{层} 设备的取货 / 放货格）
    private LiftOpenGroup? _liftResume;       // 重启前没做完、还没接上的换层组（见"重启后接着换层"一节）；没接上之前不发任何行驶段、不报空闲
    private bool _liftResumeBusy;
    private DateTime _liftResumeAt;           // 下次再判的时刻
    private DateTime? _liftResumeSince;       // 车停稳、开始等内核重新算路的时刻
    private string? _liftResumeNote;          // 最近一次告警的说明（同一说明不重复告警）
    private bool _liftResumeByHand;           // 重启前的这次换层，人已经取消了任务

    // =====================================================================
    // 换层（docs/提升机换层重构设计.md 第四～八节）：
    // 1 路线有乘梯、拿到第 1 步许可（规划在第 1 步声明了提升机需求 = 已占住提升机租约）→ 建换层指令组（T_DEVICE_TASK 4 行）并下发取车（提升机等车）；
    //   一台提升机一次只做一个换层：它还有别的没完成的换层组（残留的也算）就先等，不建组、不叫梯，车也不往梯口走；
    // 2 车开到起始层层间线（梯前一格）停下；3 等进车门控；4 驶入梯格停稳 → 写 5 + 送车；5 等出车门控；
    // 6 发"设置坐标"、驶出，停稳在梯格和层间线格以外（或路线已结束）→ 写 6、删指令组、报换层结束（内核随即释放提升机租约）。
    // 没有超时：等待类单步只随取消结束；提升机故障 → 当前行标故障、报警，1 秒后再等（人工复位 / 重发后继续）；
    // 取车、送车肯定没写出去的（读写出错、提升机在故障）→ 1 秒后自动再写；写到最后一步才出错、提升机收到没有说不清的 → 行标故障，等人工重发；
    // 写 6 出错 → 每 5 秒自动再写（多写一次没有害处）。
    // 写不写 6（用户 2026-12-26 定）：正常换层，车自己开出来、离开层间线 → 写；程序自己结束路线、车从没进过轿厢 → 写；
    // 人点的取消、完成、删除，或车进过轿厢但没正常做完（坏在里面、被人开出来）→ 不写，PLC 自己处理；车报着故障时先不收尾，好了再按上面几条判断。
    // 不写 6 时：车确实到了外面才报换层结束，别的车才能用这台提升机。
    // =====================================================================

    private enum LiftPhase { Starting, Pickup, EntryReady, InCabin, ExitReady, Finishing, Stuck }

    /// <summary>一次换层的执行状态（只在本车邮箱里读写）</summary>
    private sealed class LiftRun {
        public required string RouteId;
        public required int LiftId;
        public required int RideStep;       // 换层动作所在步：Poses[RideStep - 1] = 起始层梯格，Poses[RideStep] = 目标层梯格
        public required int FromLayer;
        public required int ToLayer;
        public required CancellationTokenSource Cts;
        public LiftTaskGroup? Group;
        public LiftPhase Phase = LiftPhase.Starting;
        public bool Busy;                   // 有一个提升机单步 / 台账写在途
        public bool Entered;                // 车进过起始层梯格
        public bool Out;                    // 换层做完，车按路线开出了轿厢
        public bool ByHand;                 // 人取消了任务
        public bool WriteExit;              // 收尾要写 6
        public bool SendIssued;             // 写 5 + 送车已写出去（或说不清写没写出去），之后只等出车
        public volatile string? BlockedBy;  // 提升机上别的没完成的换层组（组号、车号），等它结束才建组
        public bool Dropped;                // 人工取消了，不再叫梯，等内核取消路线
        public bool Unsent;                 // 取车还没写出去，到 RetryAt 自动再写
        public DateTime RetryAt;            // 故障后下次再等的时刻
        public int FaultCode;               // 提升机正报着的故障码，0 = 没有
        public string? LastNote;            // 最近一次标到行上的故障说明（同一说明不重复写）
        public bool Resumed;                // 重启后接着做的（沿用原组号、原任务号）
        public bool SendAlready;            // 重启前已写过 5 + 送车：不再写，只等出车
    }

    // 车还在走这次换层的路线
    private bool OnRoute(LiftRun lr) => RouteActive && _route!.RouteId == lr.RouteId;

    // 单步回来时这次换层已经结束或取消
    private bool Gone(LiftRun lr) => !ReferenceEquals(_lift, lr) || lr.Cts.IsCancellationRequested;

    /// <summary>路线里 from 之后的第一个换层动作所在步；没有返回 null</summary>
    private static int? RideStepOf(Route route, int from) {
        for (int k = Math.Max(1, from + 1); k <= route.LastStep; k++)
            if (route.Actions[k]?.Kind == MoveKind.ChangeLayer) return k;
        return null;
    }

    // 有乘梯的路线却没接提升机服务：本条路线按失败结束（KernelSessionFactory 在没接上时已不允许换层，正常走不到）
    private Task<bool> FailNoLiftAsync(Route route) {
        Fault("LiftUnavailable", "提升机服务未接入，换层段不能执行");
        FailRoute("换层失败：提升机不可用");
        return Task.FromResult(false);
    }

    /// <summary>推进换层：开始（建组 + 取车）、出车门控重等、离开层间线后写 6。在收帧、定时器、单步结果之后调用</summary>
    private void PumpLift() {
        if (_h.Lift == null || _h.LiftLog == null || SendBlocked) return;
        if (_liftResume != null) { PumpLiftResume(); return; }
        if (_lift == null) { MaybeStartLift(); if (_lift == null) ReleaseHintedLifts(); return; }
        var lr = _lift;
        if (lr.Busy) {
            // 路线在车进轿厢前结束（取消 / 失败）而等着建组、下发取车、等进车门控在途：取消等待，停稳后按"没进轿厢"写 6
            // 坏在轿厢里的车被人开出来了：不再等提升机允许出车
            if (!OnRoute(lr) && (lr.Phase == LiftPhase.Starting || lr.Phase == LiftPhase.Pickup && !lr.Entered || lr.Phase == LiftPhase.InCabin && OutsideWell(lr))) lr.Cts.Cancel();
            return;
        }
        if (lr.Phase == LiftPhase.Finishing) return;
        if (lr.Phase == LiftPhase.Stuck) { if (Now >= lr.RetryAt) FinishLift(lr, "重试成功", lr.WriteExit); return; }
        if (lr.Phase == LiftPhase.InCabin && Now >= lr.RetryAt && (OnRoute(lr) || !OutsideWell(lr))) { if (lr.SendIssued) RequestLiftExit(lr); else IssueSend(lr); return; }
        if (lr.Phase == LiftPhase.Pickup && lr.Unsent && OnRoute(lr)) { if (!lr.Dropped && Now >= lr.RetryAt) IssuePickup(lr); return; }
        TryFinishLift(lr);
    }

    /// <summary>
    /// 人工取消了这张作业：车停在口外、在等提升机上别的换层组、没建组也没叫过梯的，就锁住不再叫梯，告诉内核可以直接取消。
    /// 先锁再报：报出去以后那一组刚好没了，车也不会再往里开；这时才建出来的组没下发过取车，路线取消后只删记录、不写 6。
    /// 停在层间线、轿厢里的，已经建了组的不管，照旧等车开出来再取消；但要记下是人取消的，收尾时不写 6
    /// </summary>
    public Task OnDropLiftWaitAsync(string jobId) {
        if (!RouteActive || _route!.Job?.JobId == jobId) MarkLiftByHand();
        if (_lift is not { Group: null, BlockedBy: not null, Entered: false } lr || !OnRoute(lr) || _route!.Job?.JobId != jobId) return Task.CompletedTask;
        if (!_online || !Settled || _settleCell is not int at || _task is { Kind: not DeviceTaskKind.Wait } || _stopping != null) return Task.CompletedTask;
        if (LiftOfCell(at) != null || _approach.Any(a => a.Cell == at)) return Task.CompletedTask;
        if (!lr.Dropped) _h.Log(RmsId, $"人工取消作业 {jobId}：还没叫提升机 {lr.LiftId}，不再叫，直接取消");
        lr.Dropped = true;
        _h.RaiseLiftNotCalled(new VehicleLiftNotCalled(RmsId, lr.RouteId));
        return Task.CompletedTask;
    }

    /// <summary>人取消了这台车正在走的路线或任务</summary>
    public void MarkLiftByHand() {
        if (_lift is { } lr && OnRoute(lr)) lr.ByHand = true;
        if (_liftResume != null) _liftResumeByHand = true;
    }

    // 兜底：没有换层记录却可能占着提升机（见 _liftHint）——车停稳在梯格外、没有待做的换层 → 报换层结束，不写 6。车报着故障停在层间线上的先不报：可能还有一半在轿厢里
    private void ReleaseHintedLifts() {
        if (RouteActive && RideStepOf(_route!, _exec) is int ride && LiftIdOf(_route!.Poses[ride - 1].CellIdx, _route.Poses[ride].CellIdx) is int planned) _liftHint.Add(planned);
        if (_liftHint.Count == 0 || _stopping != null || !Settled || _settleCell is not int sc || LiftOfCell(sc) != null) return;
        if (_lastFaultKey != null && _approach.Any(a => a.Cell == sc)) return;
        if (RouteActive && RideStepOf(_route!, _exec) != null || _pending != null) return;
        foreach (var id in _liftHint) _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, id));
        _liftHint.Clear();
    }

    // 第 1 步：路线有乘梯且已拿到第 1 步许可（提升机租约已占住）→ 等提升机上别的换层组都结束，建换层指令组，下发取车；路线从轿厢里起步时不取车，直接进入"可进车"
    private void MaybeStartLift() {
        if (!RouteActive || _cancelling || _stopping != null || !_online || _permitted < 1) return;
        var route = _route!;
        if (RideStepOf(route, _exec) is not int ride) return;
        int fromCell = route.Poses[ride - 1].CellIdx, toCell = route.Poses[ride].CellIdx;
        if (LiftIdOf(fromCell, toCell) is not int liftId) {
            Fault("LiftUnavailable", $"格 {fromCell}→{toCell} 不属于同一提升机");
            FailRoute("换层失败：换层段不属于同一提升机");
            return;
        }
        var lr = new LiftRun {
            RouteId = route.RouteId, LiftId = liftId, RideStep = ride,
            FromLayer = _h.Map.LayerOf(fromCell), ToLayer = _h.Map.LayerOf(toCell),
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_h.ShutdownToken), Busy = true,
        };
        bool inCabin = ride - 1 <= _exec;   // 车已在起始层梯格（路线从轿厢里起步）
        lr.Entered = inCabin;
        _lift = lr;
        var log = _h.LiftLog!; var ct = lr.Cts.Token;
        var start = Task.Run(async () => {
            DateTime? badSince = null;   // 从什么时候开始一直写不进
            while (true) {   // 没有超时，只随取消结束
                LiftTaskGroup? g; string? busy;
                try { (g, busy) = await log.CreateAsync(RmsId, liftId, lr.FromLayer, lr.ToLayer, ct).ConfigureAwait(false); badSince = null; }
                catch (Exception ex) when (!ct.IsCancellationRequested && !(Now - badSince >= TimeSpan.FromMinutes(1))) {   // 短暂出错自己会好，连续满 1 分钟才按建不起来处理（和指令台账同一口径）
                    if (badSince == null) _h.Warn(RmsId, $"换层指令组没写进库，车先等着，每秒重试：{ex.GetBaseException().Message}");
                    badSince ??= Now;
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }
                if (lr.BlockedBy != busy && busy != null) _h.Warn(RmsId, $"提升机 {liftId} 还有没完成的换层指令组（{busy}），等它结束再换层；是残留的，请在任务中心完成或删除");
                lr.BlockedBy = busy;
                if (g != null) return g;
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        });
        _h.PostWhenDone(RmsId, start, async () => {
            lr.Busy = false;
            if (start.IsFaulted || start.IsCanceled) {
                // 指令组一直建不起来（写库失败）：取车没发，提升机没锁；本条路线按失败结束，报换层结束让内核放开提升机
                if (ReferenceEquals(_lift, lr)) _lift = null;
                if (OnRoute(lr)) {
                    Fault("LiftLogFailed", $"换层指令组建不起来，换层不执行：{start.Exception?.GetBaseException().Message ?? "已取消"}");
                    FailRoute("换层失败：换层指令组建不起来");
                }
                _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, liftId));   // 在报路线失败之后：路线还在时内核当它还要乘，不放提升机
                await AdvanceAsync().ConfigureAwait(false);
                return;
            }
            lr.Group = start.Result;
            _h.Log(RmsId, $"换层开始：提升机 {liftId}，{lr.FromLayer} 层 → {lr.ToLayer} 层{(inCabin ? "（车已在轿厢里，不取车）" : "，下发取车")}");
            if (inCabin) {
                lr.Phase = LiftPhase.EntryReady;
                MarkLift(lr, LiftStep.Pickup, LiftStepState.Done, "车已在轿厢里，不取车");
                MarkLift(lr, LiftStep.Enter, LiftStepState.Done);
            }
            else { lr.Phase = LiftPhase.Pickup; lr.Unsent = true; }   // 取车由 PumpLift 下发
            await AdvanceAsync().ConfigureAwait(false);
            PumpLift();
        });
    }

    // 下发取车（没写出去的自动再写、重启后补发也走这里）
    private void IssuePickup(LiftRun lr) {
        lr.Busy = true;
        var send = SendPickupAsync(lr, lr.Group!, lr.Cts.Token);
        _h.PostWhenDone(RmsId, send, async () => {
            lr.Busy = false;
            var r = ResultOf(send);
            if (r.Ok || r.MaybeSent) lr.Unsent = false;   // 这会儿取消了也一样：命令发过，收尾就要写 6 解锁
            if (Gone(lr)) return;
            lr.Unsent = NotSent(lr, LiftStep.Pickup, r);
            await AdvanceAsync().ConfigureAwait(false);
        });
    }

    private static LiftStepResult ResultOf(Task<LiftStepResult> t) => t.IsCompletedSuccessfully ? t.Result : new LiftStepResult(false, t.Exception?.GetBaseException().Message);

    /// <summary>取车、送车下发完：返回是不是肯定没写出去、要自动再写。这时行仍是"等待"，只写说明：重启后按"等待"判断没发过</summary>
    private bool NotSent(LiftRun lr, LiftStep step, LiftStepResult r) {
        lr.FaultCode = r.Fault;
        if (r.Ok) { lr.LastNote = null; return false; }
        string what = step == LiftStep.Pickup ? "取车" : "送车";
        LiftFault(lr, step, r.MaybeSent ? $"{what}下发失败：{r.Reason}（请在任务中心重发{what}）" : $"{what}还没下发，自动重试：{r.Reason}", r.MaybeSent ? LiftStepState.Fault : LiftStepState.Waiting);
        lr.RetryAt = Now + TimeSpan.FromSeconds(1);
        return !r.MaybeSent;
    }

    // 下发取车，写成功后把取车行标进行中（重启后据此知道命令发过；标不上只告警，重启时还有 PLC 当前任务号可核对）
    private async Task<LiftStepResult> SendPickupAsync(LiftRun lr, LiftTaskGroup g, CancellationToken ct) {
        var r = await _h.Lift!.SendPickupAsync(lr.LiftId, lr.FromLayer, g.PickupTaskNo, ct).ConfigureAwait(false);
        if (r.Ok) await MarkSentAsync(g, LiftStep.Pickup).ConfigureAwait(false);
        return r;
    }

    private async Task<LiftStepResult> EntryDoneAndSendAsync(LiftRun lr, LiftTaskGroup g) {
        var r = await _h.Lift!.EntryDoneAndSendAsync(lr.LiftId, lr.ToLayer, g.SendTaskNo, lr.Cts.Token).ConfigureAwait(false);
        if (r.Ok) await MarkSentAsync(g, LiftStep.Send).ConfigureAwait(false);
        return r;
    }

    private async Task MarkSentAsync(LiftTaskGroup g, LiftStep step) {
        try { await _h.LiftLog!.MarkAsync(g, step, LiftStepState.Running).ConfigureAwait(false); }
        catch (Exception ex) { _h.Warn(RmsId, $"换层指令组 {g.Group} 第 {(int)step + 1} 步命令已下发，但状态写库失败：{ex.Message}"); }
    }

    // 第 3 步：车停在层间线 → 等进车门控（取车完成先应答）；故障标行、1 秒后再等
    private void RequestLiftEntry(LiftRun lr) {
        if (lr.Busy || lr.Unsent || lr.Group is not { } g || lr.Phase != LiftPhase.Pickup || Now < lr.RetryAt) return;
        lr.Busy = true;
        var wait = _h.Lift!.WaitEntryReadyAsync(lr.LiftId, lr.FromLayer, g.PickupTaskNo, lr.Cts.Token);
        _h.PostWhenDone(RmsId, wait, async () => {
            lr.Busy = false;
            if (Gone(lr)) return;
            var r = ResultOf(wait);
            lr.FaultCode = r.Fault;
            if (!r.Ok) { LiftFault(lr, LiftStep.Pickup, r.Reason); lr.RetryAt = Now + TimeSpan.FromSeconds(1); return; }
            lr.Phase = LiftPhase.EntryReady; lr.LastNote = null;
            MarkLift(lr, LiftStep.Pickup, LiftStepState.Done);
            MarkLift(lr, LiftStep.Enter, LiftStepState.Running);
            _h.Log(RmsId, $"提升机 {lr.LiftId} 进车门控满足，车驶入提升机");
            await AdvanceAsync().ConfigureAwait(false);
        });
    }

    // 第 4 步：车停稳在起始层梯格（换层段）→ 写 5 + 送车，然后等出车门控
    private async Task<bool> StartLiftAsync(DeviceTask task) {
        if (_lift is { Phase: LiftPhase.ExitReady, Busy: false } done && done.RouteId == task.RouteId) return await SendSetPositionAsync(task).ConfigureAwait(false);   // 已到目标层，上次“设置坐标”没写进库：接着写
        if (_lift is not { } lr || lr.RouteId != task.RouteId || lr.Group is not { } g || lr.Phase != LiftPhase.EntryReady || lr.Busy) {
            if (_h.Lift == null || _h.LiftLog == null) return await FailNoLiftAsync(_route!).ConfigureAwait(false);
            return false;   // 换层还没走到"可进车"（建组 / 取车在途）：先等
        }
        await SaveNewAsync(task, () => ReferenceEquals(_lift, lr) && OnRouteStill(task), () => {
            _liftRiding = true;
            lr.Entered = true;
            lr.Phase = LiftPhase.InCabin;
            ReportExecuting(task.RouteId);
            MarkLift(lr, LiftStep.Enter, LiftStepState.Done);
            _h.Log(RmsId, lr.SendAlready ? $"乘提升机 {lr.LiftId}：送车 {lr.FromLayer} 层 → {lr.ToLayer} 层重启前已下发，不重发，等出车"
                                         : $"乘提升机 {lr.LiftId}：写入车完成 5、送车 {lr.FromLayer} 层 → {lr.ToLayer} 层");
            if (lr.SendAlready) { lr.SendIssued = true; PumpLift(); } else IssueSend(lr);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return false;   // 等出车门控
    }

    // 写 5 + 送车；没写出去的到时自动再写
    private void IssueSend(LiftRun lr) {
        lr.Busy = true;
        var send = EntryDoneAndSendAsync(lr, lr.Group!);
        _h.PostWhenDone(RmsId, send, () => {
            lr.Busy = false;
            if (Gone(lr)) return Task.CompletedTask;
            lr.SendIssued = !NotSent(lr, LiftStep.Send, ResultOf(send));
            PumpLift();
            return Task.CompletedTask;
        });
    }

    // 第 5 步：等出车门控（送车完成先应答）；满足 → 发"设置坐标"沿用换层这条设备任务，车驶出
    private void RequestLiftExit(LiftRun lr) {
        if (lr.Busy || lr.Group is not { } g) return;
        lr.Busy = true;
        var wait = _h.Lift!.WaitExitReadyAsync(lr.LiftId, lr.ToLayer, g.SendTaskNo, lr.Cts.Token);
        _h.PostWhenDone(RmsId, wait, async () => {
            lr.Busy = false;
            if (Gone(lr)) return;
            var r = ResultOf(wait);
            lr.FaultCode = r.Fault;
            if (!r.Ok) { LiftFault(lr, LiftStep.Send, r.Reason); lr.RetryAt = Now + TimeSpan.FromSeconds(1); return; }
            lr.Phase = LiftPhase.ExitReady; lr.LastNote = null;
            MarkLift(lr, LiftStep.Send, LiftStepState.Done);
            MarkLift(lr, LiftStep.Exit, LiftStepState.Running);
            _liftRiding = false;
            if (_stopping != null) _stopBeganAt = Now;   // 乘梯中收到的取消 / 作废：乘梯结束后才开始等停稳证据
            if (_task is not { Kind: DeviceTaskKind.InPlace } task || task.RouteId != lr.RouteId) {
                if (lr.Resumed) await AdvanceAsync().ConfigureAwait(false);   // 重启前已设过坐标、车在目标层轿厢里：直接驶出
                return;
            }
            _h.Log(RmsId, $"提升机 {lr.LiftId} 已到 {lr.ToLayer} 层、允许出车，发设置坐标");
            _task = null;   // 发"设置坐标"沿用同一条设备任务（编码后带任务号 / 整帧覆盖保存）
            if (Held(task.FromCell)) { _retryNew = task; return; }   // 车好了由 SendNextTaskAsync 接着发，还是这一条
            await SendSetPositionAsync(task).ConfigureAwait(false);
            await AdvanceAsync().ConfigureAwait(false);
        });
    }

    private Task<bool> SendSetPositionAsync(DeviceTask task) =>
        EncodeSaveSendAsync(task, new VehicleCommand(VehicleCommandKind.SetPosition, 0, task.FromCell, task.ToCell, task.Axis, Loaded));

    // 第 6 步：车没有故障、停稳在提升机格外——还在走路线的（在轿厢里恢复后换了新路线开出来的也一样），要已经开出来、不在层间线格上；
    // 路线已结束的（终点就在层间线格，或取消、失败），或新路线不离开层间线、马上又要乘梯的 → 收尾
    private void TryFinishLift(LiftRun lr) {
        if (RidesAgain(lr)) { FinishLift(lr, "车没出轿厢，按新路线接着从这里乘", false); return; }
        if (!OutsideWell(lr) || (OnRoute(lr) || lr.Out && RouteActive && RideStepOf(_route!, _exec) == null) && !(lr.Out && !_approach.Contains((_settleCell!.Value, lr.LiftId)))) return;
        FinishLift(lr, lr.Out ? "车已离开层间线" : lr.Entered ? "车进过轿厢，换层没有正常做完" : lr.ByHand ? "人工取消，车未进轿厢" : "路线结束，车未进轿厢", lr.Out || !lr.Entered && !lr.ByHand);
    }

    // 车到了目标层、在轿厢里恢复以后，新路线不出去，又从这里乘同一台提升机去别的层：这一次的记录不收掉，新的换层开始不了
    private bool RidesAgain(LiftRun lr) => lr.Phase == LiftPhase.ExitReady && RouteActive && !OnRoute(lr) && _permitted >= 1 && Settled && LiftOfCell(_settleCell!.Value) == lr.LiftId
        && RideStepOf(_route!, _exec) is int ride && ride - 1 <= _exec;

    // 乘梯途中车停稳在了轿厢外面：是人开出来的，这条路线走不下去了，按失败结束；收尾见 TryFinishLift
    private void EndRideByHand() {
        _liftRiding = false;
        _stopBeganAt = Now;
        if (_stopping != null) return;   // 停车流程自己会收尾
        if (_task is { WireTaskNo: null } t) { _task = null; EndTask(t, DeviceTaskStatus.Cancelled); }   // 乘梯这一步没给车发过指令
        if (RouteActive) FailRoute("乘梯途中车被人开出了轿厢");
    }

    /// <summary>车停着在等提升机（叫梯、等进车、等送到、等出车）：哪台、它正报着的故障码（0 = 没有）。等别的换层组结束的另外提示，见 LiftBlocked</summary>
    private (int LiftId, int Fault)? LiftWait => _lift is { BlockedBy: null, Phase: LiftPhase.Starting or LiftPhase.Pickup or LiftPhase.InCabin } lr && Settled && (_task == null || _liftRiding) ? (lr.LiftId, lr.FaultCode) : null;

    // 车没有故障、停稳在这台提升机外面
    private bool OutsideWell(LiftRun lr) => _lastFaultKey == null && _stopping == null && Settled && LiftOfCell(_settleCell!.Value) != lr.LiftId;

    // 写出车完成 6（write = 要写；取车没发过的也不写）→ 删换层指令组 → 报换层结束（内核释放提升机租约）；出错标行，5 秒后从写 6 起再来一遍，也可以人工"完成指令组"
    private void FinishLift(LiftRun lr, string why, bool write) {
        lr.Phase = LiftPhase.Finishing;
        lr.Busy = true;
        lr.WriteExit = write;
        lr.Cts.Cancel();
        var lift = _h.Lift!; var log = _h.LiftLog!;
        var g = lr.Group;
        var finish = Task.Run(async () => {
            if (g == null) return new LiftStepResult(true);
            var r = lr.Unsent || !write ? new LiftStepResult(true) : await lift.ExitDoneAsync(lr.LiftId, _h.ShutdownToken).ConfigureAwait(false);
            if (r.Ok) await log.FinishAsync(g, lr.Out).ConfigureAwait(false);
            return r;
        });
        _h.PostWhenDone(RmsId, finish, () => {
            lr.Busy = false;
            if (!ReferenceEquals(_lift, lr)) return Task.CompletedTask;   // 人工已经结束了这次换层
            var r = ResultOf(finish);
            if (!r.Ok) {
                lr.Phase = LiftPhase.Stuck;
                lr.RetryAt = Now + TimeSpan.FromSeconds(5);
                LiftFault(lr, LiftStep.Exit, $"{(write ? "写出车完成 6 或" : "")}删换层记录出错，自动重试：{r.Reason}（也可以在任务中心对这组完成指令组）");
                return Task.CompletedTask;
            }
            _h.Log(RmsId, $"换层结束（{why}）：{(lr.Unsent ? "取车没下发过，不用写 6" : write ? $"提升机 {lr.LiftId} 已写出车完成 6" : $"没写出车完成 6，提升机 {lr.LiftId} 由 PLC 自己处理")}，释放提升机");
            _lift = null;
            lr.Cts.Dispose();
            _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, lr.LiftId));
            return Task.CompletedTask;
        });
    }

    // ---------------------------------------------------------------------
    // 重启后接着换层：重启前没做完的换层组（T_DEVICE_TASK）按车号认领，沿用原组号、原任务号，不新建组、不换号。
    // 车停稳、重启前的活动任务对完账后，按"车在哪 + 行状态 + PLC 当前任务号"判断走到哪一步：
    // 梯外、还没进梯 → 内核重新算路；新路线仍乘这台梯到原目标层就接着等进车（取车没发过才补发），否则按取消处理：写 6、删组；
    // 在起始层轿厢格 → 内核重新算路；新路线乘到原目标层就接着做（送车没发过才写 5 + 送车，发过只等出车）；路线对不上 → 标错误、告警，不动车；
    // 在目标层轿厢格（坐标已设、没驶出）→ 内核重新算路，重新确认出车门控后驶出；
    // 已出梯 → 离开层间线就写 6、删组；还停在层间线上等新路线开走再写，等不到就按终点在层间线处理；
    // 车的位置和行状态矛盾 → 标错误、告警，等人工（把车停好后对这组"完成 / 删除指令组"）。
    // ---------------------------------------------------------------------

    /// <summary>认领重启前没做完的换层组（网关重启对账时投进本车邮箱）</summary>
    public void AdoptLift(LiftOpenGroup g) {
        _liftResume = g;
        _h.Log(RmsId, $"重启对账：换层指令组 {g.Group.Group}（提升机 {g.LiftId}，{g.FromLayer} 层 → {g.ToLayer} 层）没做完，等车停稳后接着做");
    }

    private void PumpLiftResume() {
        if (_liftResumeBusy || Now < _liftResumeAt || !LiftResumeSteady) return;
        var g = _liftResume!;
        _liftResumeSince ??= Now;
        _liftResumeBusy = true;
        _liftResumeAt = Now + TimeSpan.FromSeconds(1);
        // 每次动作前重读台账（人可能已完成 / 删除这组，或重发过命令）和 PLC 当前任务号
        var look = Task.Run(async () => {
            var open = await _h.LiftLog!.LoadOpenAsync(_h.ShutdownToken).ConfigureAwait(false);
            return (Open: open, Plc: await _h.Lift!.ReadTaskNoAsync(g.LiftId, _h.ShutdownToken).ConfigureAwait(false));
        });
        _h.PostWhenDone(RmsId, look, async () => {
            _liftResumeBusy = false;
            if (!ReferenceEquals(_liftResume, g) || SendBlocked) return;
            if (!look.IsCompletedSuccessfully) { ResumeNote(g, null, $"读换层指令组失败：{look.Exception?.GetBaseException().Message ?? "已取消"}"); return; }
            if (!LiftResumeSteady) return;   // 读的这会儿车动了：下次再判
            var now = look.Result.Open.FirstOrDefault(x => x.Group.Group == g.Group.Group && x.RmsId == RmsId && x.LiftId == g.LiftId);
            if (now == null) { DropResume("这组已被人工完成 / 删除"); return; }
            if (look.Result.Open.Any(x => x.LiftId == g.LiftId && x.Order > now.Order)) {
                _h.Warn(RmsId, $"换层指令组 {g.Group.Group}：提升机 {g.LiftId} 上已有更新的换层组，这组是残留，不接着做，请在任务中心核对");
                DropResume("提升机已被更新的换层组使用");
                return;
            }
            DecideResume(now, look.Result.Plc);
            if (_lift is { Resumed: true }) { await AdvanceAsync().ConfigureAwait(false); PumpLift(); }
        });
    }

    // 能不能判断：车在线、停稳，重启前的活动任务已对完账，没有停车流程、没有在途任务
    private bool LiftResumeSteady => _online && Settled && _recovered == null && _stopping == null && _task == null && _newTask == null && _lift == null;

    private void DecideResume(LiftOpenGroup g, LiftTaskNoResult plc) {
        int at = _settleCell!.Value, layer = _h.Map.LayerOf(at);
        int? cabin = LiftOfCell(at);
        // 送车发没发过：看行状态，状态没写进库的再看提升机现在的任务号
        bool sent = g.StateOf(LiftStep.Send) != LiftStepState.Waiting || g.StateOf(LiftStep.Exit) != LiftStepState.Waiting || plc.Ok && plc.TaskNo == g.Group.SendTaskNo;
        // 新路线来过又结束了（取消 / 终点就在脚下），或等内核重新算路超时
        bool over = !RouteActive && (_route != null || Now - _liftResumeSince!.Value > TimeSpan.FromMilliseconds(Opt.LiftResumeWaitMs));
        int? ride = RouteActive ? RideStepOf(_route!, _exec) : null;
        bool same = ride is int k && LiftIdOf(_route!.Poses[k - 1].CellIdx, _route.Poses[k].CellIdx) == g.LiftId
                    && _h.Map.LayerOf(_route.Poses[k - 1].CellIdx) == g.FromLayer && _h.Map.LayerOf(_route.Poses[k].CellIdx) == g.ToLayer;

        if (cabin == null && layer == g.FromLayer && !sent && g.StateOf(LiftStep.Enter) != LiftStepState.Done) {
            if (RouteActive ? !same : over) { FinishResume(g, _liftResumeByHand ? "人工取消，车未进轿厢" : RouteActive ? "重新算的路线不再乘这台提升机到原目标层" : "没有可接着走的路线，车未进轿厢", !_liftResumeByHand); return; }
            if (!RouteActive) { AskResume(g, at); return; }
            if (_permitted < 1) return;   // 第 1 步许可 = 提升机租约在手
            bool fresh = g.StateOf(LiftStep.Pickup) == LiftStepState.Waiting;
            if (fresh && !plc.Ok) { ResumeNote(g, null, $"读不到提升机状态，不能确认取车发过没有：{plc.Reason}"); return; }
            TakeOver(g, ride!.Value, LiftPhase.Pickup, sendPickup: fresh && plc.TaskNo != g.Group.PickupTaskNo);
            return;
        }
        if (cabin == g.LiftId && layer == g.FromLayer) {
            if (RouteActive && !(same && ride - 1 <= _exec)) {
                ResumeNote(g, sent ? LiftStep.Send : LiftStep.Enter, $"车在轿厢里，重新算的路线不是乘到 {g.ToLayer} 层，与这组换层不一致，车不动：请取消车的路线，再对这台车手动换层到 {g.ToLayer} 层");
                return;
            }
            if (!RouteActive) {
                AskResume(g, at);
                if (over) ResumeNote(g, null, $"车在轿厢里，没有可接着走的路线：请对这台车手动换层到 {g.ToLayer} 层（内核不受理时先人工登记车的位置）");
                return;
            }
            if (_permitted < 1) return;
            if (!sent && !plc.Ok) { ResumeNote(g, null, $"读不到提升机状态，不能确认送车发过没有：{plc.Reason}"); return; }
            TakeOver(g, ride!.Value, LiftPhase.EntryReady, sendAlready: sent);
            return;
        }
        if (cabin == g.LiftId && layer == g.ToLayer && sent) {
            if (RouteActive && ride != null && LiftIdOf(_route!.Poses[ride.Value - 1].CellIdx, _route.Poses[ride.Value].CellIdx) == g.LiftId) {
                ResumeNote(g, LiftStep.Exit, $"车已到 {g.ToLayer} 层、还在轿厢里，重新算的路线又要乘同一台提升机，车不动：请取消车的路线，先把车移出轿厢");
                return;
            }
            if (RouteActive) { TakeOver(g, 0, LiftPhase.InCabin, sendAlready: true); return; }
            AskResume(g, at);
            if (over) ResumeNote(g, null, $"车已到 {g.ToLayer} 层、还在轿厢里，没有可接着走的路线：请对这台车人工移车出轿厢");
            return;
        }
        if (cabin == null && layer == g.ToLayer && sent) {
            // 还在层间线上就等新路线开走再写 6；新路线马上又要乘梯的、或没有路线了的，停在这里就算离开
            if (!_approach.Contains((at, g.LiftId)) || over || ride != null) { FinishResume(g, "车已出轿厢", g.StateOf(LiftStep.Exit) != LiftStepState.Waiting); return; }   // 没等到允许出车就到了外面，是人开出来的
            if (RouteActive) TakeOver(g, 0, LiftPhase.ExitReady, sendAlready: true);
            else AskResume(g, at);
            return;
        }
        ResumeNote(g, sent ? LiftStep.Exit : LiftStep.Enter,
            $"车停在 {layer} 层{(cabin is int c ? $"提升机 {c} 轿厢格" : "提升机外")}，与换层进度（{g.FromLayer} 层 → {g.ToLayer} 层，{(sent ? "送车已下发" : "送车未下发")}）对不上，不自动动作：请核对现场，把车停稳在提升机外后对这组完成 / 删除指令组");
    }

    // 请内核从车脚下这一格重新算路（原目标不变）；已有路线或内核不再等待时内核自己忽略
    private void AskResume(LiftOpenGroup g, int cell) => _h.RaiseLiftResume(new VehicleLiftResume(RmsId, cell, g.LiftId));

    /// <summary>沿用原组号、原任务号接着做，从 phase 这一步开始</summary>
    private void TakeOver(LiftOpenGroup g, int ride, LiftPhase phase, bool sendPickup = false, bool sendAlready = false) {
        var lr = new LiftRun {
            RouteId = _route!.RouteId, LiftId = g.LiftId, RideStep = ride, FromLayer = g.FromLayer, ToLayer = g.ToLayer,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_h.ShutdownToken), Group = g.Group, Phase = phase, Resumed = true,
            Entered = phase != LiftPhase.Pickup, Out = phase == LiftPhase.ExitReady && g.StateOf(LiftStep.Exit) != LiftStepState.Waiting, ByHand = _liftResumeByHand, SendAlready = sendAlready, SendIssued = phase == LiftPhase.InCabin,
        };
        _liftResume = null;
        _lift = lr;
        string from = phase switch {
            LiftPhase.Pickup => sendPickup ? "取车还没下发，用原任务号补发" : "取车已下发，接着等进车",
            LiftPhase.EntryReady => sendAlready ? "车在轿厢里、送车已下发，接着等出车" : "车在轿厢里，接着写入车完成和送车",
            LiftPhase.InCabin => "车已到目标层、在轿厢里，确认出车门控后驶出",
            _ => "车已出轿厢，离开层间线后写出车完成",
        };
        _h.Log(RmsId, $"重启后接着换层：指令组 {g.Group.Group}（提升机 {g.LiftId}，{g.FromLayer} 层 → {g.ToLayer} 层），{from}");
        if (sendPickup) IssuePickup(lr);
    }

    // 不用再接着做了：同正常收尾，write = 要写 6
    private void FinishResume(LiftOpenGroup g, string why, bool write) {
        if (_lastFaultKey != null) return;   // 车好了再收尾
        var lr = new LiftRun {
            RouteId = "", LiftId = g.LiftId, RideStep = 0, FromLayer = g.FromLayer, ToLayer = g.ToLayer,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_h.ShutdownToken), Group = g.Group, Resumed = true,
        };
        _liftResume = null;
        _lift = lr;
        FinishLift(lr, "重启后收尾：" + why, write);
    }

    private void DropResume(string why) {
        _h.Log(RmsId, $"换层指令组 {_liftResume!.Group.Group} 不再接着做：{why}");
        _liftResume = null;
    }

    // 接不上：同一说明只告警一次；step 不为 null 时把那一行标成故障（任务中心可见）。之后每 5 秒再判一次。
    // 命令没发过时不能标取车 / 送车行：这两行"等待"就是"没发过"的依据，标了故障下次会误当成发过
    private void ResumeNote(LiftOpenGroup g, LiftStep? step, string why) {
        _liftResumeAt = Now + TimeSpan.FromSeconds(5);
        if (_liftResumeNote == why) return;
        _liftResumeNote = why;
        _h.Warn(RmsId, $"重启后换层指令组 {g.Group.Group}（提升机 {g.LiftId}）：{why}");
        if (step is not { } st) return;
        MarkStep(g.Group, st, LiftStepState.Fault, why);
    }

    /// <summary>
    /// 人工结束换层（任务中心对换层指令组"完成指令组 / 删除指令组"）：不写 6，提升机由 PLC 自己处理；车的路线按失败结束，车交人工。行由调用方删除。
    /// 车好好的：在轿厢里、没停稳都拒绝。车有故障或离线：允许删记录，但提升机继续占着，等车好了停稳在外面、或人登记了位置才给别的车用。
    /// usedBy = 这台提升机正给别的哪台车换层：这组是残留，只让调用方删行
    /// </summary>
    public Task EndLiftAsync(int liftId, int? usedBy, TaskCompletionSource<(bool, string)> tcs) {
        try { tcs.TrySetResult(EndLift(liftId, usedBy)); }
        catch (Exception ex) { tcs.TrySetResult((false, $"结束换层出错：{ex.Message}")); }
        return Task.CompletedTask;
    }

    private (bool, string) EndLift(int liftId, int? usedBy) {
        if (_h.Lift == null) return (false, "提升机服务未接入");
        var lr = _lift is { Group: not null } x && x.LiftId == liftId ? x : null;   // 还在等着建组的不算：要结束的这组不是它的
        if (usedBy is int other && lr == null) {
            if (_liftResume?.LiftId == liftId) DropResume("人工删除");
            return (true, $"提升机 {liftId} 正给车 {other} 换层，这组是残留，只删记录");
        }
        bool broken = !_online || _lastFaultKey != null || _carFaulted;
        bool inside = (_settleCell ?? _cell) is int here && LiftOfCell(here) == liftId || _liftRiding;
        bool still = _online && Settled && _task is null or { Kind: DeviceTaskKind.Wait } && _stopping == null;
        if (!broken && inside) return (false, $"车 {RmsId} 在提升机轿厢里，不能删除 / 完成换层任务：请先把车人工开出轿厢");
        if (!broken && !still) return (false, $"车 {RmsId} 未停稳，不能删除 / 完成换层任务：错误删除会导致掉车风险");
        bool clear = still && !inside && !(broken && _approach.Contains((_settleCell!.Value, liftId)));   // 能确定整台车都在外面
        bool mine = lr != null ? _route?.RouteId == lr.RouteId : _liftResume?.LiftId == liftId;   // 车现在的路线是不是这次换层的；残留组不能连累别的路线
        lr?.Cts.Cancel();
        if (lr != null) { _lift = null; lr.Busy = false; _liftRiding = false; }
        if (_liftResume?.LiftId == liftId) _liftResume = null;   // 重启前的组由人结束了，不再接着做
        string msg = $"没写出车完成 6，提升机 {liftId} 由 PLC 自己处理";
        if (RouteActive && mine) {
            Fault("LiftEnded", $"人工结束换层（提升机 {liftId}），路线按失败结束，车交人工");
            _cancelling = false;
            if (_task is null or { Kind: DeviceTaskKind.Wait }) { DropWaitTask(); FailRoute("人工结束换层"); }
            else BeginStop("Fail", "人工结束换层");   // 指令可能还在车上：等停稳证据再收尾
            msg += $"；车 {RmsId} 当前路线按失败结束，交人工";
        }
        if (clear) _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, liftId));
        else {
            _liftHint.Add(liftId);
            msg += $"；车 {RmsId} 有故障或离线，提升机先占着，等车好了停稳在外面、或人工登记车的位置后才给别的车用";
        }
        _h.Log(RmsId, "人工结束换层：" + msg);
        return (true, msg);
    }

    private void MarkLift(LiftRun lr, LiftStep step, LiftStepState state, string? note = null) {
        if (lr.Group is { } g) MarkStep(g, step, state, note);
    }

    // 标一步的状态（异步写库，失败只记日志）
    private void MarkStep(LiftTaskGroup g, LiftStep step, LiftStepState state, string? note) {
        if (_h.LiftLog is not { } log) return;
        Task t;
        try { t = log.MarkAsync(g, step, state, note); }
        catch (Exception ex) { t = Task.FromException(ex); }
        _h.PostWhenDone(RmsId, t, () => {
            if (t.IsFaulted) _h.Warn(RmsId, $"换层指令组 {g.Group} 第 {(int)step + 1} 步状态写库失败：{t.Exception?.GetBaseException().Message}");
            return Task.CompletedTask;
        });
    }

    // 一步故障：同一说明只标一次行、告警一次。不报车故障（车没坏，报了内核会把车转故障、收掉路线，复位 / 重发后就续不上）
    private void LiftFault(LiftRun lr, LiftStep step, string? reason, LiftStepState state = LiftStepState.Fault) {
        reason ??= "提升机单步失败";
        if (lr.LastNote == reason) return;
        lr.LastNote = reason;
        MarkLift(lr, step, state, reason);
        _h.Warn(RmsId, $"换层故障（提升机 {lr.LiftId}，指令组 {lr.Group?.Group}）：{reason}");
    }

    // 格所属的提升机，不是提升机格为 null
    private int? LiftOfCell(int cell) => _liftCells.TryGetValue(cell, out int lift) ? lift : null;

    // 两格在同一台提升机里就返回它
    private int? LiftIdOf(int a, int b) => LiftOfCell(a) is int lift && LiftOfCell(b) == lift ? lift : null;
}
