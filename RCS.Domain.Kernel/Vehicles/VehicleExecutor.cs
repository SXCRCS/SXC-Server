using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Vehicles;

/// <summary>shk：执行器的宿主（网关）：提供依赖、把工作投回本车邮箱、对外发事件【迁移方案§2.3.11 第二节】</summary>
internal interface IExecutorHost {
    IVehicleCodec Codec { get; }
    IVehicleLink Link { get; }
    IDeviceTaskStore Store { get; }
    ISegmentPermitPort? Permits { get; }
    ILiftService? Lift { get; }
    /// <summary>shk：换层设备指令组台账（T_DEVICE_TASK）</summary>
    ILiftTaskLog? LiftLog { get; }
    IClock Clock { get; }
    VehicleGatewayOptions Options { get; }
    SiteMap Map { get; }
    IVehicleAdapter Model { get; }
    /// <summary>shk：网关正在关闭 / 已关闭：执行器一律不再发帧（关停屏障）</summary>
    bool IsDisposing { get; }
    /// <summary>shk：网关关闭令牌：在途乘梯、进梯许可等外部等待与它联动，关闭时立即取消</summary>
    CancellationToken ShutdownToken { get; }
    long NextTaskId();
    void Post(int rmsId, Func<Task> work);
    /// <summary>shk：外部异步操作（问许可、乘梯）完成后把 work 投回本车邮箱；投回前一直计入"未完成"，网关排空（DrainAsync）不会漏等</summary>
    void PostWhenDone(int rmsId, Task external, Func<Task> work);
    void RaisePosition(VehiclePositionEvent e);
    void RaiseProgress(VehicleTaskProgress e);
    void RaiseFaulted(VehicleFaulted e);
    void RaiseOffline(VehicleOffline e);
    void RaiseOnline(VehicleOnline e);
    void RaiseTelemetry(VehicleTelemetry e);
    void RaiseInvalidated(VehicleCommandsInvalidated e);
    void RaiseIdleConfirmed(VehicleIdleConfirmed e);
    void RaiseLiftReleased(VehicleLiftReleased e);
    void RaiseLiftResume(VehicleLiftResume e);
    void Log(int rmsId, string message);
    /// <summary>异常类日志（Warning 级）</summary>
    void Warn(int rmsId, string message);
}

/// <summary>shk：单车执行器的只读视图（测试 / 界面用）</summary>
public sealed record VehicleExecutorView(
    int RmsId, bool Online, int? Cell, string? RouteId, bool RouteDone, int ExecutedStep, int PermittedStep,
    DeviceTask? CurrentTask, int LastTaskNo, string? Stopping, string? LastFaultKey, string? PendingRouteId, bool LiftRiding,
    bool Moving = false) {   // 车在动，或处于手动（人可能正用遥控开着）：不能按上报的格登记位置
    /// <summary>
    /// shk：车报故障码（前端监控 error）：LastFaultKey 形如 "Fault:12;15;Pallet;State"——取第一个协议故障码；只有顶升 / 状态异常没有数字码 = -1；
    /// shk：无故障或管制（Manual，不是故障）= 0
    /// </summary>
    public int FaultCode {
        get {
            if (LastFaultKey is not { } k || !k.StartsWith("Fault:", StringComparison.Ordinal)) return 0;
            foreach (var part in k.AsSpan(6).ToString().Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(part, out int code) && code != 0) return code;
            return -1;
        }
    }
}

/// <summary>
/// shk：单车执行器（协议无关）：执行语义照 kernel-demo SimulatedFleet（许可问询节流 + PermitAvailable 推送、DeviceTaskSplitter 切段、先库后发、
/// shk：取消 / 替换 / 失联补报），只是"动作"换成发帧、"到格"换成解码上报。全部方法只在本车邮箱里串行调用（网关保证），所以状态不加锁，
/// shk：也不会与内核单写者循环互等（内核调端口只入邮箱就返回，C-1）【迁移方案§2.3.11 第二～五节】
/// </summary>
internal sealed class VehicleExecutor {
    private readonly IExecutorHost _h;
    public int RmsId { get; }

    // ---------- 连接与上报 ----------
    private bool _online;
    private DateTime _lastFrameAt;
    private int? _cell;                       // shk：最近一次条码确认的格（全局格号）
    private int _lastReportedCell = -1;
    private bool _forcePosition;              // shk：重新上线后补一条 Confirmed（v0.7 Online 语义）
    private long _seq;                        // shk：位置事件序号（每车单调）
    private TravelAxis _axis = TravelAxis.Main;
    private LoadState? _load;                 // 车报的载货状态（托板上位却报无货时沿用上一次）；null = 还说不清，不往内核报
    private double _battery = 100;
    private LoadState? _sentLoad;
    private double _sentBattery = -1;
    private DateTime _lastTelemetryAt = DateTime.MinValue;
    private string? _lastFaultKey;
    private readonly List<VehicleTaskProgress> _missed = new();   // shk：离线期间的任务进度，上线后补发
    private readonly HashSet<int> _staleWarned = new();

    // ---------- 停稳证据 ----------
    private int? _settleCell;
    private int _settleCount;
    private DateTime _lastSettleSampleAt = DateTime.MinValue;   // shk：最近一次计入停稳帧数的采样时刻（MinSettleIntervalMs 用）
    private VehicleStatus? _last;
    private DateTime _lastSendAt = DateTime.MinValue;   // 最近一次给车发帧的时刻（任何指令）：刚发过指令的车不算空闲
    private DateTime _idleReportAt = DateTime.MinValue;   // 最近一次上报空闲证据的时刻（成立期间每秒一次）

    // ---------- 路线执行 ----------
    private Route? _route;
    private bool _done = true;
    private Route? _pending;
    private readonly Queue<(Route Route, int To)> _via = new();   // 还没切过去就又被换掉的路线：内核已放行到 To 步、新路线从那一步接着走，要先把它走到 To
    private int _exec;                        // shk：已执行到的步（任务边界或位置确认）
    private int _permitted;                   // shk：已许可到的步（含）
    private bool _cancelling;
    private bool _executingReported;
    private string? _completedRouteId;        // shk：设备侧已执行完的路线号，供 RequestStatusReportAsync 补报

    // ---------- 设备任务 ----------
    private DeviceTask? _task;                // shk：当前活动设备任务（同车最多一条）
    private int _taskSeq;                     // shk：本路线已下发条数
    private int _lastTaskNo;                  // shk：最近用过的协议任务号（循环取下一个）
    private DateTime _sentAt;
    private int _resend;
    private DateTime _progressAt;             // shk：T6：最近一次有进展的时刻（回执、车在动 / 任务中、换格），无进展超时从这里起算
    private DateTime _waitUntil;              // shk：Wait 任务本地计时到点时刻
    private bool _liftRiding;                 // shk：换层：车在轿厢里乘梯（写 5 送车到出车门控满足），停不下来
    private bool _carFaulted;                 // 这条路线上车自己报过故障（不含提升机故障）：内核已冻结本车，要等空闲证据才恢复
    private LiftRun? _lift;                   // shk：当前这次换层（同车最多一次，2026-12-18 换层重构）：取车 → 进车 → 送车 → 出车，见 docs/提升机换层重构设计.md 第四节
    // shk：可能还占着、但没有换层记录的提升机（压过梯格、有乘梯路线但没开始换层、服务刚启动时全部提升机）：车停稳在梯格外且没有换层要做时报换层结束（内核只对真持有的生效）
    private readonly HashSet<int> _liftHint = new();
    private LiftOpenGroup? _liftResume;       // shk：重启前没做完、还没接上的换层组（见"重启后接着换层"一节）；没接上之前不发任何行驶段、不报空闲
    private bool _liftResumeBusy;
    private DateTime _liftResumeAt;           // shk：下次再判的时刻
    private DateTime? _liftResumeSince;       // shk：车停稳、开始等内核重新算路的时刻
    private string? _liftResumeNote;          // shk：最近一次告警的说明（同一说明不重复告警）
    private DateTime _retryAt = DateTime.MinValue;   // shk：落库 / 编码失败后的重试时刻
    private DeviceTask? _recovered;           // shk：重启后从库里取回、尚未对账的活动任务
    private DateTime? _recoverSince;          // 重启对账等待起点：车在动 / 任务中时顺延，超时仍无结论才报故障
    private DeviceTask? _retryNew;            // shk：T7：落库失败（提交结果不明）的新任务；同一段重试沿用原 TaskId，不换号盲插
    private readonly Dictionary<long, DeviceTask> _unsaved = new();   // shk：T7：状态落库失败的设备任务（按 TaskId 只留最新状态），补写成功前不发新任务
    private bool _fenced;                     // shk：T7：写权已被新会话接管（台账拒写），本实例不再补写、不再发新任务

    // ---------- 许可 ----------
    private bool _asking;
    private Route? _askRoute;
    private DateTime _lastAsk = DateTime.MinValue;
    private bool _lastAskFull = true;

    // ---------- 原地取 / 放货（业务桥接调用，不属于内核路线）----------
    private (MoveKind Kind, DeviceTask Task, TaskCompletionSource<VehicleServiceResult> Tcs)? _service;

    // ---------- 停车（急停 / 失败 / 作废）----------
    private string? _stopping;                // shk：null = 不在停车流程；"Cancel" / "Fail" / "Invalidate"
    private string? _stopReason;
    private DateTime _stopBeganAt;
    private string? _invalidateRequestId;

    public VehicleExecutor(int rmsId, IExecutorHost host) {
        RmsId = rmsId; _h = host; _snapshot = BuildView();
        foreach (var f in host.Map.Facilities ?? Array.Empty<FacilityResource>()) if (f.Kind == ResourceKind.Lift) _liftHint.Add(f.Id);   // shk：重启后不知道占过哪台
    }

    private DateTime Now => _h.Clock.UtcNow;
    private VehicleGatewayOptions Opt => _h.Options;
    private bool RouteActive => _route != null && !_done;
    /// <summary>按载货行驶：送货路线一律是，不看有货开关；其余路线按车报的载货状态</summary>
    private bool Loaded => RouteActive && _route!.Job?.Loaded == true || _load == LoadState.Loaded;
    // shk：T5：车型声明 InstantStop 才发急停帧；Galaxis 车不支持急停（用户确认 2026-12-10），取消 / 作废只能等车走完手上这段
    private bool CanEStop => (_h.Model.Devices & DeviceCapabilities.InstantStop) != 0;

    // shk：对外视图 = 不可变快照：网关在本车邮箱每做完一项工作后调 PublishSnapshot 原子替换；外部线程（投影、监控）只读引用，不读可变字段，不会撕裂
    private volatile VehicleExecutorView _snapshot;
    public VehicleExecutorView View => _snapshot;
    internal void PublishSnapshot() => _snapshot = BuildView();
    private VehicleExecutorView BuildView() => new(RmsId, _online, _cell, _route?.RouteId, _done, _exec, _permitted, _task, _lastTaskNo,
                                                    _stopping, _lastFaultKey, _pending?.RouteId, _liftRiding,
                                                    _online && _last is { } s && (s.Moving || s.Run is VehicleRunState.Manual or VehicleRunState.ManualMoving));

    // =====================================================================
    // shk：内核命令
    // =====================================================================

    /// <summary>shk：接收新路线：先回 Accepted；同号重发幂等；车在执行旧路线则走完旧许可再切换（与 SimulatedFleet 一致）</summary>
    public async Task OnRouteAsync(Route route) {
        Progress(new VehicleTaskProgress(RmsId, route.RouteId, KernelTaskStatus.Accepted));
        if (Opt.Shadow) { _h.Log(RmsId, $"Shadow：收到路线 {route.RouteId}，不下发"); return; }
        if (_route?.RouteId == route.RouteId && !_done || _pending?.RouteId == route.RouteId) return;
        if (_pending is { } mid && mid.Poses.Count > 0 && route.Poses.Count > 0 && mid.Poses[0].CellIdx != route.Poses[0].CellIdx
            && Enumerable.Range(1, mid.LastStep).FirstOrDefault(s => mid.Poses[s] == route.Poses[0]) is int to and > 0) _via.Enqueue((mid, to));
        _pending = route;
        _carFaulted = false;
        await AdvanceAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// shk：取消。FinishCurrentSegment：不再发下一段，本段完成后报停稳步；Immediate：车型声明 InstantStop 时发急停（协议没有取消），
    /// shk：否则不发、等车走完手上这段（T5），停稳证据成立后报停稳步，之后按"故障 + 人工登记闭环"，不自动续跑（用户确认第四节）【迁移方案§2.3.11 第四节】
    /// </summary>
    public async Task OnCancelAsync(CancelMode mode) {
        if (_pending != null) { Progress(new VehicleTaskProgress(RmsId, _pending.RouteId, KernelTaskStatus.Cancelled, 0)); _pending = null; _via.Clear(); }
        if (!RouteActive) return;
        _cancelling = true;
        await DropWaitTaskAsync().ConfigureAwait(false);
        if (mode == CancelMode.Immediate && _task is { Kind: not DeviceTaskKind.Wait } && _stopping == null)
            await BeginStopAsync("Cancel", CanEStop ? "取消（急停）" : "取消（车不支持急停，等走完当前段）", sendEStop: CanEStop).ConfigureAwait(false);
        await AdvanceAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// shk：作废全部命令（E-10 ②′）：车型声明 AsyncInvalidateAck 时——作废待切换路线与在途问询、运动中发急停（车型声明 InstantStop 时；
    /// shk：否则不发，等车走完手上这段，T5），停稳证据成立后作废活动任务并发
    /// shk：CommandsInvalidated(同一请求号)；离线期间不发（上线后再发）。未声明时按立即取消处理（兼容口径）【迁移方案§2.3.11 第四节】
    /// </summary>
    public async Task OnInvalidateAsync(string requestId) {
        if ((_h.Model.Devices & DeviceCapabilities.AsyncInvalidateAck) == 0) { await OnCancelAsync(CancelMode.Immediate).ConfigureAwait(false); return; }
        _invalidateRequestId = requestId;
        _pending = null;
        _via.Clear();
        _cancelling = false;
        _askRoute = null;
        await DropWaitTaskAsync().ConfigureAwait(false);
        if (_task is { Kind: not DeviceTaskKind.Wait } && _stopping == null)
            await BeginStopAsync("Invalidate", CanEStop ? "作废全部命令（急停）" : "作废全部命令（车不支持急停，等走完当前段）", sendEStop: CanEStop).ConfigureAwait(false);
        await AdvanceAsync().ConfigureAwait(false);
    }

    // shk：Wait 任务不在车上执行，取消 / 作废时直接作废（车本来就停着）
    private async Task DropWaitTaskAsync() {
        if (_task is not { Kind: DeviceTaskKind.Wait } w) return;
        _task = null;
        await SaveTaskAsync(w with { Status = DeviceTaskStatus.Cancelled, FinishedUtc = Now }).ConfigureAwait(false);
    }

    /// <summary>shk：内核要终态（完成滞留 L5）：设备侧已执行完当前路线 → 再报一次 Completed</summary>
    public Task OnStatusReportRequestAsync() {
        if (_route is { } r && _completedRouteId == r.RouteId) Progress(new VehicleTaskProgress(RmsId, r.RouteId, KernelTaskStatus.Completed));
        _forcePosition = true;   // 下一帧把当前格再报一次（登记位置后车不动也能拿到确认位置）
        return Task.CompletedTask;
    }

    /// <summary>shk：内核主动推送许可（阻塞解除 / 预放行）</summary>
    public async Task OnPermitPushAsync(PermitPush p) {
        if (!RouteActive || _cancelling || _route!.RouteId != p.RouteId) return;
        int to = Math.Min(p.GrantedToStep, _route.LastStep);
        if (to > _permitted) _permitted = to;
        _lastAsk = DateTime.MinValue;
        await AdvanceAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// shk：原地取 / 放货（顶升 / 放下）：段 1 到取货点、段 2 到放货点后，业务桥接拿到"路线完成"再调用（用户确认 E-3：由网关加原地服务入口，内核不改）。
    /// shk：作用逻辑：只在车在线、停稳、位置已知、没有路线 / 待切换路线 / 活动任务 / 停车流程时执行；作为该车一条设备任务（先库后发、回执超时同号重发、
    /// shk：完成要停稳 + 顶升到位 / 落下），不向内核报路线进度（它不属于任何内核路线）；执行期间内核若下发新路线，排在它完成之后。
    /// shk：载货状态随车的状态帧经遥测进内核。结果经 tcs 交回调用方，不满足条件立即返回原因（调用方稍后重试）【迁移方案§2.3.12 E-3】
    /// </summary>
    public async Task StartServiceAsync(MoveKind kind, long? claim, TaskCompletionSource<VehicleServiceResult> tcs) {
        string? why = kind is not (MoveKind.PickUp or MoveKind.DropOff) ? $"不支持的原地动作 {kind}"
            : Opt.Shadow ? "Shadow 模式不下发"
            : _fenced ? "写权已被新实例接管"
            : _h.IsDisposing ? "网关正在关闭"
            : !_online ? "车不在线"
            : RouteActive || _pending != null ? "车有未完成路线"
            : _task != null || _service != null || _recovered != null ? "车有活动设备任务"
            : _stopping != null ? "车在停车流程中"
            : _cell is not int ? "车位置不明"
            : !Settled ? "车未停稳"
            : null;
        if (why != null) { tcs.TrySetResult(new VehicleServiceResult(false, why)); return; }
        // 托板已经在上位：再发顶升车会报异常；也不能据此当作取货完成（完成只认指令结果），交人处理
        if (kind == MoveKind.PickUp && _last?.PalletRaised == true) { tcs.TrySetResult(new VehicleServiceResult(false, "托板已在上位，不能再顶升", NeedManual: true)); return; }
        int cell = _cell!.Value;
        long id = _h.NextTaskId();
        var task = new DeviceTask(id, RmsId, DeviceTask.ServiceRouteId(RmsId, id, claim), 1, kind == MoveKind.PickUp ? DeviceTaskKind.PickUp : DeviceTaskKind.DropOff, 0, 0, cell, cell, _axis, DeviceTaskStatus.Sent, Now);
        int no = AllocateNextWireTaskNo();
        EncodedCommand enc;
        try {
            enc = await _h.Codec.EncodeAsync(RmsId, new VehicleCommand(kind == MoveKind.PickUp ? VehicleCommandKind.PickUp : VehicleCommandKind.DropOff, no, cell, cell, _axis, Loaded)).ConfigureAwait(false);
        } catch (Exception ex) {
            tcs.TrySetResult(new VehicleServiceResult(false, $"原地{(kind == MoveKind.PickUp ? "取货" : "放货")}不能编码：{ex.Message}"));
            return;
        }
        var t = task with { WireTaskNo = no, Payload = Convert.ToHexString(enc.Frame) };
        if (!await TrySaveNewAsync(t).ConfigureAwait(false)) { tcs.TrySetResult(new VehicleServiceResult(false, "设备任务落库失败，未下发")); return; }
        _service = (kind, t, tcs);
        _lastTaskNo = no;
        _sentAt = Now;
        _resend = 0;
        _staleWarned.Clear();
        _h.Log(RmsId, $"原地{(kind == MoveKind.PickUp ? "取货（顶升）" : "放货（放下）")}：任务 {no}，格 {cell}");
        await SendFrameAsync(enc.Frame).ConfigureAwait(false);
    }

    /// <summary>shk：结束原地服务（成功 / 失败）并清状态；当前活动任务不是它时忽略【迁移方案§2.3.12 E-3】</summary>
    private void EndService(long taskId, bool ok, string reason) {
        if (_service is not { } sv || sv.Task.TaskId != taskId) return;
        _service = null;
        sv.Tcs.TrySetResult(new VehicleServiceResult(ok, reason, ok && sv.Kind == MoveKind.PickUp && _last?.Load != LoadState.Loaded, NeedManual: !ok));
    }

    /// <summary>shk：重启对账：从库里取回的活动任务，等该车第一帧再判定（§2.3.11 第五节）</summary>
    public void Adopt(DeviceTask task) {
        _recovered = task;
        if (task.WireTaskNo is int n) _lastTaskNo = n;
    }

    // =====================================================================
    // shk：车的上报
    // =====================================================================

    /// <summary>
    /// shk：重新通告：下一帧按"刚上线"处理——再发一次上线、当前位置、遥测（不发离线事件）。作用逻辑：内核刚自动登记本车时，
    /// shk：上线和这一格的位置早在登记前就报过并被内核丢弃（未登记车的事件不收），车不动就不会再报，内核会一直等"首条确认位置"；
    /// shk：在本车邮箱里执行，与收帧串行，最多晚一帧【迁移方案§2.3.12 E-1】
    /// </summary>
    public Task ReannounceAsync() {
        _online = false;
        return Task.CompletedTask;
    }

    /// <summary>shk：连接断开：立即离线（不等超时）</summary>
    public Task OnDisconnectedAsync() {
        GoOffline("连接断开");
        return Task.CompletedTask;
    }

    /// <summary>shk：收到一帧原始字节（验收 / 模拟链路用）：解码后同 OnStatusAsync</summary>
    public Task OnFrameAsync(byte[] frame) {
        var s = _h.Codec.Decode(frame);
        return s == null ? Task.CompletedTask : OnStatusAsync(s);
    }

    /// <summary>
    /// shk：收到一帧规范化状态：上线 / 遥测 / 故障 / 位置 / 停稳证据 / 任务回执判定，然后推进执行（§2.3.11 第三节）。
    /// shk：生产上行由原程序 AutoReceiveTcpCommandHandler 经网关 PostStatus 投进本车邮箱
    /// </summary>
    public async Task OnStatusAsync(VehicleStatus s) {
        var now = Now;
        _lastFrameAt = now;
        _last = s;
        if (!_online) {
            _online = true;
            _forcePosition = true;
            _resend = 0;   // shk：T2：离线期间不重发也不计次，重新上线后重发次数从 0 计
            _progressAt = now;   // 断线期间车可能已经做完：无进展从连回来这一刻起算
            _h.RaiseOnline(new VehicleOnline(RmsId));
            SendTelemetry(force: true);
            var missed = _missed.ToList(); _missed.Clear();
            foreach (var p in missed) _h.RaiseProgress(p);
        }
        if (s.Load is { } l) _load = l;
        if (s.Battery is { } b) _battery = b;
        SendTelemetry(force: false);
        CheckFaults(s);
        CheckNotices(s);

        // shk：T6 进展：车在动、在任务中（Busy / 手动移动）或换了格都算有进展
        if (s.Moving || s.Run is VehicleRunState.Busy or VehicleRunState.ManualMoving || (s.Cell is int pc && pc != _cell)) _progressAt = now;

        // shk：位置：只采信条码（实时）；没扫到码不确认（逻辑坐标只作停稳兜底）
        if (s.Cell is int c && (c != _lastReportedCell || _forcePosition)) ReportPosition(c);
        if (s.Cell is int c2) _cell = c2;

        // shk：停稳证据：不在动、不在任务中、不在手动移动，且连续 SettleFrames 帧同一格
        int? still = !s.Moving && s.Run is not (VehicleRunState.Busy or VehicleRunState.ManualMoving)
            ? s.Cell ?? (_task?.WireTaskNo == s.TaskNo && s.TaskResult == VehicleTaskResult.Success ? s.LogicalCell : null)
            : null;
        // shk：只有周期状态帧（Seq ≠ 0，连接层已按报文号去重）才计入停稳帧数；任务回执帧（Seq = 0，不去重、可能连发）只能定基线格，
        // shk：不能凑帧数，保证"连续 SettleFrames 帧"是独立的周期采样；可选 MinSettleIntervalMs 再挡同一瞬间连发的两帧
        bool sample = s.Seq != 0 && (Opt.MinSettleIntervalMs <= 0 || now - _lastSettleSampleAt >= TimeSpan.FromMilliseconds(Opt.MinSettleIntervalMs));
        if (still == null) { _settleCell = null; _settleCount = 0; }
        else if (still != _settleCell) { _settleCell = still; _settleCount = s.Seq != 0 ? 1 : 0; if (s.Seq != 0) _lastSettleSampleAt = now; }
        else if (sample) { _settleCount++; _lastSettleSampleAt = now; }

        // shk：换层：车进过起始层梯格就记下（之后路线结束也不再按"没进轿厢"处理）
        if ((s.Cell ?? _settleCell) is int here && LiftOfCell(here) is int inLift) {
            if (_lift is { } lr0 && lr0.LiftId == inLift) lr0.Entered = true;
            else _liftHint.Add(inLift);
        }

        if (_recovered != null) await ReconcileRecoveredAsync(s).ConfigureAwait(false);
        else await OnTaskStatusAsync(s).ConfigureAwait(false);
        await AdvanceAsync().ConfigureAwait(false);
        PumpLift();
        ReportIdle(s);
    }

    /// <summary>
    /// 车是否真的空闲：就绪 / 充电中、不在动、无故障、连续 IdleFrames 帧停稳在同一条码格、车上没有未结束的任务（收到未完成 / 申请自恢复都算有）、
    /// AckTimeoutMs 内没给它发过帧（避免指令还在路上）。提升机格里一律不算：梯可能在动或不在本层，只能人工确认
    /// </summary>
    private bool IdleEvidence(VehicleStatus s) => IdleOnCar(s) && LiftOfCell(s.Cell!.Value) == null;

    /// <summary>同 IdleEvidence，但不排除提升机格（重启后核对轿厢里的车用）</summary>
    private bool IdleOnCar(VehicleStatus s) =>
        _online && !SendBlocked && !Opt.Shadow && !_liftRiding
        && s.Run is VehicleRunState.Ready or VehicleRunState.Charging && !s.Moving && !s.PalletFault && s.Faults.Count == 0
        && s.Cell is int c && _settleCell == c && _settleCount >= Math.Max(Opt.IdleFrames, Opt.SettleFrames)
        && (s.TaskNo == 0 || s.TaskResult is VehicleTaskResult.Success or VehicleTaskResult.Error)
        && Now - _lastSendAt > TimeSpan.FromMilliseconds(Opt.AckTimeoutMs);

    private void ReportIdle(VehicleStatus s) {
        // 换层没结束（等提升机、乘梯、正在写 6）或重启前的换层还没接上：不报空闲——
        // 内核收到空闲会登记位置、取消任务并放掉提升机租约，而车只是在等提升机，PLC 还锁着给本车。
        // 例外：等提升机时车自己故障过，内核已冻结它、这次换层接不下去，好了就照常报空闲，按"没进轿厢"收尾后重派
        if (_liftResume != null || (_lift != null && !_carFaulted) || !IdleEvidence(s)) { _idleReportAt = DateTime.MinValue; return; }
        var now = Now;
        if (now - _idleReportAt < TimeSpan.FromSeconds(1)) return;
        _idleReportAt = now;
        bool clean = _task == null && !RouteActive && _pending == null && _stopping == null && _recovered == null && _service == null && _invalidateRequestId == null;
        bool? carrying = s.PalletRaised == false ? false : s.PalletRaised == true && s.Load == LoadState.Loaded ? true : null;
        _h.RaiseIdleConfirmed(new VehicleIdleConfirmed(RmsId, s.Cell!.Value, clean, carrying, s.GoodsAbove == true));
    }

    private bool Settled => _settleCell != null && _settleCount >= Math.Max(1, Opt.SettleFrames);

    /// <summary>
    /// shk：停车流程的停稳证据。发了急停（车型声明 InstantStop）：停稳即可。没发急停（T5，车不支持急停）：车会把手上这段走完，只停稳不够
    /// shk：（车可能刚收到任务还没起步），还要车上这条任务已经结束——没下发到车上（无任务号 / Wait）、车报本任务完成或异常、
    /// shk：或一直没有回执且车报的是别的任务号（车没收到）。乘梯中一律不算：提升机还在带车走，停不下来
    /// </summary>
    private bool StopEvidence(VehicleStatus s) {
        if (!Settled || _liftRiding) return false;
        if (CanEStop || _task is null || _task.Kind == DeviceTaskKind.Wait || _task.WireTaskNo is not int no) return true;
        if (s.TaskNo == no) return s.TaskResult is VehicleTaskResult.Success or VehicleTaskResult.Error or VehicleTaskResult.Relocate;
        if (IdleEvidence(s)) return true;   // 车已回执过、现在却空闲且报别的任务号（如车重启过）：这条任务已不在车上
        return _task.Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Unknown && Now - _sentAt > TimeSpan.FromMilliseconds(Opt.AckTimeoutMs);
    }

    // shk：回执与完成判定（只认当前活动任务号；迟到 / 旧号丢弃并告警一次）
    private async Task OnTaskStatusAsync(VehicleStatus s) {
        if (_stopping != null) { if (StopEvidence(s)) await FinishStopAsync().ConfigureAwait(false); return; }
        if (_task is not { WireTaskNo: int no } t) return;
        if (s.TaskNo != no) {
            if (s.TaskNo != 0 && _staleWarned.Add(s.TaskNo) && _staleWarned.Count < 64)
                _h.Log(RmsId, $"任务号 {s.TaskNo} 不是当前活动任务 {no}（迟到 / 旧号），丢弃");
            return;
        }
        switch (s.TaskResult) {
            case VehicleTaskResult.Received:
            case VehicleTaskResult.Duplicate:   // shk：重复 = 车已有这条任务，同"收到"
                if (t.Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Unknown) { await SaveTaskAsync(t with { Status = DeviceTaskStatus.Accepted }).ConfigureAwait(false); _progressAt = Now; }
                break;
            case VehicleTaskResult.Success:
                if (t.Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Unknown) { await SaveTaskAsync(t with { Status = DeviceTaskStatus.Accepted }).ConfigureAwait(false); _progressAt = Now; }
                if (IsTaskDone(_task!, s)) await CompleteTaskAsync().ConfigureAwait(false);
                break;
            // 已报过故障、也等过停稳证据了：车读到码之前不再重走停车流程，否则每隔一个超时就重报一次同样的故障
            case VehicleTaskResult.Error or VehicleTaskResult.Relocate when t.Status == DeviceTaskStatus.Unknown && !RouteActive && !Settled:
                break;
            case VehicleTaskResult.Error:
                await BeginStopAsync("Fail", $"车报任务异常（taskResult {s.RawTaskResult}）", sendEStop: false, faultCode: "TaskError").ConfigureAwait(false);
                break;
            case VehicleTaskResult.Relocate:
                // shk：定位异常申请自恢复：首版只上报故障，人工确认回退距离后由 SendSelfRecoverAsync 下发（用户确认 D-9）
                await BeginStopAsync("Fail", "定位异常，申请自恢复", sendEStop: false, faultCode: "Relocate").ConfigureAwait(false);
                break;
        }
    }

    // shk：完成证据：行驶 / 设置坐标 = 停稳在终点格；顶升 = 停稳且顶升在上位；放下 = 停稳且顶升在下位
    private bool IsTaskDone(DeviceTask t, VehicleStatus s) {
        if (!Settled) return false;
        return t.Kind switch {
            DeviceTaskKind.Straight or DeviceTaskKind.InPlace => _settleCell == t.ToCell,
            DeviceTaskKind.PickUp => s.PalletRaised == true,
            DeviceTaskKind.DropOff => s.PalletRaised == false,
            _ => false,
        };
    }

    // =====================================================================
    // shk：定时（回执超时重发、离线、Wait 计时、停稳超时、遥测）
    // =====================================================================

    public async Task OnTickAsync() {
        var now = Now;
        if (_online && now - _lastFrameAt > TimeSpan.FromMilliseconds(Opt.OfflineMs)) GoOffline($"连续 {(now - _lastFrameAt).TotalMilliseconds:0} ms 无有效帧");

        // shk：T7：限频补写落库失败的设备任务状态
        if (_unsaved.Count > 0 && now >= _retryAt) await FlushUnsavedAsync().ConfigureAwait(false);

        // shk：写权被接管 / 网关正在关闭：不再重发、不再判无进展 / 停稳超时（旧实例不产生误导性故障，交新会话对账）
        if (SendBlocked) return;

        // shk：回执超时：同号原样重发，最多 MaxResend 次；用尽 → Unknown + 故障，不自动换号再发（用户确认第四节 / D-7）。
        // shk：发送门控：停车流程中不重发原运动命令（T1）；离线时不发也不计次，回执计时顺延到重新上线（T2）
        if (_task is { Status: DeviceTaskStatus.Sent, Payload: { } hex } t) {
            if (!_online) _sentAt = now;
            else if (_stopping == null && now - _sentAt > TimeSpan.FromMilliseconds(Opt.AckTimeoutMs)) {
                if (_resend < Opt.MaxResend) {
                    _resend++;
                    _sentAt = now;
                    _h.Warn(RmsId, $"任务 {t.WireTaskNo} 回执超时，第 {_resend} 次同号重发");
                    await SendFrameAsync(Convert.FromHexString(hex)).ConfigureAwait(false);
                } else {
                    await SaveTaskAsync(t with { Status = DeviceTaskStatus.Unknown }).ConfigureAwait(false);
                    Fault("SendUnknown", $"任务 {t.WireTaskNo} 重发 {Opt.MaxResend} 次仍无回执，结果不明，需人工确认");
                    EndService(t.TaskId, false, "回执不明，需人工确认");   // shk：原地服务结果不明 → 失败交回（活动任务保留，等人工）【迁移方案§2.3.12 E-3】
                }
            }
        }

        // shk：T6 无进展：车已回执（Accepted）却停着不动、不在任务中、也不报完成，超过 NoProgressMs → 报故障、任务标 Unknown（不重发、不换号，交人工）
        if (Opt.NoProgressMs > 0 && _task is { Status: DeviceTaskStatus.Accepted, Kind: not DeviceTaskKind.Wait } a && _online && _stopping == null && !_liftRiding
            && now - _progressAt > TimeSpan.FromMilliseconds(Opt.NoProgressMs)) {
            await SaveTaskAsync(a with { Status = DeviceTaskStatus.Unknown }).ConfigureAwait(false);
            Fault("NoProgress", $"任务 {a.WireTaskNo} 车已回执但 {(now - _progressAt).TotalSeconds:0} 秒无进展（不动、不在任务中、未报完成），结果不明，需人工确认");
            EndService(a.TaskId, false, "无进展，结果不明，需人工确认");
        }

        // shk：Wait 任务本地计时到点
        if (_task is { Kind: DeviceTaskKind.Wait } && now >= _waitUntil && _stopping == null) await CompleteTaskAsync().ConfigureAwait(false);

        // shk：停稳证据超时：报"停稳步不明"，交人工登记（乘梯中不计：提升机带车走时停不下来，乘梯结束后重新起算）
        if (_stopping != null && !_liftRiding && now - _stopBeganAt > TimeSpan.FromMilliseconds(Opt.StopEvidenceTimeoutMs)) {
            Fault("StopUnknown", $"{_stopReason}后 {Opt.StopEvidenceTimeoutMs} ms 内没有停稳证据，停稳步不明");
            await FinishStopAsync(withStep: false, evidence: false).ConfigureAwait(false);
        }

        SendTelemetry(force: false);
        await AdvanceAsync().ConfigureAwait(false);
        PumpLift();
    }

    private void GoOffline(string why) {
        if (!_online) return;
        _online = false;
        _settleCell = null; _settleCount = 0;
        _h.Warn(RmsId, $"离线：{why}");
        _h.RaiseOffline(new VehicleOffline(RmsId));
    }

    // =====================================================================
    // shk：推进：收尾取消 → 切换路线 → 问许可 → 下发下一段
    // =====================================================================

    private async Task AdvanceAsync() {
        if (Opt.Shadow) return;
        for (int guard = 0; guard < 32; guard++) {
            if (_invalidateRequestId != null && _task == null && _stopping == null && _recovered == null) {   // 重启前的任务没对完账：车可能还在走，不能确认已作废
                if (!_online) return;   // shk：离线期间不发确认，上线后再发
                TryAckInvalidate();
                continue;
            }
            if (FinishCancelIfStopped()) continue;
            if (_stopping != null || _recovered != null) return;
            if (TrySwitchPending()) continue;
            MaybeAskPermit();
            if (!RouteActive || _task != null || _cancelling || !_online) return;
            if (_exec >= _permitted) return;
            if (SendBlocked || Now < _retryAt || _unsaved.Count > 0) return;   // shk：T7：写权被接管、网关正在关闭、或有落库失败待补写的状态时不发新任务
            // shk：车停在任务边界、许可还够不到这条直线的自然终点且问询在途 → 先等问询结果，让这条任务尽量长（任务发出后不能延长）
            if (_asking && _permitted < DeviceTaskSplitter.Next(_route!, _exec, _route!.LastStep).ToStep) return;
            if (!await SendNextTaskAsync().ConfigureAwait(false)) return;
        }
    }

    private void TryAckInvalidate() {
        var req = _invalidateRequestId!;
        _invalidateRequestId = null;
        _done = true; _cancelling = false; _pending = null; _via.Clear(); _askRoute = null;
        _h.RaiseInvalidated(new VehicleCommandsInvalidated(RmsId, req, true, Cell: _settleCell ?? _cell));
    }

    // shk：取消收尾：收到过取消且车停在任务边界 → 报 Cancelled(停稳步 = 已执行步)，路线终结
    private bool FinishCancelIfStopped() {
        if (!RouteActive || !_cancelling || _task != null || _stopping != null) return false;
        _done = true;
        _cancelling = false;
        Progress(new VehicleTaskProgress(RmsId, _route!.RouteId, KernelTaskStatus.Cancelled, _exec));
        return true;
    }

    // shk：切换到待执行的新路线：车停在任务边界、旧路线已许可步走完（或旧路线已结束）；新路线第 0 步必须是车所在格。中间有还没走的路线，先走它
    private bool TrySwitchPending() {
        if (_pending == null || _task != null) return false;
        bool oldActive = RouteActive;
        if (oldActive && _exec < _permitted) return false;
        bool mid = _via.TryDequeue(out var via);
        var next = mid ? via.Route : _pending;
        if (!mid) _pending = null;
        int? here = oldActive ? _route!.Poses[_exec].CellIdx : _cell;
        if (next.Poses.Count == 0 || here == null || next.Poses[0].CellIdx != here) {
            // shk：改路停稳证据：先报旧路线 Cancelled(停稳步)，再报新路线 Rejected（与 SimulatedFleet 一致）
            if (mid) { next = _pending; _pending = null; _via.Clear(); }
            if (oldActive) { _done = true; Progress(new VehicleTaskProgress(RmsId, _route!.RouteId, KernelTaskStatus.Cancelled, _exec, "新路线起点不符，停在旧路线此步")); }
            Progress(new VehicleTaskProgress(RmsId, next.RouteId, KernelTaskStatus.Rejected, null, here == null ? "车位置未知（尚未收到条码位置）" : "起点不符"));
            return true;
        }
        _route = next;
        _done = false;
        _exec = 0;
        _permitted = mid ? via.To : 0;
        _cancelling = false;
        _executingReported = false;
        _taskSeq = 0;
        _askRoute = null;
        _lastAsk = DateTime.MinValue;
        _lastAskFull = true;
        _axis = next.Poses[0].Axis;
        if (next.LastStep == 0) { _done = true; Completed(next.RouteId); }
        return true;
    }

    // shk：问许可（与 SimulatedFleet 同一口径）：每车最多一个在途问询；没拿到推进按 PermitRetryMs 节流；结果投回本车邮箱合并
    private void MaybeAskPermit() {
        var route = _route;
        if (_h.Permits == null || route == null || _done || !_online || _asking || _pending != null || _cancelling) return;
        if (_permitted >= route.LastStep) return;
        bool beforeTask = _task == null && _exec < route.LastStep && _permitted < DeviceTaskSplitter.Next(route, _exec, route.LastStep).ToStep;
        if (!beforeTask && _permitted - _exec > 0) return;
        var now = Now;
        if (!_lastAskFull && now - _lastAsk < TimeSpan.FromMilliseconds(Opt.PermitRetryMs)) return;
        int from = _permitted + 1;
        int end = ChooseSegmentEnd(route, from);
        _lastAsk = now;
        _asking = true;
        _askRoute = route;
        Task<SegmentPermitResult> ask;
        try { ask = _h.Permits.RequestPermitAsync(RmsId, route.RouteId, from, end); }
        catch (Exception ex) { _asking = false; _askRoute = null; _lastAskFull = false; _h.Warn(RmsId, $"问许可异常：{ex.Message}"); return; }
        _h.PostWhenDone(RmsId, ask, () => OnPermitResultAsync(route, ask));
    }

    private async Task OnPermitResultAsync(Route askedFor, Task<SegmentPermitResult> t) {
        _asking = false;
        var askRoute = _askRoute;
        _askRoute = null;
        SegmentPermitResult? r;
        try { r = await t.ConfigureAwait(false); }
        catch { r = null; }   // shk：取走异常，视为 Hold
        if (!RouteActive || !ReferenceEquals(_route, askedFor) || !ReferenceEquals(askRoute, askedFor)) { await AdvanceAsync().ConfigureAwait(false); return; }
        int? to = r switch { SegmentPermitResult.Grant g => g.ToStep, SegmentPermitResult.Truncated tr => tr.ToStep, _ => null };
        bool progressed = false;
        if (to is int v && Math.Min(v, _route!.LastStep) > _permitted) { _permitted = Math.Min(v, _route.LastStep); progressed = true; }
        _lastAskFull = progressed && r is SegmentPermitResult.Grant;
        await AdvanceAsync().ConfigureAwait(false);
    }

    // shk：选段尾：一直问到这条直线的自然终点（下一个拐点拐出后的第一个合法停点），没有拐点问到终点（SimulatedFleet 评审第 2 条）
    private int ChooseSegmentEnd(Route route, int from) {
        int last = route.LastStep;
        for (int t = from; t <= last; t++) {
            if (route.Actions[t]?.Kind != MoveKind.Turn90) continue;
            for (int s = t; s < last; s++) if (IsLegalStop(route, s)) return s;
            return last;
        }
        return last;
    }

    private bool IsLegalStop(Route route, int step) {
        if (step >= route.LastStep) return true;
        if (route.LegalStops is { } ls && step >= 0 && step < ls.Count) return ls[step];
        return !_h.Map.Cells[route.Poses[step].CellIdx].NoStop;
    }

    // =====================================================================
    // shk：下发
    // =====================================================================

    /// <summary>
    /// shk：车停在任务边界：在已许可范围内切出下一段 → 先落库（Sent）→ 再发帧（先库后发；落库失败不发）。每次只发一段（§2.3.11 第四节）
    /// </summary>
    private async Task<bool> SendNextTaskAsync() {
        if (_liftResume != null) return false;   // shk：重启前的换层还没接上：不动车
        var route = _route!;
        var (kind, to) = DeviceTaskSplitter.Next(route, _exec, _permitted);
        if (kind == DeviceTaskKind.Straight && Opt.MaxSegmentCells > 0 && to - _exec > Opt.MaxSegmentCells) {
            // shk：单段格数上限：在上限内取最远合法停点切开
            int cut = _exec + Opt.MaxSegmentCells;
            while (cut > _exec + 1 && !IsLegalStop(route, cut)) cut--;
            to = cut;
        }
        var now = Now;
        int from = route.Poses[_exec].CellIdx;

        // shk：换层进车分两段（docs/提升机换层重构设计.md 第四节第 2~4 步）：这段要驶入起始层梯格时，
        // shk：  车还没到梯前一格（层间线）→ 这段只发到梯前一格，停下；
        // shk：  已停在梯前一格 → 等进车门控（取车完成先应答；空闲 + 无物 + 到位 + 允许进车），满足才发驶入提升机这段。
        if (kind == DeviceTaskKind.Straight && RideStepOf(route, _exec) is int ride && ride - 1 > _exec && to >= ride - 1) {
            if (_lift is not { } lr || lr.RouteId != route.RouteId) {
                if (_h.Lift == null || _h.LiftLog == null) return await FailNoLiftAsync(route).ConfigureAwait(false);
                return false;   // shk：换层还没开始（等提升机租约 / 建指令组），先不往梯口走
            }
            if (ride - 2 > _exec) to = Math.Min(to, ride - 2);   // shk：先到层间线停下
            else if (lr.Phase != LiftPhase.EntryReady) { RequestLiftEntry(lr); return false; }
        }
        // 最后一道拦截：只有本次换层、进车门控已满足，才许开进提升机格；别的任何路线（让路、人工移车）经过或停到提升机格都不发
        if (kind == DeviceTaskKind.Straight)
            for (int s = _exec + 1; s <= to; s++) {
                if (LiftOfCell(route.Poses[s].CellIdx) == null || LiftOfCell(from) != null) continue;
                if (_lift is { Phase: LiftPhase.EntryReady } ok && ok.RouteId == route.RouteId && s == ok.RideStep - 1) continue;
                Fault("LiftCellBlocked", $"路线 {route.RouteId} 要开进提升机格 {route.Poses[s].CellIdx}，但不是换层，已拦下");
                _done = true;
                Progress(new VehicleTaskProgress(RmsId, route.RouteId, KernelTaskStatus.Failed, _exec, "不是换层，不许开进提升机格"));
                return false;
            }
        var act = route.Actions[to];
        int toCell = route.Poses[to].CellIdx;
        // shk：重启后接着换层、车已在目标层轿厢里：重新确认出车门控后才驶出
        if (_lift is { Resumed: true } rl && rl.Phase != LiftPhase.ExitReady && act?.Kind != MoveKind.ChangeLayer && LiftOfCell(from) == rl.LiftId) return false;

        // shk：T7：上次这一段落库失败（提交结果不明）→ 沿用原 TaskId 重试（按 TaskId 幂等写），不换新号盲插
        long taskId = _retryNew is { } rn && rn.RouteId == route.RouteId && rn.FromStep == _exec && rn.ToStep == to && rn.Kind == kind ? rn.TaskId : _h.NextTaskId();
        var task = new DeviceTask(taskId, RmsId, route.RouteId, _taskSeq + 1, kind, _exec, to, from, toCell, route.Poses[to].Axis, DeviceTaskStatus.Sent, now);

        if (kind == DeviceTaskKind.Wait) {
            if (!await TrySaveNewAsync(task).ConfigureAwait(false)) return false;
            _waitUntil = now + TimeSpan.FromMilliseconds(_h.Map.TickMs * (to - _exec));   // shk：Wait 不发车，本地计时（1 步 = 1 拍）
            return true;
        }

        if (act?.Kind == MoveKind.ChangeLayer) return await StartLiftAsync(task).ConfigureAwait(false);

        var cmdKind = kind == DeviceTaskKind.Straight ? VehicleCommandKind.Move
            : act?.Kind == MoveKind.PickUp ? VehicleCommandKind.PickUp
            : act?.Kind == MoveKind.DropOff ? VehicleCommandKind.DropOff
            : throw new InvalidOperationException($"第 {to} 步动作 {act?.Kind} 不能下发");
        return await EncodeSaveSendAsync(task, new VehicleCommand(cmdKind, 0, from, toCell, task.Axis, Loaded)).ConfigureAwait(false);
    }

    /// <summary>
    /// shk：取下一个协议任务号（1～255 循环），并避开车当前正在上报的任务号：协议只回 1 字节任务号，新号若等于车上残留的旧号
    /// shk（无活动任务重启后从 1 发号、255 回绕），车上一帧旧的"该号完成"就会被误判成新任务完成。发号前车一定已上线（_last 必有），
    /// shk：且 TCP 帧有序，避开当前上报号后，之后再出现的该号回执只能来自本次下发
    /// </summary>
    private int AllocateNextWireTaskNo() {
        int no = _h.Codec.NextTaskNo(_lastTaskNo);
        if (_last is { TaskNo: > 0 } ls && no == ls.TaskNo) {
            int skipped = no;
            no = _h.Codec.NextTaskNo(no);
            _h.Log(RmsId, $"任务号 {skipped} 与车当前上报的任务号相同，跳过改用 {no}");
        }
        return no;
    }

    // shk：编码（取下一任务号）→ 落库 → 发帧；编码失败 = 段不合协议：报失败、停在原地，不重试
    private async Task<bool> EncodeSaveSendAsync(DeviceTask task, VehicleCommand cmd) {
        int no = AllocateNextWireTaskNo();
        EncodedCommand enc;
        try { enc = await _h.Codec.EncodeAsync(RmsId, cmd with { TaskNo = no }).ConfigureAwait(false); }
        catch (Exception ex) {
            Fault("EncodeError", $"路线 {task.RouteId} 第 {task.FromStep}～{task.ToStep} 步不能编码下发：{ex.Message}");
            _done = true;
            Progress(new VehicleTaskProgress(RmsId, task.RouteId, KernelTaskStatus.Failed, _exec, "段不合协议：" + ex.Message));
            return false;
        }
        foreach (var w in enc.Warnings) _h.Warn(RmsId, w);
        var t = task with { WireTaskNo = no, Payload = Convert.ToHexString(enc.Frame) };
        if (!await TrySaveNewAsync(t).ConfigureAwait(false)) return false;
        _lastTaskNo = no;
        _sentAt = Now;
        _resend = 0;
        _staleWarned.Clear();
        if (!_executingReported) { _executingReported = true; Progress(new VehicleTaskProgress(RmsId, task.RouteId, KernelTaskStatus.Executing)); }
        await SendFrameAsync(enc.Frame).ConfigureAwait(false);
        return true;
    }

    // shk：新任务落库；失败不发、稍后重试（先库后发）。T7：失败可能是"已提交但结果不明"，记下这条任务，同一段重试沿用原 TaskId
    private async Task<bool> TrySaveNewAsync(DeviceTask t) {
        try { await _h.Store.SaveAsync(t).ConfigureAwait(false); }
        catch (KernelWriterFencedException ex) { OnFenced(ex); return false; }
        catch (Exception ex) {
            _retryNew = t;
            _retryAt = Now + TimeSpan.FromMilliseconds(Opt.PermitRetryMs);
            _h.Warn(RmsId, $"设备任务落库失败，不下发，稍后按原任务号 {t.TaskId} 重试：{ex.Message}");
            return false;
        }
        if (_retryNew?.TaskId == t.TaskId) _retryNew = null;
        _task = t;
        _taskSeq = t.Seq;
        return true;
    }

    /// <summary>
    /// shk：状态落库。T7：失败不再只记日志——按 TaskId 记下补写义务（同一任务只留最新状态，旧状态不会覆盖终态），限频补写、首次报故障；
    /// shk：补写成功前不发新任务（AdvanceAsync 门控）。内存照改；进程重启时以库里的旧状态取回，按第一帧对账
    /// </summary>
    private async Task SaveTaskAsync(DeviceTask t) {
        try {
            await _h.Store.SaveAsync(t).ConfigureAwait(false);
            // shk：待补写的是终态而本次写的是非终态时保留补写义务（之后补写终态覆盖回来），其余清掉
            if (!(_unsaved.TryGetValue(t.TaskId, out var pend) && IsFinal(pend.Status) && !IsFinal(t.Status))) _unsaved.Remove(t.TaskId);
        } catch (KernelWriterFencedException ex) {
            OnFenced(ex);
        } catch (Exception ex) {
            bool first = _unsaved.Count == 0;
            // shk：已记下的终态（完成 / 取消）不被滞后的非终态覆盖
            if (!(_unsaved.TryGetValue(t.TaskId, out var old) && IsFinal(old.Status) && !IsFinal(t.Status))) _unsaved[t.TaskId] = t;
            _retryAt = Now + TimeSpan.FromMilliseconds(Opt.PermitRetryMs);
            _h.Warn(RmsId, $"设备任务 {t.TaskId} 状态 {t.Status} 落库失败，稍后补写，补写成功前不发新任务：{ex.Message}");
            if (first) Fault("PersistFailed", $"设备任务 {t.TaskId} 状态 {t.Status} 落库失败，正在补写；补写成功前本车不发新任务");
        }
        if (_task?.TaskId == t.TaskId) _task = t;
    }

    private static bool IsFinal(DeviceTaskStatus s) => s is DeviceTaskStatus.Completed or DeviceTaskStatus.Cancelled;

    /// <summary>shk：网关关闭前最后一项：未被接管时把落库失败的设备任务状态再补写一次（失败只记日志，交重启对账兜底）</summary>
    public Task FlushOnShutdownAsync() => _fenced || _unsaved.Count == 0 ? Task.CompletedTask : FlushUnsavedAsync();

    // shk：T7：补写落库失败的设备任务状态（定时器按 PermitRetryMs 限频调用）
    private async Task FlushUnsavedAsync() {
        foreach (var t in _unsaved.Values.ToList()) {
            try { await _h.Store.SaveAsync(t).ConfigureAwait(false); _unsaved.Remove(t.TaskId); }
            catch (KernelWriterFencedException ex) { OnFenced(ex); return; }
            catch (Exception ex) { _retryAt = Now + TimeSpan.FromMilliseconds(Opt.PermitRetryMs); _h.Warn(RmsId, $"补写设备任务 {t.TaskId} 仍失败：{ex.Message}"); return; }
        }
        _h.Log(RmsId, "落库失败的设备任务状态已补写完成");
    }

    // shk：T7：台账按写权令牌拒写 = 新会话已接管，重试永远不会成功：丢掉补写义务和待重试任务，只记一次日志，之后不再发新任务【TCP车辆链路补齐方案 T7】
    private void OnFenced(KernelWriterFencedException ex) {
        _unsaved.Clear();
        _retryNew = null;
        if (_fenced) return;
        _fenced = true;
        _h.Warn(RmsId, $"写权已被新实例接管，放弃设备任务补写，本实例不再发新任务：{ex.Message}");
    }

    // shk：发送口栅栏：写权被新会话接管（_fenced）或网关正在关闭时一律不发；链路已封口（ObjectDisposedException）只记一次说明，不当成"回执超时后重发"
    private bool SendBlocked => _fenced || _h.IsDisposing;

    private async Task SendFrameAsync(byte[] frame) {
        if (SendBlocked) { _h.Log(RmsId, "本实例已被接管或网关正在关闭，不发帧"); return; }
        _lastSendAt = Now;
        try { await _h.Link.SendAsync(RmsId, frame).ConfigureAwait(false); }
        catch (ObjectDisposedException ex) { _h.Log(RmsId, $"链路已封口，不发帧：{ex.Message}"); }
        catch (Exception ex) { _h.Warn(RmsId, $"发帧失败（回执超时后同号重发）：{ex.Message}"); }
    }

    // =====================================================================
    // shk：换层（2026-12-18 重构，docs/提升机换层重构设计.md 第四～八节）：
    // shk：  1 路线有乘梯、拿到第 1 步许可（规划在第 1 步声明了提升机需求 = 已占住提升机租约）→ 建换层指令组（T_DEVICE_TASK 4 行）并下发取车（提升机等车）；
    // shk：  2 车开到起始层层间线（梯前一格）停下；3 等进车门控；4 驶入梯格停稳 → 写 5 + 送车；5 等出车门控；
    // shk：  6 发"设置坐标"、驶出，停稳在梯格和层间线格以外（或路线已结束）→ 写 6、删指令组、报换层结束（内核随即释放提升机租约）。
    // shk：没有超时：等待类单步只随取消结束；提升机故障 → 当前行标故障、报警，1 秒后再等（人工复位 / 重发后继续）；写失败 → 行标故障，等人工重发。
    // shk：路线在车进轿厢前结束（取消 / 失败）→ 车停稳在梯格外就写 6 解锁。车在轿厢里不自动处理，交人工。
    // =====================================================================

    private enum LiftPhase { Starting, Pickup, EntryReady, InCabin, ExitReady, Finishing, Stuck }

    /// <summary>shk：一次换层的执行状态（只在本车邮箱里读写）</summary>
    private sealed class LiftRun {
        public required string RouteId;
        public required int LiftId;
        public required int RideStep;       // shk：换层动作所在步：Poses[RideStep - 1] = 起始层梯格，Poses[RideStep] = 目标层梯格
        public required int FromLayer;
        public required int ToLayer;
        public required CancellationTokenSource Cts;
        public LiftTaskGroup? Group;
        public LiftPhase Phase = LiftPhase.Starting;
        public bool Busy;                   // shk：有一个提升机单步 / 台账写在途
        public bool Entered;                // shk：车进过起始层梯格
        public bool SendIssued;             // shk：写 5 + 送车已做过（成功或失败），之后只等出车
        public DateTime RetryAt;            // shk：故障后下次再等的时刻
        public string? LastNote;            // shk：最近一次标到行上的故障说明（同一说明不重复写）
        public bool Resumed;                // shk：重启后接着做的（沿用原组号、原任务号）
        public bool SendAlready;            // shk：重启前已写过 5 + 送车：不再写，只等出车
    }

    /// <summary>shk：路线里 from 之后的第一个换层动作所在步；没有返回 null</summary>
    private static int? RideStepOf(Route route, int from) {
        for (int k = Math.Max(1, from + 1); k <= route.LastStep; k++)
            if (route.Actions[k]?.Kind == MoveKind.ChangeLayer) return k;
        return null;
    }

    // shk：有乘梯的路线却没接提升机服务：本条路线按失败结束（KernelSessionFactory 在没接上时已不允许换层，正常走不到）
    private Task<bool> FailNoLiftAsync(Route route) {
        Fault("LiftUnavailable", "提升机服务未接入，换层段不能执行");
        _done = true;
        Progress(new VehicleTaskProgress(RmsId, route.RouteId, KernelTaskStatus.Failed, _exec, "换层失败：提升机不可用"));
        return Task.FromResult(false);
    }

    /// <summary>shk：推进换层：开始（建组 + 取车）、出车门控重等、离开层间线后写 6。在收帧、定时器、单步结果之后调用</summary>
    private void PumpLift() {
        if (_h.Lift == null || _h.LiftLog == null || SendBlocked) return;
        if (_liftResume != null) { PumpLiftResume(); return; }
        if (_lift == null) { MaybeStartLift(); if (_lift == null) ReleaseHintedLifts(); return; }
        var lr = _lift;
        if (lr.Busy) {
            // shk：路线在车进轿厢前结束（取消 / 失败）而等进车门控在途：取消等待，停稳后按"没进轿厢"写 6
            if (lr.Phase == LiftPhase.Pickup && (!RouteActive || _route!.RouteId != lr.RouteId)) lr.Cts.Cancel();
            return;
        }
        if (lr.Phase is LiftPhase.Stuck or LiftPhase.Finishing) return;
        if (lr.Phase == LiftPhase.InCabin && lr.SendIssued && Now >= lr.RetryAt) { RequestLiftExit(lr); return; }
        TryFinishLift(lr);
    }

    // shk：兜底：没有换层记录却可能占着提升机（见 _liftHint）——车停稳在梯格外、没有待做的换层 → 报换层结束（不写 6：没发过取车）
    private void ReleaseHintedLifts() {
        if (RouteActive && RideStepOf(_route!, _exec) is int ride && LiftIdOf(_route!.Poses[ride - 1].CellIdx, _route.Poses[ride].CellIdx) is int planned) _liftHint.Add(planned);
        if (_liftHint.Count == 0 || _stopping != null || !Settled || _settleCell is not int sc || LiftOfCell(sc) != null) return;
        if (RouteActive && RideStepOf(_route!, _exec) != null || _pending != null) return;
        foreach (var id in _liftHint) _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, id));
        _liftHint.Clear();
    }

    // shk：第 1 步：路线有乘梯且已拿到第 1 步许可（提升机租约已占住）→ 建换层指令组，下发取车；路线从轿厢里起步时不取车，直接进入"可进车"
    private void MaybeStartLift() {
        if (!RouteActive || _cancelling || _stopping != null || !_online || _permitted < 1) return;
        var route = _route!;
        if (RideStepOf(route, _exec) is not int ride) return;
        int fromCell = route.Poses[ride - 1].CellIdx, toCell = route.Poses[ride].CellIdx;
        if (LiftIdOf(fromCell, toCell) is not int liftId) {
            Fault("LiftUnavailable", $"格 {fromCell}→{toCell} 不属于同一提升机");
            _done = true;
            Progress(new VehicleTaskProgress(RmsId, route.RouteId, KernelTaskStatus.Failed, _exec, "换层失败：换层段不属于同一提升机"));
            return;
        }
        var lr = new LiftRun {
            RouteId = route.RouteId, LiftId = liftId, RideStep = ride,
            FromLayer = _h.Map.LayerOf(fromCell), ToLayer = _h.Map.LayerOf(toCell),
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_h.ShutdownToken), Busy = true,
        };
        bool inCabin = ride - 1 <= _exec;   // shk：车已在起始层梯格（路线从轿厢里起步）
        _lift = lr;
        _h.Log(RmsId, $"换层开始：提升机 {liftId}，{lr.FromLayer} 层 → {lr.ToLayer} 层{(inCabin ? "（车已在轿厢里，不取车）" : "，下发取车")}");
        var log = _h.LiftLog!; var ct = lr.Cts.Token;
        var start = Task.Run(async () => {
            var g = await log.CreateAsync(RmsId, liftId, lr.FromLayer, lr.ToLayer, ct).ConfigureAwait(false);
            if (inCabin) {
                await log.MarkAsync(g, LiftStep.Pickup, LiftStepState.Done, "车已在轿厢里，不取车", ct).ConfigureAwait(false);
                await log.MarkAsync(g, LiftStep.Enter, LiftStepState.Done, null, ct).ConfigureAwait(false);
                return (g, new LiftStepResult(true));
            }
            return (g, await SendPickupAsync(lr, g, ct).ConfigureAwait(false));
        });
        _h.PostWhenDone(RmsId, start, async () => {
            lr.Busy = false;
            if (start.IsFaulted || start.IsCanceled) {
                // shk：指令组都没建起来（写库失败）：取车没发，提升机没锁；本条路线按失败结束，报换层结束让内核放开提升机
                if (ReferenceEquals(_lift, lr)) _lift = null;
                _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, liftId));
                if (RouteActive && _route!.RouteId == lr.RouteId) {
                    Fault("LiftLogFailed", $"换层指令组建不起来，换层不执行：{start.Exception?.GetBaseException().Message ?? "已取消"}");
                    _done = true;
                    Progress(new VehicleTaskProgress(RmsId, lr.RouteId, KernelTaskStatus.Failed, _exec, "换层失败：换层指令组建不起来"));
                }
                await AdvanceAsync().ConfigureAwait(false);
                return;
            }
            var (g, r) = start.Result;
            lr.Group = g;
            if (inCabin) { lr.Entered = true; lr.Phase = LiftPhase.EntryReady; }
            else {
                lr.Phase = LiftPhase.Pickup;
                if (!r.Ok) LiftFault(lr, LiftStep.Pickup, $"取车下发失败：{r.Reason}（请在任务中心重发）");
            }
            if (ReferenceEquals(_lift, lr)) await AdvanceAsync().ConfigureAwait(false);
            PumpLift();
        });
    }

    // shk：下发取车，写成功后把取车行标进行中（重启后据此知道命令发过；标不上只告警，重启时还有 PLC 当前任务号可核对）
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

    // shk：第 3 步：车停在层间线 → 等进车门控（取车完成先应答）；故障标行、1 秒后再等
    private void RequestLiftEntry(LiftRun lr) {
        if (lr.Busy || lr.Group is not { } g || lr.Phase != LiftPhase.Pickup || Now < lr.RetryAt) return;
        lr.Busy = true;
        var wait = _h.Lift!.WaitEntryReadyAsync(lr.LiftId, g.PickupTaskNo, lr.Cts.Token);
        _h.PostWhenDone(RmsId, wait, async () => {
            lr.Busy = false;
            if (!ReferenceEquals(_lift, lr) || lr.Cts.IsCancellationRequested) return;
            var r = wait.IsCompletedSuccessfully ? wait.Result : new LiftStepResult(false, wait.Exception?.GetBaseException().Message);
            if (!r.Ok) { LiftFault(lr, LiftStep.Pickup, r.Reason); lr.RetryAt = Now + TimeSpan.FromSeconds(1); return; }
            lr.Phase = LiftPhase.EntryReady; lr.LastNote = null;
            MarkLift(lr, LiftStep.Pickup, LiftStepState.Done);
            MarkLift(lr, LiftStep.Enter, LiftStepState.Running);
            _h.Log(RmsId, $"提升机 {lr.LiftId} 进车门控满足，车驶入提升机");
            await AdvanceAsync().ConfigureAwait(false);
        });
    }

    // shk：第 4 步：车停稳在起始层梯格（换层段）→ 写 5 + 送车（失败标行，等人工重发，不自动再写），然后等出车门控
    private async Task<bool> StartLiftAsync(DeviceTask task) {
        if (_lift is not { } lr || lr.RouteId != task.RouteId || lr.Group is not { } g || lr.Phase != LiftPhase.EntryReady || lr.Busy) {
            if (_h.Lift == null || _h.LiftLog == null) return await FailNoLiftAsync(_route!).ConfigureAwait(false);
            return false;   // shk：换层还没走到"可进车"（建组 / 取车在途）：先等
        }
        if (!await TrySaveNewAsync(task).ConfigureAwait(false)) return false;
        _liftRiding = true;
        lr.Entered = true;
        lr.Phase = LiftPhase.InCabin;
        lr.Busy = true;
        if (!_executingReported) { _executingReported = true; Progress(new VehicleTaskProgress(RmsId, task.RouteId, KernelTaskStatus.Executing)); }
        MarkLift(lr, LiftStep.Enter, LiftStepState.Done);
        _h.Log(RmsId, lr.SendAlready ? $"乘提升机 {lr.LiftId}：送车 {lr.FromLayer} 层 → {lr.ToLayer} 层重启前已下发，不重发，等出车"
                                     : $"乘提升机 {lr.LiftId}：写入车完成 5、送车 {lr.FromLayer} 层 → {lr.ToLayer} 层");
        var send = lr.SendAlready ? Task.FromResult(new LiftStepResult(true)) : EntryDoneAndSendAsync(lr, g);
        _h.PostWhenDone(RmsId, send, () => {
            lr.Busy = false;
            lr.SendIssued = true;
            if (!ReferenceEquals(_lift, lr) || lr.Cts.IsCancellationRequested) return Task.CompletedTask;
            var r = send.IsCompletedSuccessfully ? send.Result : new LiftStepResult(false, send.Exception?.GetBaseException().Message);
            if (!r.Ok) LiftFault(lr, LiftStep.Send, $"送车失败：{r.Reason}（请在任务中心重发送车）");
            PumpLift();
            return Task.CompletedTask;
        });
        return false;   // shk：等出车门控
    }

    // shk：第 5 步：等出车门控（送车完成先应答）；满足 → 发"设置坐标"沿用换层这条设备任务，车驶出
    private void RequestLiftExit(LiftRun lr) {
        if (lr.Busy || lr.Group is not { } g) return;
        lr.Busy = true;
        var wait = _h.Lift!.WaitExitReadyAsync(lr.LiftId, g.SendTaskNo, lr.Cts.Token);
        _h.PostWhenDone(RmsId, wait, async () => {
            lr.Busy = false;
            if (!ReferenceEquals(_lift, lr) || lr.Cts.IsCancellationRequested) return;
            var r = wait.IsCompletedSuccessfully ? wait.Result : new LiftStepResult(false, wait.Exception?.GetBaseException().Message);
            if (!r.Ok) { LiftFault(lr, LiftStep.Send, r.Reason); lr.RetryAt = Now + TimeSpan.FromSeconds(1); return; }
            lr.Phase = LiftPhase.ExitReady; lr.LastNote = null;
            MarkLift(lr, LiftStep.Send, LiftStepState.Done);
            MarkLift(lr, LiftStep.Exit, LiftStepState.Running);
            _liftRiding = false;
            if (_stopping != null) _stopBeganAt = Now;   // shk：乘梯中收到的取消 / 作废：乘梯结束后才开始等停稳证据（T5）
            if (_task is not { Kind: DeviceTaskKind.InPlace } task || task.RouteId != lr.RouteId) {
                if (lr.Resumed) await AdvanceAsync().ConfigureAwait(false);   // shk：重启前已设过坐标、车在目标层轿厢里：直接驶出
                return;
            }
            _h.Log(RmsId, $"提升机 {lr.LiftId} 已到 {lr.ToLayer} 层、允许出车，发设置坐标");
            _task = null;   // shk：发"设置坐标"沿用同一条设备任务（编码后带任务号 / 整帧覆盖保存）
            await EncodeSaveSendAsync(task, new VehicleCommand(VehicleCommandKind.SetPosition, 0, task.FromCell, task.ToCell, task.Axis, Loaded)).ConfigureAwait(false);
            await AdvanceAsync().ConfigureAwait(false);
        });
    }

    // shk：第 6 步：车停稳在提升机格外——出过轿厢的要不在层间线格上（或路线已结束 = 终点就在层间线格）；没进轿厢的要路线已结束（取消 / 失败）→ 写 6 并收尾
    private void TryFinishLift(LiftRun lr) {
        if (_stopping != null || !Settled || _settleCell is not int sc || LiftOfCell(sc) == lr.LiftId) return;
        bool routeOver = !RouteActive || _route!.RouteId != lr.RouteId;
        bool exited = lr.Phase == LiftPhase.ExitReady;
        if (exited ? !(routeOver || !InApproach(sc, lr.LiftId)) : !routeOver) return;
        FinishLift(lr, exited ? "车已离开层间线" : "路线结束，车未进轿厢");
    }

    // shk：写出车完成 6（取车发过才写）→ 删换层指令组 → 报换层结束（内核释放提升机租约）；写 6 失败标行、报警，等人工"完成指令组"
    private void FinishLift(LiftRun lr, string why) {
        lr.Phase = LiftPhase.Finishing;
        lr.Busy = true;
        lr.Cts.Cancel();
        var lift = _h.Lift!; var log = _h.LiftLog!;
        var g = lr.Group;
        var finish = Task.Run(async () => {
            if (g == null) return new LiftStepResult(true);
            var r = await lift.ExitDoneAsync(lr.LiftId).ConfigureAwait(false);
            if (r.Ok) await log.FinishAsync(g).ConfigureAwait(false);
            return r;
        });
        _h.PostWhenDone(RmsId, finish, () => {
            lr.Busy = false;
            var r = finish.IsCompletedSuccessfully ? finish.Result : new LiftStepResult(false, finish.Exception?.GetBaseException().Message);
            if (!r.Ok) {
                lr.Phase = LiftPhase.Stuck;
                LiftFault(lr, LiftStep.Exit, $"出车完成 6 写入失败：{r.Reason}（请在任务中心对这组完成指令组）");
                return Task.CompletedTask;
            }
            _h.Log(RmsId, $"换层结束（{why}）：提升机 {lr.LiftId} 已写出车完成 6，释放提升机");
            if (ReferenceEquals(_lift, lr)) _lift = null;
            lr.Cts.Dispose();
            _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, lr.LiftId));
            return Task.CompletedTask;
        });
    }

    // ---------------------------------------------------------------------
    // shk：重启后接着换层（2026-12-18 用户确认）：重启前没做完的换层组（T_DEVICE_TASK）按车号认领，沿用原组号、原任务号，不新建组、不换号。
    // shk：车停稳、重启前的活动任务对完账后，按"车在哪 + 行状态 + PLC 当前任务号"判断走到哪一步：
    // shk：  梯外、还没进梯 → 内核重新算路；新路线仍乘这台梯到原目标层就接着等进车（取车没发过才补发），否则按取消处理：写 6、删组；
    // shk：  在起始层轿厢格 → 内核重新算路；新路线乘到原目标层就接着做（送车没发过才写 5 + 送车，发过只等出车）；路线对不上 → 标错误、告警，不动车；
    // shk：  在目标层轿厢格（坐标已设、没驶出）→ 内核重新算路，重新确认出车门控后驶出；
    // shk：  已出梯 → 离开层间线就写 6、删组；还停在层间线上等新路线开走再写，等不到就按终点在层间线处理；
    // shk：  车的位置和行状态矛盾 → 标错误、告警，等人工（把车停好后对这组"完成 / 删除指令组"）。
    // ---------------------------------------------------------------------

    /// <summary>shk：认领重启前没做完的换层组（网关重启对账时投进本车邮箱）</summary>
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
        // shk：每次动作前重读台账（人可能已完成 / 删除这组，或重发过命令）和 PLC 当前任务号
        var look = Task.Run(async () => {
            var open = await _h.LiftLog!.LoadOpenAsync(_h.ShutdownToken).ConfigureAwait(false);
            return (Open: open, Plc: await _h.Lift!.ReadTaskNoAsync(g.LiftId, _h.ShutdownToken).ConfigureAwait(false));
        });
        _h.PostWhenDone(RmsId, look, async () => {
            _liftResumeBusy = false;
            if (!ReferenceEquals(_liftResume, g) || SendBlocked) return;
            if (!look.IsCompletedSuccessfully) { ResumeNote(g, null, $"读换层指令组失败：{look.Exception?.GetBaseException().Message ?? "已取消"}"); return; }
            if (!LiftResumeSteady) return;   // shk：读的这会儿车动了：下次再判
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

    // shk：能不能判断：车在线、停稳，重启前的活动任务已对完账，没有停车流程、没有在途任务
    private bool LiftResumeSteady => _online && Settled && _recovered == null && _stopping == null && _task == null && _lift == null;

    private void DecideResume(LiftOpenGroup g, LiftTaskNoResult plc) {
        int at = _settleCell!.Value, layer = _h.Map.LayerOf(at);
        int? cabin = LiftOfCell(at);
        bool sent = g.StateOf(LiftStep.Send) != LiftStepState.Waiting || g.StateOf(LiftStep.Exit) != LiftStepState.Waiting;
        // shk：新路线来过又结束了（取消 / 终点就在脚下），或等内核重新算路超时
        bool over = !RouteActive && (_route != null || Now - _liftResumeSince!.Value > TimeSpan.FromMilliseconds(Opt.LiftResumeWaitMs));
        int? ride = RouteActive ? RideStepOf(_route!, _exec) : null;
        bool same = ride is int k && LiftIdOf(_route!.Poses[k - 1].CellIdx, _route.Poses[k].CellIdx) == g.LiftId
                    && _h.Map.LayerOf(_route.Poses[k - 1].CellIdx) == g.FromLayer && _h.Map.LayerOf(_route.Poses[k].CellIdx) == g.ToLayer;

        if (cabin == null && layer == g.FromLayer && !sent && g.StateOf(LiftStep.Enter) != LiftStepState.Done) {
            if (RouteActive ? !same : over) { FinishResume(g, RouteActive ? "重新算的路线不再乘这台提升机到原目标层" : "没有可接着走的路线，车未进轿厢"); return; }
            if (!RouteActive) { AskResume(g, at); return; }
            if (_permitted < 1) return;   // shk：第 1 步许可 = 提升机租约在手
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
            TakeOver(g, ride!.Value, LiftPhase.EntryReady, sendAlready: sent || plc.TaskNo == g.Group.SendTaskNo);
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
            // shk：还在层间线上就等新路线开走再写 6；新路线马上又要乘梯的、或没有路线了的，停在这里就算离开
            if (!InApproach(at, g.LiftId) || over || ride != null) { FinishResume(g, "车已出轿厢"); return; }
            if (RouteActive) TakeOver(g, 0, LiftPhase.ExitReady, sendAlready: true);
            else AskResume(g, at);
            return;
        }
        ResumeNote(g, sent ? LiftStep.Exit : LiftStep.Enter,
            $"车停在 {layer} 层{(cabin is int c ? $"提升机 {c} 轿厢格" : "提升机外")}，与换层进度（{g.FromLayer} 层 → {g.ToLayer} 层，{(sent ? "送车已下发" : "送车未下发")}）对不上，不自动动作：请核对现场，把车停稳在提升机外后对这组完成 / 删除指令组");
    }

    // shk：请内核从车脚下这一格重新算路（原目标不变）；已有路线或内核不再等待时内核自己忽略
    private void AskResume(LiftOpenGroup g, int cell) => _h.RaiseLiftResume(new VehicleLiftResume(RmsId, cell, g.LiftId));

    /// <summary>shk：沿用原组号、原任务号接着做，从 phase 这一步开始</summary>
    private void TakeOver(LiftOpenGroup g, int ride, LiftPhase phase, bool sendPickup = false, bool sendAlready = false) {
        var lr = new LiftRun {
            RouteId = _route!.RouteId, LiftId = g.LiftId, RideStep = ride, FromLayer = g.FromLayer, ToLayer = g.ToLayer,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_h.ShutdownToken), Group = g.Group, Phase = phase, Resumed = true,
            Entered = phase != LiftPhase.Pickup, SendAlready = sendAlready, SendIssued = phase == LiftPhase.InCabin,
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
        if (!sendPickup) return;
        lr.Busy = true;
        var send = SendPickupAsync(lr, g.Group, lr.Cts.Token);
        _h.PostWhenDone(RmsId, send, async () => {
            lr.Busy = false;
            if (!ReferenceEquals(_lift, lr) || lr.Cts.IsCancellationRequested) return;
            var r = send.IsCompletedSuccessfully ? send.Result : new LiftStepResult(false, send.Exception?.GetBaseException().Message);
            if (!r.Ok) LiftFault(lr, LiftStep.Pickup, $"取车下发失败：{r.Reason}（请在任务中心重发）");
            await AdvanceAsync().ConfigureAwait(false);
        });
    }

    // shk：不用再接着做了：写 6、删组、报换层结束（同正常收尾）
    private void FinishResume(LiftOpenGroup g, string why) {
        var lr = new LiftRun {
            RouteId = "", LiftId = g.LiftId, RideStep = 0, FromLayer = g.FromLayer, ToLayer = g.ToLayer,
            Cts = CancellationTokenSource.CreateLinkedTokenSource(_h.ShutdownToken), Group = g.Group, Resumed = true,
        };
        _liftResume = null;
        _lift = lr;
        FinishLift(lr, "重启后收尾：" + why);
    }

    private void DropResume(string why) {
        _h.Log(RmsId, $"换层指令组 {_liftResume!.Group.Group} 不再接着做：{why}");
        _liftResume = null;
    }

    // shk：接不上：同一说明只告警一次；step 不为 null 时把那一行标成故障（任务中心可见）。之后每 5 秒再判一次。
    // shk：命令没发过时不能标取车 / 送车行：这两行"等待"就是"没发过"的依据，标了故障下次会误当成发过
    private void ResumeNote(LiftOpenGroup g, LiftStep? step, string why) {
        _liftResumeAt = Now + TimeSpan.FromSeconds(5);
        if (_liftResumeNote == why) return;
        _liftResumeNote = why;
        _h.Warn(RmsId, $"重启后换层指令组 {g.Group.Group}（提升机 {g.LiftId}）：{why}");
        if (step is not { } st) return;
        var mark = _h.LiftLog!.MarkAsync(g.Group, st, LiftStepState.Fault, why);
        _h.PostWhenDone(RmsId, mark, () => {
            if (mark.IsFaulted) _h.Warn(RmsId, $"换层指令组 {g.Group.Group} 标故障写库失败：{mark.Exception?.GetBaseException().Message}");
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// shk：人工结束换层（任务中心对换层指令组"完成指令组 / 删除指令组"）：车在轿厢里 / 没停稳拒绝；
    /// shk：否则写 6、路线按失败结束（车交人工，不自动取消路线以外的动作）、报换层结束释放提升机。行由调用方删除
    /// </summary>
    public async Task EndLiftAsync(int liftId, TaskCompletionSource<(bool, string)> tcs) {
        try {
            int? here = _settleCell ?? _cell;
            if (_h.Lift == null) { tcs.TrySetResult((false, "提升机服务未接入")); return; }
            if (here is int c && LiftOfCell(c) == liftId || _liftRiding) {
                tcs.TrySetResult((false, $"车 {RmsId} 在提升机轿厢里，不能删除 / 完成换层任务：请先把车人工开出轿厢"));
                return;
            }
            if (!_online || !Settled || _task is { Kind: not DeviceTaskKind.Wait } || _stopping != null) {
                tcs.TrySetResult((false, $"车 {RmsId} 未停稳，不能删除 / 完成换层任务：错误删除会导致掉车风险"));
                return;
            }
            var lr = _lift is { } x && x.LiftId == liftId ? x : null;
            lr?.Cts.Cancel();
            var r = await _h.Lift.ExitDoneAsync(liftId).ConfigureAwait(false);
            if (!r.Ok) { tcs.TrySetResult((false, $"出车完成 6 写入失败：{r.Reason}")); return; }
            if (lr != null) { _lift = null; lr.Busy = false; }
            if (_liftResume?.LiftId == liftId) _liftResume = null;   // shk：重启前的组由人结束了，不再接着做
            string msg = $"已写出车完成 6，提升机 {liftId} 解锁";
            if (RouteActive && (lr == null || _route!.RouteId == lr.RouteId)) {
                Fault("LiftEnded", $"人工结束换层（提升机 {liftId}），路线按失败结束，车交人工");
                _done = true; _cancelling = false;
                Progress(new VehicleTaskProgress(RmsId, _route!.RouteId, KernelTaskStatus.Failed, _exec, "人工结束换层"));
                msg += $"；车 {RmsId} 当前路线按失败结束，交人工";
            }
            _h.RaiseLiftReleased(new VehicleLiftReleased(RmsId, liftId));
            _h.Log(RmsId, "人工结束换层：" + msg);
            tcs.TrySetResult((true, msg));
        } catch (Exception ex) {
            tcs.TrySetResult((false, $"结束换层出错：{ex.Message}"));
        }
    }

    // shk：标一步的状态（异步写库，失败只记日志）
    private void MarkLift(LiftRun lr, LiftStep step, LiftStepState state, string? note = null) {
        if (lr.Group is not { } g || _h.LiftLog is not { } log) return;
        Task t;
        try { t = log.MarkAsync(g, step, state, note); }
        catch (Exception ex) { t = Task.FromException(ex); }
        _h.PostWhenDone(RmsId, t, () => {
            if (t.IsFaulted) _h.Warn(RmsId, $"换层指令组 {g.Group} 第 {(int)step + 1} 步状态写库失败：{t.Exception?.GetBaseException().Message}");
            return Task.CompletedTask;
        });
    }

    // shk：一步故障：同一说明只标一次行、告警一次。不报车故障（车没坏，报了内核会把车转故障、收掉路线，复位 / 重发后就续不上）
    private void LiftFault(LiftRun lr, LiftStep step, string? reason) {
        reason ??= "提升机单步失败";
        if (lr.LastNote == reason) return;
        lr.LastNote = reason;
        MarkLift(lr, step, LiftStepState.Fault, reason);
        _h.Warn(RmsId, $"换层故障（提升机 {lr.LiftId}，指令组 {lr.Group?.Group}）：{reason}");
    }

    // shk：格所属的提升机（不属于任何提升机返回 null）
    private int? LiftOfCell(int cell) {
        foreach (var f in _h.Map.Facilities ?? Array.Empty<FacilityResource>()) {
            if (f.Kind != ResourceKind.Lift) continue;
            foreach (var c in f.Cells)
                if (_h.Map.HasLayer(c.Layer) && _h.Map.GlobalOf(c.Layer, c.CellIdx) == cell) return f.Id;
        }
        return null;
    }

    // shk：格是不是该提升机的层间线格（conveyor{层} 设备的取货 / 放货格）
    private bool InApproach(int cell, int liftId) {
        foreach (var f in _h.Map.Facilities ?? Array.Empty<FacilityResource>()) {
            if (f.Kind != ResourceKind.Lift || f.Id != liftId) continue;
            foreach (var c in f.Approach ?? Array.Empty<CellRef>())
                if (_h.Map.HasLayer(c.Layer) && _h.Map.GlobalOf(c.Layer, c.CellIdx) == cell) return true;
        }
        return false;
    }

    private int? LiftIdOf(int a, int b) {
        foreach (var f in _h.Map.Facilities ?? Array.Empty<FacilityResource>()) {
            if (f.Kind != ResourceKind.Lift) continue;
            bool ha = false, hb = false;
            foreach (var c in f.Cells) {
                if (!_h.Map.HasLayer(c.Layer)) continue;
                int g = _h.Map.GlobalOf(c.Layer, c.CellIdx);
                ha |= g == a; hb |= g == b;
            }
            if (ha && hb) return f.Id;
        }
        return null;
    }

    // shk：本段完成：已执行步推到段终点；原地动作带已完成步（§6.3.5，同格步只能靠它推进）；末段 → Completed
    private async Task CompleteTaskAsync() {
        var t = _task!;
        var route = _route;
        _task = null;
        await SaveTaskAsync(t with { Status = DeviceTaskStatus.Completed, FinishedUtc = Now }).ConfigureAwait(false);
        EndService(t.TaskId, true, "完成");   // shk：原地服务完成交回调用方（不涉及路线）【迁移方案§2.3.12 E-3】
        if (route == null || route.RouteId != t.RouteId || _done) return;
        if (t.Kind == DeviceTaskKind.Straight) ReportAlong(t.ToStep);   // shk：段内还没确认到的格逐格补报（已确认的步已推进，不重复）
        _exec = Math.Max(_exec, t.ToStep);
        _axis = route.Poses[_exec].Axis;
        if (t.IsInPlace) {
            Position(route.Poses[t.ToStep], route.RouteId);
            Progress(new VehicleTaskProgress(RmsId, route.RouteId, KernelTaskStatus.Executing, CompletedStep: t.ToStep));
        }
        if (_exec >= route.LastStep) { _done = true; _cancelling = false; Completed(route.RouteId); }
    }

    // =====================================================================
    // shk：停车流程（取消急停 / 失败 / 作废）：等停稳证据后按停稳步收尾
    // =====================================================================

    private async Task BeginStopAsync(string kind, string reason, bool sendEStop, string? faultCode = null) {
        if (_stopping != null) return;
        _stopping = kind;
        _stopReason = reason;
        _stopBeganAt = Now;
        _settleCount = 0; _settleCell = null;   // shk：停稳证据从急停之后重新计
        if (faultCode != null) Fault(faultCode, reason);
        if (sendEStop && !SendBlocked) {
            int no = AllocateNextWireTaskNo();
            int here = _cell ?? (_route != null ? _route.Poses[_exec].CellIdx : 0);
            try {
                var enc = await _h.Codec.EncodeAsync(RmsId, new VehicleCommand(VehicleCommandKind.EmergencyStop, no, here, here, _axis, Loaded)).ConfigureAwait(false);
                _lastTaskNo = no;
                await SendFrameAsync(enc.Frame).ConfigureAwait(false);
            } catch (Exception ex) { _h.Warn(RmsId, $"急停帧编码失败：{ex.Message}"); }
        }
    }

    /// <param name="evidence">false = 停稳证据超时（没有证据）</param>
    private async Task FinishStopAsync(bool withStep = true, bool evidence = true) {
        var kind = _stopping;
        var reason = _stopReason;
        _stopping = null; _stopReason = null;
        int? stopStep = withStep && _settleCell is int c ? StepOfCell(c) : null;
        if (_task != null) {
            var t = _task;
            if (!evidence) {
                // shk：T4：等不到停稳证据（作废 / 取消 / 失败一律）→ 车上这条任务是否已停、是否走完都不明：活动任务标 Unknown 并保留（不清、不释放、不误标 Cancelled），
                // shk：台账与车端保持"结果不明"；作废报失败，取消 / 失败按停稳步不明（StopUnknown 故障）收尾路线，交人工核实后重新登记
                await SaveTaskAsync(t with { Status = DeviceTaskStatus.Unknown }).ConfigureAwait(false);
                EndService(t.TaskId, false, reason == null ? "停稳证据超时，结果不明" : $"{reason}：停稳证据超时，结果不明");
            } else {
                _task = null; _liftRiding = false;
                // shk：T5：没发急停时车会把这段走完——车报本任务完成且完成证据成立就按完成记账（台账与实际一致），停稳步取本段终点
                bool doneOnCar = evidence && t.WireTaskNo is int no && _last is { } ls && ls.TaskNo == no
                                 && ls.TaskResult == VehicleTaskResult.Success && IsTaskDone(t, ls);
                await SaveTaskAsync(t with { Status = doneOnCar ? DeviceTaskStatus.Completed : DeviceTaskStatus.Cancelled, FinishedUtc = Now }).ConfigureAwait(false);
                EndService(t.TaskId, doneOnCar, doneOnCar ? "完成" : reason ?? "停车");   // shk：原地服务被停车流程终止（车报异常等）→ 失败交回【迁移方案§2.3.12 E-3】
                if (doneOnCar && _route is { } r && r.RouteId == t.RouteId && !_done) {
                    stopStep = t.ToStep;
                    if (t.IsInPlace) {   // shk：原地动作（取 / 放 / 换层）同格步只能靠完成步推进（§6.3.5，同 CompleteTaskAsync）
                        Position(r.Poses[t.ToStep], r.RouteId);
                        Progress(new VehicleTaskProgress(RmsId, r.RouteId, KernelTaskStatus.Executing, CompletedStep: t.ToStep));
                    }
                }
            }
        }
        if (stopStep is int s && RouteActive) { ReportAlong(s); _exec = Math.Max(_exec, s); }
        if (kind == "Invalidate") {
            // shk：作废成功的确认在 AdvanceAsync 里发（活动任务已作废、车已停稳）；没有停稳证据 → 立即报作废失败（T4），内核拒绝这次登记
            if (!evidence && _invalidateRequestId is { } req) {
                _invalidateRequestId = null;
                _h.RaiseInvalidated(new VehicleCommandsInvalidated(RmsId, req, false, reason == null ? "停稳证据超时" : $"{reason}：停稳证据超时"));
            }
            return;
        }
        if (!RouteActive) return;
        _done = true; _cancelling = false; _pending = null; _via.Clear();
        Progress(new VehicleTaskProgress(RmsId, _route!.RouteId, kind == "Cancel" ? KernelTaskStatus.Cancelled : KernelTaskStatus.Failed, stopStep, reason));
    }

    // shk：停稳格对应的步：在 [已执行步, 当前段终点 / 已许可步] 内找该格的最小步号；找不到返回 null（不猜，交内核收尾 / 人工）
    private int? StepOfCell(int cell) {
        if (_route == null) return null;
        int hi = Math.Min(_route.LastStep, Math.Max(_permitted, _exec));
        for (int k = _exec; k <= hi; k++) if (_route.Poses[k].CellIdx == cell) return k;
        return null;
    }

    // =====================================================================
    // shk：重启对账（§2.3.11 第五节）
    // =====================================================================

    /// <summary>
    /// 重启前的活动任务与车对账：车报同号完成 → 补记完成；车有空闲证据 → 任务已不在车上，记取消（位置由内核按空闲证据登记）；
    /// 车还在动 / 任务中 → 继续等；停着却说不清（收到未动、申请自恢复、没有条码等）超过 StopEvidenceTimeoutMs → 标结果不明并报故障
    /// </summary>
    private async Task ReconcileRecoveredAsync(VehicleStatus s) {
        var t = _recovered!;
        if (t.Kind == DeviceTaskKind.Wait) { _recovered = null; await SaveTaskAsync(t with { Status = DeviceTaskStatus.Cancelled, FinishedUtc = Now }).ConfigureAwait(false); return; }
        if (s.TaskNo == t.WireTaskNo && s.TaskResult == VehicleTaskResult.Success && Settled && (t.Kind == DeviceTaskKind.InPlace || IsTaskDone(t, s))) {
            _recovered = null;
            await SaveTaskAsync(t with { Status = DeviceTaskStatus.Completed, FinishedUtc = Now }).ConfigureAwait(false);
            _h.Log(RmsId, $"重启对账：任务 {t.WireTaskNo} 车上已完成，补记完成");
            return;
        }
        // shk：车停在要接着做的那台提升机轿厢里：乘梯这一段没给车发过帧（无任务号），或车已空闲、这条任务不在车上 → 记取消，换层由"重启后接着换层"续上
        bool inResumeCabin = _liftResume is { } lg && Settled && _settleCell is int lc && LiftOfCell(lc) == lg.LiftId
                             && (t.WireTaskNo == null || IdleOnCar(s));
        if (inResumeCabin || IdleEvidence(s)) {
            _recovered = null;
            await SaveTaskAsync(t with { Status = DeviceTaskStatus.Cancelled, FinishedUtc = Now }).ConfigureAwait(false);
            _h.Log(RmsId, $"重启对账：库里活动任务号 {t.WireTaskNo}，车上报 {s.TaskNo}（结果 {s.RawTaskResult}）且空闲停稳在 Cell{s.Cell}，任务已不在车上，记取消");
            return;
        }
        if (_recoverSince == null || s.Moving || s.Run is VehicleRunState.Busy or VehicleRunState.ManualMoving) { _recoverSince = Now; return; }
        if (Now - _recoverSince.Value <= TimeSpan.FromMilliseconds(Opt.StopEvidenceTimeoutMs)) return;
        _recovered = null;
        await SaveTaskAsync(t with { Status = DeviceTaskStatus.Unknown }).ConfigureAwait(false);
        Fault("RecoverMismatch", $"重启对账：库里活动任务号 {t.WireTaskNo}，车上报 {s.TaskNo}（结果 {s.RawTaskResult}、状态 {s.RawCarStatus}），{Opt.StopEvidenceTimeoutMs} ms 内不能证明车空闲，标为结果不明");
    }

    // =====================================================================
    // shk：自恢复（D-9）：人工确认回退距离后调用，不走路线
    // =====================================================================

    public async Task SendSelfRecoverAsync(int backMm) {
        if (_fenced) throw new InvalidOperationException("写权已被新实例接管，不能下发自恢复");
        if (_h.IsDisposing) throw new ObjectDisposedException(nameof(TcpVehicleGateway), "网关正在关闭，不能下发自恢复");
        // 原指令没结束就发自恢复，原指令回执超时会按旧号重发，车可能当成新指令执行
        if (RouteActive || _pending != null || _stopping != null || _recovered != null || _task is { Status: DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted })
            throw new InvalidOperationException("车上还有没结束的指令，不能下发自恢复，等它结束后再试");
        int here = _cell ?? throw new InvalidOperationException("车位置未知，不能下发自恢复");
        int no = AllocateNextWireTaskNo();
        var enc = await _h.Codec.EncodeAsync(RmsId, new VehicleCommand(VehicleCommandKind.SelfRecover, no, here, here, _axis, Loaded, backMm)).ConfigureAwait(false);
        _lastTaskNo = no;
        _h.Log(RmsId, $"下发自恢复：回退 {backMm} mm，任务号 {no}");
        await SendFrameAsync(enc.Frame).ConfigureAwait(false);
    }

    // =====================================================================
    // shk：上报工具
    // =====================================================================

    /// <summary>
    /// shk：条码确认到新格：在当前直线段 (已执行步, 段终点] 内找到该格，逐格补发确认（一帧跨多格）；不在段内（无路线 / 原地 / 意外位置）原样上报该格，由内核按越界规则判定
    /// </summary>
    private void ReportPosition(int cell) {
        _forcePosition = false;
        if (RouteActive && _task is { Kind: DeviceTaskKind.Straight } t) {
            for (int k = _exec + 1; k <= t.ToStep; k++)
                if (_route!.Poses[k].CellIdx == cell) { ReportAlong(k); return; }
            if (_route!.Poses[_exec].CellIdx == cell) { Position(_route.Poses[_exec], _route.RouteId); return; }
        }
        var layer = _h.Map.LayerOf(cell);
        Position(new Pose(layer, cell, _axis), RouteActive && _task != null ? _route!.RouteId : null);
    }

    // shk：把已执行步推进到 k，途经的每一格各报一条 Confirmed
    private void ReportAlong(int k) {
        var route = _route!;
        for (int s = _exec + 1; s <= k; s++)
            if (route.Poses[s].CellIdx != route.Poses[s - 1].CellIdx) Position(route.Poses[s], route.RouteId);
        if (k > _exec) { _exec = k; _axis = route.Poses[k].Axis; }
    }

    private void Position(Pose pose, string? routeId) {
        if (!_online) return;
        _lastReportedCell = pose.CellIdx;
        var cap = _h.Model.PositionReporting;
        _h.RaisePosition(new VehiclePositionEvent(RmsId, routeId, ++_seq, cap.HasDeviceTime ? Now : null, PositionSource.CellArrival, pose, true, false));
    }

    private void Progress(VehicleTaskProgress p) {
        if (!_online && _lastFrameAt != default) { _missed.Add(p); return; }   // shk：离线期间积压，上线后补发
        _h.RaiseProgress(p);
    }

    private void Completed(string routeId) {
        _completedRouteId = routeId;
        Progress(new VehicleTaskProgress(RmsId, routeId, KernelTaskStatus.Completed));
    }

    // 每条设备故障先写 Warning 日志再上报内核：内核侧未登记该车、或车已在故障态时也有迹可查
    private void Fault(string code, string message) {
        if (!code.StartsWith("Lift")) _carFaulted = true;
        _h.Warn(RmsId, $"设备故障 {code}：{message}");
        _h.RaiseFaulted(new VehicleFaulted(RmsId, code, message));
    }

    // shk：故障判定：管制 / 手动 → Manual；异常态、顶升异常、告警位 → 故障码列表；同一故障只报一次，消除后再出现再报
    private void CheckFaults(VehicleStatus s) {
        string? key = s.Run is VehicleRunState.Manual or VehicleRunState.ManualMoving ? "Manual"
            : s.Run == VehicleRunState.Fault || s.PalletFault || s.Faults.Count > 0
                ? "Fault:" + string.Join(';', s.Faults) + (s.PalletFault ? ";Pallet" : "") + (s.Run == VehicleRunState.Fault ? ";State" : "")
                : null;
        if (key == _lastFaultKey) return;
        _lastFaultKey = key;
        if (key == null) return;
        if (key == "Manual") Fault("Manual", s.Run == VehicleRunState.Manual ? "车处于管制（手动静止）" : "车处于手动移动");
        else Fault(s.Faults.Count > 0 ? string.Join(';', s.Faults) : s.PalletFault ? "Pallet" : "State",
                   $"车报异常：状态 {s.RawCarStatus}、顶升异常 {(s.PalletFault ? "是" : "否")}、故障码 [{string.Join(',', s.Faults.Select(_h.Codec.Describe))}]");
    }

    // shk：只提示的告警码（电量低、需保养等，D-10）：变化时记日志，不报故障、不冻结车
    private string? _lastNotices;
    private void CheckNotices(VehicleStatus s) {
        var key = s.Notices is { Count: > 0 } n ? string.Join(',', n.Select(_h.Codec.Describe)) : null;
        if (key == _lastNotices) return;
        _lastNotices = key;
        if (key != null) _h.Log(RmsId, $"车报提示：{key}");
    }

    private void SendTelemetry(bool force) {
        if (!_online) return;
        var now = Now;
        bool changed = _sentLoad != _load || Math.Abs(_sentBattery - _battery) >= 1;
        if (!force && !changed && now - _lastTelemetryAt < TimeSpan.FromMilliseconds(Opt.TelemetryPeriodMs)) return;
        _sentLoad = _load; _sentBattery = _battery; _lastTelemetryAt = now;
        _h.RaiseTelemetry(new VehicleTelemetry(RmsId, _battery, _load));
    }
}
