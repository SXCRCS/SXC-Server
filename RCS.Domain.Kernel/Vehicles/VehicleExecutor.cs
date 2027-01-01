using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Vehicles;

/// <summary>执行器的宿主（网关）：提供依赖、把工作投回本车邮箱、对外发事件</summary>
internal interface IExecutorHost {
    IVehicleCodec Codec { get; }
    IVehicleLink Link { get; }
    IDeviceTaskStore Store { get; }
    ISegmentPermitPort? Permits { get; }
    ILiftService? Lift { get; }
    /// <summary>换层设备指令组台账（T_DEVICE_TASK）</summary>
    ILiftTaskLog? LiftLog { get; }
    IClock Clock { get; }
    VehicleGatewayOptions Options { get; }
    SiteMap Map { get; }
    IVehicleAdapter Model { get; }
    /// <summary>网关正在关闭 / 已关闭：执行器一律不再发帧（关停屏障）</summary>
    bool IsDisposing { get; }
    /// <summary>网关关闭令牌：在途乘梯、进梯许可等外部等待与它联动，关闭时立即取消</summary>
    CancellationToken ShutdownToken { get; }
    long NextTaskId();
    void Post(int rmsId, Func<Task> work);
    /// <summary>外部异步操作（问许可、乘梯）完成后把 work 投回本车邮箱；投回前一直计入"未完成"，网关排空（DrainAsync）不会漏等</summary>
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
    void RaiseLiftNotCalled(VehicleLiftNotCalled e);
    void RaiseLiftResume(VehicleLiftResume e);
    void Log(int rmsId, string message);
    /// <summary>车经过一格：有没有收到格码。按格统计，找出脏了、坏了的码</summary>
    void CountScan(int rmsId, int cell, bool missed);
    /// <summary>异常类日志（Warning 级）</summary>
    void Warn(int rmsId, string message);
}

/// <summary>单车执行器的只读视图（测试 / 界面用）</summary>
public sealed record VehicleExecutorView(
    int RmsId, bool Online, int? Cell, string? RouteId, int LastTaskNo, string? Stopping, string? LastFaultKey,
    bool Moving = false,     // 车在动，或处于手动（人可能正用遥控开着）：不能按上报的格登记位置
    int? LiftId = null,      // 正在用哪台提升机换层（含重启前没做完、等着接上的）
    bool InService = false,  // 正在原地取货 / 放货
    int? LiftBlocked = null,   // 要乘的提升机还有没完成的换层任务组，在等它结束
    (int LiftId, int Fault)? LiftWait = null) { // 停着在等哪台提升机、它正报着的故障码（0 = 没有）
    /// <summary>
    /// 车报故障码（前端监控 error）：LastFaultKey 形如 "Fault:12;15;Pallet;State"——取第一个协议故障码；只有顶升 / 状态异常没有数字码 = -1；
    /// 无故障或管制（Manual，不是故障）= 0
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
/// 单车执行器（协议无关）：许可问询节流 + PermitAvailable 推送、DeviceTaskSplitter 切段、先库后发、取消 / 替换 / 失联补报；动作 = 发帧，到格 = 解码上报。
/// 全部方法只在本车邮箱里串行调用（网关保证），所以状态不加锁，也不会与内核单写者循环互等（内核调端口只入邮箱就返回）。换层见 VehicleExecutor.Lift.cs
/// </summary>
internal sealed partial class VehicleExecutor {
    private readonly IExecutorHost _h;
    public int RmsId { get; }

    // ---------- 连接与上报 ----------
    private bool _online;
    private DateTime _lastFrameAt;
    private int? _cell;                       // 最近一次条码确认的格（全局格号）
    private int _lastReportedCell = -1;
    private bool _forcePosition;              // 重新上线后补一条 Confirmed
    private long _seq;                        // 位置事件序号（每车单调）
    private TravelAxis _axis = TravelAxis.Main;
    private LoadState? _load;                 // 车报的载货状态（托板上位却报无货时沿用上一次）；null = 还说不清，不往内核报
    private double _battery = 100;
    private bool? _charging, _sentCharging;   // 车报的是不是充电中，null = 说不清
    private const int MovingPeriodMs = 2000;  // 行驶中至少隔这么久报一次还在动
    private bool _sentMoving;
    private LoadState? _sentLoad;
    private double _sentBattery = -1;
    private DateTime _lastTelemetryAt = DateTime.MinValue;
    private string? _lastFaultKey;
    private readonly List<VehicleTaskProgress> _missed = new();   // 离线期间的任务进度，上线后补发
    private readonly HashSet<int> _staleWarned = new();
    private int? _jump;                       // 上一帧读到的格一下往前跳了好几格，可能是误读：先记下是第几步，再读到它或更前面的格才认

    // ---------- 停稳证据 ----------
    private int? _settleCell;
    private int _settleCount;
    private DateTime _lastSettleSampleAt = DateTime.MinValue;   // 最近一次计入停稳帧数的采样时刻（MinSettleIntervalMs 用）
    private VehicleStatus? _last;
    private DateTime _lastSendAt = DateTime.MinValue;   // 最近一次给车发帧的时刻（任何指令）：刚发过指令的车不算空闲
    private DateTime _idleReportAt = DateTime.MinValue;   // 最近一次上报空闲证据的时刻（成立期间每秒一次）

    // ---------- 路线执行 ----------
    private Route? _route;
    private bool _done = true;
    private Route? _pending;
    private readonly Queue<(Route Route, int To)> _via = new();   // 还没切过去就又被换掉的路线：内核已放行到 To 步、新路线从那一步接着走，要先把它走到 To
    private int _exec;                        // 已执行到的步（任务边界或位置确认）
    private int _permitted;                   // 已许可到的步（含）
    private bool _cancelling;
    private bool _cancelToStop;               // 这次取消要停在能停的格上（人工取消）；内核已经收掉路线的取消就地结束
    private bool _executingReported;
    private string? _completedRouteId;        // 设备侧已执行完的路线号，供 RequestStatusReportAsync 补报

    // ---------- 设备任务 ----------
    private DeviceTask? _task;                // 当前活动设备任务（同车最多一条）
    private int _taskSeq;                     // 本路线已下发条数
    private int _lastTaskNo;                  // 最近用过的协议任务号（循环取下一个）
    private DateTime _sentAt;
    private int _resend;
    private DateTime _progressAt;             // 最近一次有进展的时刻（回执、车在动 / 任务中、换格），无进展超时从这里起算
    private DateTime _waitUntil;              // Wait 任务本地计时到点时刻
    private bool _carFaulted;                 // 这条路线上车自己报过故障（不含提升机故障）：内核已冻结本车，要等空闲证据才恢复
    private DateTime _retryAt = DateTime.MinValue;   // 落库 / 编码失败后的重试时刻
    private DeviceTask? _recovered;           // 重启后从库里取回、尚未对账的活动任务
    private DateTime? _recoverSince;          // 重启对账等待起点：车在动 / 任务中时顺延，超时仍无结论才报故障
    private DeviceTask? _newTask;             // 正在写库、写成了才发的新任务；有结果前不发别的、不换路线、不收尾
    private DeviceTask? _retryNew;            // 落库失败（提交结果不明）的新任务；同一段重试沿用原 TaskId，不换号盲插
    private readonly Dictionary<long, DeviceTask> _unsaved = new();   // 状态还没写进库的设备任务（按 TaskId 只留最新状态），写成前不发新任务
    private (DeviceTask Task, Task Save)? _flushing;                  // 其中正在写的那条，一次一条
    private int _writing;                     // 在写的有几条
    private DateTime _writingSince;           // 从什么时候开始一直在写
    private DateTime? _dbBadSince;            // 指令台账从什么时候开始一直写不进；写进一次就清
    private bool _dbTold;                     // 这一轮写不进报过故障了
    private bool _fenced;                     // 写权已被新会话接管（台账拒写），本实例不再补写、不再发新任务

    // ---------- 许可 ----------
    private bool _asking;
    private Route? _askRoute;
    private DateTime _lastAsk = DateTime.MinValue;
    private bool _lastAskFull = true;

    // ---------- 原地取 / 放货（业务桥接调用，不属于内核路线）----------
    private (MoveKind Kind, DeviceTask Task, TaskCompletionSource<VehicleServiceResult> Tcs)? _service;

    // ---------- 停车（急停 / 失败 / 作废）----------
    private string? _stopping;                // null = 不在停车流程；"Cancel" / "Fail" / "Invalidate"
    private string? _stopReason;
    private DateTime _stopBeganAt;
    private string? _invalidateRequestId;

    public VehicleExecutor(int rmsId, IExecutorHost host) {
        RmsId = rmsId; _h = host; _snapshot = BuildView();
        _liftCells = host.Map.LiftOfCells();
        foreach (var f in (host.Map.Facilities ?? Array.Empty<FacilityResource>()).Where(f => f.Kind == ResourceKind.Lift))
        {
            _liftHint.Add(f.Id);   // 重启后不知道占过哪台
            foreach (var c in (f.Approach ?? Array.Empty<CellRef>()).Where(c => host.Map.HasLayer(c.Layer))) _approach.Add((host.Map.GlobalOf(c.Layer, c.CellIdx), f.Id));
        }
    }

    private DateTime Now => _h.Clock.UtcNow;
    private VehicleGatewayOptions Opt => _h.Options;
    private bool RouteActive => _route != null && !_done;
    /// <summary>按载货行驶：送货路线一律是，不看有货开关；其余路线按车报的载货状态</summary>
    private bool Loaded => RouteActive && _route!.Job?.Loaded == true || _load == LoadState.Loaded;

    // 对外视图 = 不可变快照：网关在本车邮箱每做完一项工作后调 PublishSnapshot 原子替换；外部线程（投影、监控）只读引用，不读可变字段，不会撕裂
    private volatile VehicleExecutorView _snapshot;
    public VehicleExecutorView View => _snapshot;
    internal void PublishSnapshot() => _snapshot = BuildView();
    private VehicleExecutorView BuildView() => new(RmsId, _online, _cell, _route?.RouteId, _lastTaskNo, _stopping, _lastFaultKey,
                                                    _online && _last is { } s && (s.Moving || s.Run is VehicleRunState.Manual or VehicleRunState.ManualMoving),
                                                    _lift is { Group: not null } lr ? lr.LiftId : _liftResume?.LiftId, _service != null,
                                                    _lift is { BlockedBy: not null } w ? w.LiftId : null, LiftWait);

    // =====================================================================
    // 内核命令
    // =====================================================================

    /// <summary>接收新路线：先回 Accepted；同号重发幂等；车在执行旧路线则走完旧许可再切换</summary>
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
    /// 取消。FinishCurrentSegment：不再发下一段，本段完成后报停稳步；Immediate：车不支持急停，
    /// 等车走完手上这段，停稳证据成立后报停稳步，之后按"故障 + 人工登记闭环"，不自动续跑
    /// </summary>
    public async Task OnCancelAsync(CancelMode mode) {
        if (_pending != null) { Progress(new VehicleTaskProgress(RmsId, _pending.RouteId, KernelTaskStatus.Cancelled, 0)); _pending = null; _via.Clear(); }
        if (!RouteActive) return;
        _cancelling = true;
        _cancelToStop = mode == CancelMode.FinishCurrentSegment;
        DropWaitTask();
        if (mode == CancelMode.Immediate && _task is { Kind: not DeviceTaskKind.Wait } && _stopping == null)
            BeginStop("Cancel", "取消（车不支持急停，等走完当前段）");
        await AdvanceAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 作废全部命令：车型声明 AsyncInvalidateAck 时——作废待切换路线与在途问询、等车走完手上这段，
    /// 停稳证据成立后作废活动任务并发 CommandsInvalidated(同一请求号)；离线期间不发（上线后再发）。未声明时按立即取消处理。
    /// offlineByHand：人给离线的车登记位置，说明车已断电或已弄到那里，不等它上线，直接作废；车再连上来按它上报的位置重新核对。
    /// 换层还有记录的不行：提升机还给这台车占着，要人先删掉换层记录
    /// </summary>
    public async Task OnInvalidateAsync(string requestId, bool offlineByHand) {
        if ((_h.Model.Devices & DeviceCapabilities.AsyncInvalidateAck) == 0) { await OnCancelAsync(CancelMode.Immediate).ConfigureAwait(false); return; }
        if (offlineByHand && !_online) {
            if (_lift?.Group == null && _liftResume == null) {
                if ((_task ?? _recovered) is { } t) { _task = _recovered = null; EndTask(t, DeviceTaskStatus.Cancelled); }
                if (_service is { } sv) EndService(sv.Task.TaskId, false, "车不在线，人工登记了位置");
                _stopping = null; _stopReason = null; _pending = null; _via.Clear();
                _invalidateRequestId = requestId;
                TryAckInvalidate();
                return;
            }
            _h.RaiseInvalidated(new VehicleCommandsInvalidated(RmsId, requestId, false, "车不在线，这台车的换层记录还在：请先在任务中心删除这次换层，再登记位置"));
        }
        _invalidateRequestId = requestId;
        _pending = null;
        _via.Clear();
        _cancelling = false;
        _askRoute = null;
        DropWaitTask();
        if (_task == null && _service is { } unsent && !_unsaved.ContainsKey(unsent.Task.TaskId)) EndService(unsent.Task.TaskId, false, "作废全部命令");   // 还没写进库、没发给车的取放货
        if (_task is { Kind: not DeviceTaskKind.Wait } && _stopping == null)
            BeginStop("Invalidate", "作废全部命令（车不支持急停，等走完当前段）");
        await AdvanceAsync().ConfigureAwait(false);
    }

    // Wait 任务不在车上执行，取消 / 作废时直接作废（车本来就停着）
    private void DropWaitTask() {
        if (_task is not { Kind: DeviceTaskKind.Wait } w) return;
        _task = null;
        EndTask(w, DeviceTaskStatus.Cancelled);
    }

    /// <summary>内核要终态（完成滞留）：设备侧已执行完当前路线 → 再报一次 Completed</summary>
    public Task OnStatusReportRequestAsync() {
        if (_route is { } r && _completedRouteId == r.RouteId) Progress(new VehicleTaskProgress(RmsId, r.RouteId, KernelTaskStatus.Completed));
        _forcePosition = true;   // 下一帧把当前格再报一次（登记位置后车不动也能拿到确认位置）
        _liftHint.UnionWith(_liftCells.Values);   // 登记位置不放提升机：车停稳在梯外、没有换层要做时再报一次换层结束，内核才放
        return Task.CompletedTask;
    }

    /// <summary>内核主动推送许可（阻塞解除 / 预放行）</summary>
    public async Task OnPermitPushAsync(PermitPush p) {
        if (!RouteActive || _cancelling || _route!.RouteId != p.RouteId) return;
        int to = Math.Min(p.GrantedToStep, _route.LastStep);
        if (to > _permitted) _permitted = to;
        _lastAsk = DateTime.MinValue;
        await AdvanceAsync().ConfigureAwait(false);
        PumpLift();
    }

    /// <summary>
    /// 原地取 / 放货（顶升 / 放下）：段 1 到取货点、段 2 到放货点后，业务桥接拿到"路线完成"再调用。
    /// 作用逻辑：只在车在线、停稳、位置已知、没有路线 / 待切换路线 / 活动任务 / 停车流程时执行；作为该车一条设备任务（先库后发、回执超时同号重发、
    /// 完成要停稳 + 顶升到位 / 落下），不向内核报路线进度（它不属于任何内核路线）；执行期间内核若下发新路线，排在它完成之后。
    /// 载货状态随车的状态帧经遥测进内核。结果经 tcs 交回调用方，不满足条件立即返回原因（调用方稍后重试）
    /// </summary>
    /// <param name="at">该在哪一格做（任务的起点、终点）：车实际不在这一格就不发</param>
    public async Task StartServiceAsync(MoveKind kind, long? claim, int at, TaskCompletionSource<VehicleServiceResult> tcs) {
        string? why = kind is not (MoveKind.PickUp or MoveKind.DropOff) ? $"不支持的原地动作 {kind}"
            : Opt.Shadow ? "Shadow 模式不下发"
            : _fenced ? "写权已被新实例接管"
            : _h.IsDisposing ? "网关正在关闭"
            : !_online ? "车不在线"
            : RouteActive || _pending != null ? "车有未完成路线"
            : _task != null || _newTask != null || _service != null || _recovered != null ? "车有活动设备任务"
            : claim is null && _unsaved.Count > 0 ? "上一条指令的状态还没写进库，请过一会儿再点"
            : _stopping != null ? "车在停车流程中"
            : !Settled ? "车未停稳"
            : NotReady(at);
        if (why != null) { tcs.TrySetResult(new VehicleServiceResult(false, why)); return; }
        // 托板已经在上位：再发顶升车会报异常；也不能据此当作取货完成（完成只认指令结果），交人处理
        if (kind == MoveKind.PickUp && _last?.PalletRaised == true) { tcs.TrySetResult(new VehicleServiceResult(false, "托板已在上位，不能再顶升", NeedManual: true)); return; }
        long id = _h.NextTaskId();
        var task = new DeviceTask(id, RmsId, DeviceTask.ServiceRouteId(RmsId, id, claim), 1, kind == MoveKind.PickUp ? DeviceTaskKind.PickUp : DeviceTaskKind.DropOff, 0, 0, at, at, _axis, DeviceTaskStatus.Sent, Now);
        int no = AllocateNextWireTaskNo();
        EncodedCommand enc;
        try {
            enc = await _h.Codec.EncodeAsync(RmsId, new VehicleCommand(kind == MoveKind.PickUp ? VehicleCommandKind.PickUp : VehicleCommandKind.DropOff, no, at, at, _axis, Loaded)).ConfigureAwait(false);
        } catch (Exception ex) {
            tcs.TrySetResult(new VehicleServiceResult(false, $"原地{(kind == MoveKind.PickUp ? "取货" : "放货")}不能编码：{ex.Message}"));
            return;
        }
        var t = task with { WireTaskNo = no, Payload = Convert.ToHexString(enc.Frame) };
        _service = (kind, t, tcs);
        await SendServiceAsync(byHand: claim is null).ConfigureAwait(false);
    }

    /// <summary>原地服务的指令：写进库再发。写库这一会儿车走开了、出故障了，这条没发出去，撤回，交回调用方稍后重来。没写进库的，人工点的直接告诉人；作业的由定时器接着写（库里可能已经写进去了，另起一条会被当成发过两次）</summary>
    private Task SendServiceAsync(bool byHand) {
        var (kind, t, tcs) = _service!.Value;
        if (_retryNew?.TaskId != t.TaskId) DropRetry();
        if (_unsaved.Count > 0) { _retryNew = t; return Task.CompletedTask; }   // 库里一台车只能有一条在用的指令：旧的状态写进去以后，由定时器接着写这条
        if (Held(t.FromCell)) { if (_retryNew != null) DropRetry(); GiveBack(_heldWhy!); return Task.CompletedTask; }
        return SaveNewAsync(t, () => _service?.Task.TaskId == t.TaskId && !Held(t.FromCell), async () => {
            NoteSent(t.WireTaskNo!.Value);
            _h.Log(RmsId, $"原地{(kind == MoveKind.PickUp ? "取货（顶升）" : "放货（放下）")}：任务 {t.WireTaskNo}，格 {t.ToCell}");
            await SendTaskAsync(t).ConfigureAwait(false);
        }, saved => { if (saved) GiveBack(_heldWhy ?? "不用发了"); else if (byHand || _fenced) GiveBack("设备任务落库失败，未下发"); });

        void GiveBack(string why) {
            if (_service?.Task.TaskId != t.TaskId) return;
            _service = null;
            tcs.TrySetResult(new VehicleServiceResult(false, why));
        }
    }

    /// <summary>结束原地服务（成功 / 失败）并清状态；当前活动任务不是它时忽略。做完了的，等台账写成“完成”再交回（见 Flushed）：业务先记了账、台账还没写就重启，会对不上</summary>
    private void EndService(long taskId, bool ok, string reason) {
        if (_service is not { } sv || sv.Task.TaskId != taskId || ok && _unsaved.ContainsKey(taskId)) return;
        _service = null;
        sv.Tcs.TrySetResult(new VehicleServiceResult(ok, reason, ok && sv.Kind == MoveKind.PickUp && _last?.Load != LoadState.Loaded, NeedManual: !ok));
    }

    /// <summary>重启对账：从库里取回的活动任务，等该车第一帧再判定</summary>
    public void Adopt(DeviceTask task) {
        _recovered = task;
        if (task.WireTaskNo is int n) _lastTaskNo = n;
    }

    // =====================================================================
    // 车的上报
    // =====================================================================

    /// <summary>
    /// 重新通告：下一帧按"刚上线"处理——再发一次上线、当前位置、遥测（不发离线事件）。作用逻辑：内核刚自动登记本车时，
    /// 上线和这一格的位置早在登记前就报过并被内核丢弃（未登记车的事件不收），车不动就不会再报，内核会一直等"首条确认位置"；
    /// 在本车邮箱里执行，与收帧串行，最多晚一帧
    /// </summary>
    public Task ReannounceAsync() {
        _online = false;
        return Task.CompletedTask;
    }

    /// <summary>连接断开：立即离线（不等超时）</summary>
    public Task OnDisconnectedAsync() {
        GoOffline("连接断开");
        return Task.CompletedTask;
    }

    /// <summary>收到一帧原始字节（生产从这里进，见网关 PostRawFrame）：解码后同 OnStatusAsync</summary>
    public Task OnFrameAsync(byte[] frame) {
        var s = _h.Codec.Decode(frame);
        return s == null ? Task.CompletedTask : OnStatusAsync(s);
    }

    /// <summary>
    /// 收到一帧规范化状态：上线 / 遥测 / 故障 / 位置 / 停稳证据 / 任务回执判定，然后推进执行
    /// </summary>
    public async Task OnStatusAsync(VehicleStatus s) {
        var now = Now;
        _lastFrameAt = now;
        _last = s;
        if (!_online) {
            _online = true;
            _forcePosition = true;
            _resend = 0;   // 离线期间不重发也不计次，重新上线后重发次数从 0 计
            _progressAt = now;   // 断线期间车可能已经做完：无进展从连回来这一刻起算
            _h.RaiseOnline(new VehicleOnline(RmsId));
            SendTelemetry(force: true);
            var missed = _missed.ToList(); _missed.Clear();
            foreach (var p in missed) _h.RaiseProgress(p);
        }
        if (s.Load is { } l) _load = l;
        if (s.Battery is { } b) _battery = b;
        _charging = s.Run == VehicleRunState.Unknown ? null : s.Run == VehicleRunState.Charging;
        SendTelemetry(force: false);
        CheckFaults(s);
        CheckNotices(s);

        // 进展：车在动、在任务中（Busy / 手动移动）或换了格都算有进展
        if (s.Moving || s.Run is VehicleRunState.Busy or VehicleRunState.ManualMoving || (s.Cell is int pc && pc != _cell)) _progressAt = now;

        // 位置：只采信条码（实时）；没扫到码不确认（逻辑坐标只作停稳兜底）
        if (s.Cell is int c) { if (c != _lastReportedCell || _forcePosition) ReportPosition(c); else _jump = null; }
        if (s.Cell is int c2) _cell = c2;

        // 停稳证据：不在动、不在任务中、不在手动移动，且连续 SettleFrames 帧同一格
        int? still = !s.Moving && s.Run is not (VehicleRunState.Busy or VehicleRunState.ManualMoving)
            ? s.Cell ?? (_task?.WireTaskNo == s.TaskNo && s.TaskResult == VehicleTaskResult.Success ? s.LogicalCell : null)
            : null;
        // 只有周期状态帧（Seq ≠ 0，连接层已按报文号去重）才计入停稳帧数；任务回执帧（Seq = 0，不去重、可能连发）只能定基线格，
        // 不能凑帧数，保证"连续 SettleFrames 帧"是独立的周期采样；可选 MinSettleIntervalMs 再挡同一瞬间连发的两帧
        bool sample = s.Seq != 0 && (Opt.MinSettleIntervalMs <= 0 || now - _lastSettleSampleAt >= TimeSpan.FromMilliseconds(Opt.MinSettleIntervalMs));
        if (still == null) { _settleCell = null; _settleCount = 0; }
        else if (still != _settleCell) { _settleCell = still; _settleCount = s.Seq != 0 ? 1 : 0; if (s.Seq != 0) _lastSettleSampleAt = now; }
        else if (sample) { _settleCount++; _lastSettleSampleAt = now; }

        if (_liftRiding && Settled && LiftOfCell(_settleCell!.Value) == null) EndRideByHand();

        // 换层：车进过起始层梯格就记下（之后路线结束也不再按"没进轿厢"处理）
        if ((s.Cell ?? _settleCell) is int here && LiftOfCell(here) is int inLift) {
            if (_lift is { } lr0 && lr0.LiftId == inLift) lr0.Entered = true;
            else _liftHint.Add(inLift);
        }

        if (_recovered != null) ReconcileRecovered(s);
        else OnTaskStatus(s);
        await AdvanceAsync().ConfigureAwait(false);
        PumpLift();
        ReportIdle(s);
    }

    /// <summary>
    /// 车是否真的空闲：就绪 / 充电中、不在动、无故障、连续 IdleFrames 帧停稳在同一条码格、车上没有未结束的任务（收到未完成 / 申请自恢复都算有）、
    /// AckTimeoutMs 内没给它发过帧（避免指令还在路上）。提升机格里不算：梯可能在动或不在本层，只能人工确认。
    /// 例外：提升机已经确认到了目标层、允许出车，车也设好了坐标
    /// </summary>
    private bool IdleEvidence(VehicleStatus s) => IdleOnCar(s) && (LiftOfCell(s.Cell!.Value) == null || CabinReady(s.Cell.Value));

    /// <summary>车在轿厢里、提升机停在目标层允许出车，只等层间线空出来</summary>
    private bool CabinReady(int cell) => _lift is { Phase: LiftPhase.ExitReady, Busy: false } lr && LiftOfCell(cell) == lr.LiftId && _h.Map.LayerOf(cell) == lr.ToLayer;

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
        // 例外：等提升机时车自己故障过，内核已冻结它、这次换层接不下去，好了就照常报空闲，按"没进轿厢"收尾后重派；
        // 已经送到、在轿厢里等着出去的也照常报，内核在正常作业就不理，停用又启用的靠它恢复
        // 指令发了没回执、还会重发的，指令台账正在写、写不进的也不报：报了内核会取消路线，载货的车就转人工了。一直不好会按故障报
        bool retrying = _task is { Status: DeviceTaskStatus.Sent } && _stopping == null || _newTask != null || _unsaved.Count > 0 || (RouteActive || _service != null) && _dbBadSince != null;
        if (_liftResume != null || (_lift != null && !_carFaulted && !(s.Cell is int at && CabinReady(at))) || retrying || !IdleEvidence(s)) { _idleReportAt = DateTime.MinValue; return; }
        var now = Now;
        if (now - _idleReportAt < TimeSpan.FromSeconds(1)) return;
        _idleReportAt = now;
        bool clean = _task == null && _newTask == null && !RouteActive && _pending == null && _stopping == null && _recovered == null && _service == null && _invalidateRequestId == null;
        bool? carrying = s.PalletRaised == false ? false : s.PalletRaised == true && s.Load == LoadState.Loaded ? true : null;
        _h.RaiseIdleConfirmed(new VehicleIdleConfirmed(RmsId, s.Cell!.Value, clean, carrying, s.GoodsAbove == true));
    }

    private bool Settled => _settleCell != null && _settleCount >= Math.Max(1, Opt.SettleFrames);

    /// <summary>
    /// 停车流程的停稳证据。车不支持急停：车会把手上这段走完，只停稳不够
    /// （车可能刚收到任务还没起步），还要车上这条任务已经结束——没下发到车上（无任务号 / Wait）、车报本任务完成或异常、
    /// 或一直没有回执且车报的是别的任务号（车没收到）。乘梯中一律不算：提升机还在带车走，停不下来
    /// </summary>
    private bool StopEvidence(VehicleStatus s) {
        if (!Settled || _liftRiding) return false;
        if (_task is null || _task.Kind == DeviceTaskKind.Wait || _task.WireTaskNo is not int no) return true;
        if (s.TaskNo == no) return s.TaskResult is VehicleTaskResult.Success or VehicleTaskResult.Error or VehicleTaskResult.Relocate;
        if (IdleEvidence(s)) return true;   // 车已回执过、现在却空闲且报别的任务号（如车重启过）：这条任务已不在车上
        return _task.Status is DeviceTaskStatus.Sent or DeviceTaskStatus.Unknown && Now - _sentAt > TimeSpan.FromMilliseconds(Opt.AckTimeoutMs);
    }

    // 回执与完成判定（只认当前活动任务号；迟到 / 旧号丢弃并告警一次）
    private void OnTaskStatus(VehicleStatus s) {
        if (_stopping != null) { if (StopEvidence(s)) FinishStop(); return; }
        if (_task is not { WireTaskNo: int no } t) return;
        if (s.TaskNo != no) {
            if (s.TaskNo != 0 && _staleWarned.Add(s.TaskNo) && _staleWarned.Count < 64)
                _h.Log(RmsId, $"任务号 {s.TaskNo} 不是当前活动任务 {no}（迟到 / 旧号），丢弃");
            return;
        }
        switch (s.TaskResult) {
            case VehicleTaskResult.Received or VehicleTaskResult.Duplicate or VehicleTaskResult.Success:   // 重复 = 车已有这条任务，同"收到"
                // 结果不明的只回“收到”不算，真在走、在做才改回，不然隔一会儿又报一次没进展；报完成的下面直接记完成
                if (t.Status == DeviceTaskStatus.Sent || t.Status == DeviceTaskStatus.Unknown && (s.Moving || s.Run == VehicleRunState.Busy)) { SaveTask(t with { Status = DeviceTaskStatus.Accepted }); _progressAt = Now; }
                if (s.TaskResult == VehicleTaskResult.Success && IsTaskDone(_task!, s)) CompleteTask();
                break;
            // 已报过故障、也等过停稳证据了：车读到码之前不再重走停车流程，否则每隔一个超时就重报一次同样的故障
            case VehicleTaskResult.Error or VehicleTaskResult.Relocate when t.Status == DeviceTaskStatus.Unknown && !RouteActive && !Settled:
                break;
            case VehicleTaskResult.Error:
                BeginStop("Fail", $"车报任务异常（taskResult {s.RawTaskResult}）", faultCode: "TaskError");
                break;
            case VehicleTaskResult.Relocate:
                // 定位异常申请自恢复：只上报故障，人工确认回退距离后由 SendSelfRecoverAsync 下发
                BeginStop("Fail", "定位异常，申请自恢复", faultCode: "Relocate");
                break;
        }
    }

    // 完成证据：行驶 / 设置坐标 = 停稳在终点格；顶升 = 停稳且顶升在上位；放下 = 停稳且顶升在下位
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
    // 定时（回执超时重发、离线、Wait 计时、停稳超时、遥测）
    // =====================================================================

    public async Task OnTickAsync() {
        var now = Now;
        if (_online && now - _lastFrameAt > TimeSpan.FromMilliseconds(Opt.OfflineMs)) GoOffline($"连续 {(now - _lastFrameAt).TotalMilliseconds:0} ms 无有效帧");

        // 写库一直没有结果的，和写不进一样提示、满 1 分钟报故障
        if (_writing > 0 && now - _writingSince > SlowWrite) DbFailed(new TimeoutException("写库一直没有结果，数据库慢或者被锁住了"));
        // 限频补写没写进库的设备任务状态
        if (now >= _retryAt) FlushUnsaved();

        if (_retryNew is { } unsent && _newTask == null && now >= _retryAt) {
            if (_service?.Task.TaskId == unsent.TaskId) await SendServiceAsync(byHand: false).ConfigureAwait(false);
            // 路线换了、取消了，这条不发了：库里可能其实写进去了，补记取消
            else if (!RouteActive || _route!.RouteId != unsent.RouteId) DropRetry();
        }

        // 写权被接管 / 网关正在关闭：不再重发、不再判无进展 / 停稳超时（旧实例不产生误导性故障，交新会话对账）
        if (SendBlocked) return;

        // 回执超时：同号原样重发，最多 MaxResend 次；用尽 → Unknown + 故障，不自动换号再发。
        // 发送门控：停车流程中不重发原运动命令；离线时不发也不计次，回执计时顺延到重新上线
        if (_task is { Status: DeviceTaskStatus.Sent, Payload: not null } t) {
            if (!_online) _sentAt = now;
            else if (_stopping == null && now - _sentAt > TimeSpan.FromMilliseconds(Opt.AckTimeoutMs)) {
                if (_resend < Opt.MaxResend) {
                    _resend++;
                    _sentAt = now;
                    _h.Warn(RmsId, $"任务 {t.WireTaskNo} 回执超时，第 {_resend} 次同号重发");
                    await SendTaskAsync(t).ConfigureAwait(false);
                } else {
                    SaveTask(t with { Status = DeviceTaskStatus.Unknown });
                    Fault("SendUnknown", $"任务 {t.WireTaskNo} 重发 {Opt.MaxResend} 次仍无回执，结果不明，需人工确认");
                    EndService(t.TaskId, false, "回执不明，需人工确认");   // 原地服务结果不明 → 失败交回（活动任务保留，等人工）
                }
            }
        }

        // 无进展：车已回执（Accepted）却停着不动、不在任务中、也不报完成，超过 NoProgressMs → 报故障、任务标 Unknown（不重发、不换号，交人工）
        if (Opt.NoProgressMs > 0 && _task is { Status: DeviceTaskStatus.Accepted, Kind: not DeviceTaskKind.Wait } a && _online && _stopping == null && !_liftRiding
            && now - _progressAt > TimeSpan.FromMilliseconds(Opt.NoProgressMs)) {
            SaveTask(a with { Status = DeviceTaskStatus.Unknown });
            Fault("NoProgress", $"任务 {a.WireTaskNo} 车已回执但 {(now - _progressAt).TotalSeconds:0} 秒无进展（不动、不在任务中、未报完成），结果不明，需人工确认");
            EndService(a.TaskId, false, "无进展，结果不明，需人工确认");
        }

        // Wait 任务本地计时到点
        if (_task is { Kind: DeviceTaskKind.Wait } && now >= _waitUntil && _stopping == null) CompleteTask();

        // 停稳证据超时：报"停稳步不明"，交人工登记（乘梯中不计：提升机带车走时停不下来，乘梯结束后重新起算）
        if (_stopping != null && !_liftRiding && now - _stopBeganAt > TimeSpan.FromMilliseconds(Opt.StopEvidenceTimeoutMs)) {
            Fault("StopUnknown", $"{_stopReason}后 {Opt.StopEvidenceTimeoutMs} ms 内没有停稳证据，停稳步不明");
            FinishStop(withStep: false, evidence: false);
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
    // 推进：收尾取消 → 切换路线 → 问许可 → 下发下一段
    // =====================================================================

    private async Task AdvanceAsync() {
        if (Opt.Shadow) return;
        for (int guard = 0; guard < 32; guard++) {
            if (_invalidateRequestId != null && _task == null && _newTask == null && _stopping == null && _recovered == null) {   // 重启前的任务没对完账：车可能还在走，不能确认已作废
                if (!_online) return;   // 离线期间不发确认，上线后再发
                TryAckInvalidate();
                continue;
            }
            if (FinishCancelIfStopped()) continue;
            if (_stopping != null || _recovered != null || _service != null) return;
            if (TrySwitchPending()) continue;
            MaybeAskPermit();
            if (!RouteActive || _task != null || _newTask != null || !_online) return;
            if (_exec >= _permitted) return;
            if (SendBlocked || Now < _retryAt || _unsaved.Count > 0) return;   // 写权被接管、网关正在关闭、或有状态还没写进库时不发新任务
            // 车停在任务边界、许可还够不到这条直线的自然终点且问询在途 → 先等问询结果，让这条任务尽量长（任务发出后不能延长）
            if (_asking && _permitted < DeviceTaskSplitter.Next(_route!, _exec, _route!.LastStep).ToStep) return;
            if (!await SendNextTaskAsync().ConfigureAwait(false)) return;
        }
    }

    private void TryAckInvalidate() {
        var req = _invalidateRequestId!;
        _invalidateRequestId = null;
        _done = true; _cancelling = false; _askRoute = null;   // _pending 不清：收到作废时已清过，现在有的是之后新派的
        _h.RaiseInvalidated(new VehicleCommandsInvalidated(RmsId, req, true, Cell: _settleCell ?? _cell));
    }

    /// <summary>
    /// 取消时脚下这一格不能停车（层间线口对着的格等，停在那里里面的车出不来）：返回已放行的下一个能停的格是第几步，走到那里再结束。
    /// 能停的、人已放行的路里没有能停的、要先进层间线或轿厢的，返回 null = 就在这里结束
    /// </summary>
    private int? CancelGoesOnTo() {
        if (!_cancelToStop || IsLegalStop(_route!, _exec)) return null;
        for (int s = _exec + 1; s <= Math.Min(_permitted, _route!.LastStep); s++) {
            int c = _route.Poses[s].CellIdx;
            if (LiftOfCell(c) != null || _approach.Any(a => a.Cell == c)) return null;
            if (IsLegalStop(_route, s)) return s;
        }
        return null;
    }

    // 取消收尾：收到过取消且车停在任务边界 → 报 Cancelled(停稳步 = 已执行步)，路线终结
    private bool FinishCancelIfStopped() {
        if (!RouteActive || !_cancelling || _task != null || _newTask != null || _stopping != null) return false;
        if (CancelGoesOnTo() is int to) { _permitted = to; return false; }   // 走到这一步为止，后面已放行的不去了
        _done = true;
        _cancelling = false;
        Progress(new VehicleTaskProgress(RmsId, _route!.RouteId, KernelTaskStatus.Cancelled, _exec));
        return true;
    }

    // 切换到待执行的新路线：车停在任务边界、旧路线已许可步走完（或旧路线已结束）；新路线第 0 步必须是车所在格。中间有还没走的路线，先走它
    private bool TrySwitchPending() {
        if (_pending == null || _task != null || _newTask != null) return false;
        bool oldActive = RouteActive;
        if (oldActive && _exec < _permitted) return false;
        bool mid = _via.TryDequeue(out var via);
        var next = mid ? via.Route : _pending;
        if (!mid) _pending = null;
        int? here = oldActive ? _route!.Poses[_exec].CellIdx : _cell;
        if (next.Poses.Count == 0 || here == null || next.Poses[0].CellIdx != here) {
            // 改路停稳证据：先报旧路线 Cancelled(停稳步)，再报新路线 Rejected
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

    // 问许可：每车最多一个在途问询；没拿到推进按 PermitRetryMs 节流；结果投回本车邮箱合并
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
        catch { r = null; }   // 取走异常，视为 Hold
        if (!RouteActive || !ReferenceEquals(_route, askedFor) || !ReferenceEquals(askRoute, askedFor)) { await AdvanceAsync().ConfigureAwait(false); return; }
        int? to = r switch { SegmentPermitResult.Grant g => g.ToStep, SegmentPermitResult.Truncated tr => tr.ToStep, _ => null };
        bool progressed = false;
        if (to is int v && Math.Min(v, _route!.LastStep) > _permitted) { _permitted = Math.Min(v, _route.LastStep); progressed = true; }
        _lastAskFull = progressed && r is SegmentPermitResult.Grant;
        await AdvanceAsync().ConfigureAwait(false);
        PumpLift();
    }

    // 选段尾：一直问到这条直线的自然终点（下一个拐点拐出后的第一个合法停点），没有拐点问到终点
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
    // 下发
    // =====================================================================

    /// <summary>
    /// 现在能不能给车发从 from 这一格做起的指令，返回不能发的原因，null = 能发。行走、取放货、换层、设坐标、超时补发都先问它：
    /// 车在手动、报着故障，或实际不在这一格（停着等的时候被人开走了），都不发，好了、回来了再接着发。
    /// 提升机轿厢跨层算同一格：乘梯后车可能还报着原来那层
    /// </summary>
    private string? NotReady(int from) =>
        _lastFaultKey == "Manual" ? "车在手动"
        : _lastFaultKey != null ? "车报着故障"
        : _cell is not int at ? "车位置不明"
        : at == from || LiftOfCell(at) is int lift && lift == LiftOfCell(from) ? null
        : $"车在格 {at}，不在这条指令的起点 {from}";

    private string? _heldWhy;   // 上次没发是因为什么，同一原因只记一次日志
    private bool Held(int from) {
        var why = NotReady(from);
        if (why != null && why != _heldWhy) _h.Log(RmsId, $"指令先不发：{why}，好了自动接着发");
        _heldWhy = why;
        return why != null;
    }

    /// <summary>
    /// 车停在任务边界：在已许可范围内切出下一段 → 先落库（Sent）→ 再发帧（先库后发；落库失败不发）。每次只发一段
    /// </summary>
    private async Task<bool> SendNextTaskAsync() {
        if (_liftResume != null) return false;   // 重启前的换层还没接上：不动车
        var route = _route!;
        if (Held(route.Poses[_exec].CellIdx)) return false;
        var (kind, to) = DeviceTaskSplitter.Next(route, _exec, _permitted);
        if (kind == DeviceTaskKind.Straight && Opt.MaxSegmentCells > 0 && to - _exec > Opt.MaxSegmentCells) {
            // 单段格数上限：在上限内取最远合法停点切开
            int cut = _exec + Opt.MaxSegmentCells;
            while (cut > _exec + 1 && !IsLegalStop(route, cut)) cut--;
            to = cut;
        }
        var now = Now;
        int from = route.Poses[_exec].CellIdx;

        // 换层进车分两段（docs/提升机换层重构设计.md 第四节第 2~4 步）：这段要驶入起始层梯格时，
        // 车还没到梯前一格（层间线）→ 这段只发到梯前一格，停下；
        // 已停在梯前一格 → 等进车门控（取车完成先应答；空闲 + 无物 + 到位 + 允许进车），满足才发驶入提升机这段。
        if (kind == DeviceTaskKind.Straight && !_cancelling && RideStepOf(route, _exec) is int ride && ride - 1 > _exec) {
            bool enter = to >= ride - 1;
            // 换层还没开始（等提升机租约 / 等提升机上别的换层组结束 / 建指令组）：先不往梯口走，也不开到不能停的格上转弯（层间线口对着的格），停在那里里面的车出不来
            if ((enter || !IsLegalStop(route, to)) && !(_lift is { Group: not null, Dropped: false } lr && lr.RouteId == route.RouteId)) {
                if (_h.Lift == null || _h.LiftLog == null) return await FailNoLiftAsync(route).ConfigureAwait(false);
                return false;
            }
            if (enter && ride - 2 > _exec) to = Math.Min(to, ride - 2);   // 先到层间线停下
            else if (enter && _lift!.Phase != LiftPhase.EntryReady) { RequestLiftEntry(_lift); return false; }
        }
        // 车在轿厢里却没有换层记录（比如被人删了）：提升机停没停在这一层、让不让出车都说不清，不发驶出，等人用遥控开出来
        if (kind == DeviceTaskKind.Straight && LiftOfCell(from) is int cabin && _lift?.LiftId != cabin) {
            const string why = "车在提升机轿厢里，没有换层记录，不能确认提升机停在本层，请用遥控把车开出来再登记位置";
            Fault("LiftCellBlocked", $"路线 {route.RouteId} 不下发：{why}");
            FailRoute(why);
            return false;
        }
        // 最后一道拦截：只有本次换层、进车门控已满足，才许开进提升机格；别的任何路线（让路、人工移车）经过或停到提升机格都不发
        if (kind == DeviceTaskKind.Straight)
            for (int s = _exec + 1; s <= to; s++) {
                if (LiftOfCell(route.Poses[s].CellIdx) == null || LiftOfCell(from) != null) continue;
                if (_lift is { Phase: LiftPhase.EntryReady } ok && ok.RouteId == route.RouteId && s == ok.RideStep - 1) continue;
                Fault("LiftCellBlocked", $"路线 {route.RouteId} 要开进提升机格 {route.Poses[s].CellIdx}，但不是换层，已拦下");
                FailRoute("不是换层，不许开进提升机格");
                return false;
            }
        var act = route.Actions[to];
        int toCell = route.Poses[to].CellIdx;
        // 重启后接着换层、车已在目标层轿厢里：重新确认出车门控后才驶出
        if (_lift is { Resumed: true } rl && rl.Phase != LiftPhase.ExitReady && act?.Kind != MoveKind.ChangeLayer && LiftOfCell(from) == rl.LiftId) return false;

        // 上次落库失败（提交结果不明）→ 同一条路线沿用原 TaskId 重试（按 TaskId 幂等写），许可变长、终点变了也一样；路线换了的先把旧的记取消。
        // 换新号盲插会撞上旧的那条：库里一台车只能有一条在用的指令
        if (_retryNew?.RouteId != route.RouteId) DropRetry();
        if (_unsaved.Count > 0) return false;   // 旧的那条的取消还没写进库
        long taskId = _retryNew?.TaskId ?? _h.NextTaskId();
        var task = new DeviceTask(taskId, RmsId, route.RouteId, _taskSeq + 1, kind, _exec, to, from, toCell, route.Poses[to].Axis, DeviceTaskStatus.Sent, now);

        if (kind == DeviceTaskKind.Wait) {
            return await SaveNewAsync(task, () => OnRouteStill(task), () => {
                _waitUntil = Now + TimeSpan.FromMilliseconds(_h.Map.TickMs * (task.ToStep - task.FromStep));   // Wait 不发车，本地计时（1 步 = 1 拍）
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }

        if (act?.Kind == MoveKind.ChangeLayer) return await StartLiftAsync(task).ConfigureAwait(false);

        var cmdKind = kind == DeviceTaskKind.Straight ? VehicleCommandKind.Move
            : act?.Kind == MoveKind.PickUp ? VehicleCommandKind.PickUp
            : act?.Kind == MoveKind.DropOff ? VehicleCommandKind.DropOff
            : throw new InvalidOperationException($"第 {to} 步动作 {act?.Kind} 不能下发");
        return await EncodeSaveSendAsync(task, new VehicleCommand(cmdKind, 0, from, toCell, task.Axis, Loaded)).ConfigureAwait(false);
    }

    /// <summary>
    /// 取下一个协议任务号（1～255 循环），并避开车当前正在上报的任务号：协议只回 1 字节任务号，新号若等于车上残留的旧号
    /// （无活动任务重启后从 1 发号、255 回绕），车上一帧旧的"该号完成"就会被误判成新任务完成。发号前车一定已上线（_last 必有），
    /// 且 TCP 帧有序，避开当前上报号后，之后再出现的该号回执只能来自本次下发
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

    // 编码（取下一任务号）→ 落库 → 发帧；编码失败 = 段不合协议：报失败、停在原地，不重试
    private async Task<bool> EncodeSaveSendAsync(DeviceTask task, VehicleCommand cmd) {
        int no = AllocateNextWireTaskNo();
        EncodedCommand enc;
        try { enc = await _h.Codec.EncodeAsync(RmsId, cmd with { TaskNo = no }).ConfigureAwait(false); }
        catch (Exception ex) {
            Fault("EncodeError", $"路线 {task.RouteId} 第 {task.FromStep}～{task.ToStep} 步不能编码下发：{ex.Message}");
            FailRoute("段不合协议：" + ex.Message);
            return false;
        }
        foreach (var w in enc.Warnings) _h.Warn(RmsId, w);
        var t = task with { WireTaskNo = no, Payload = Convert.ToHexString(enc.Frame) };
        return await SaveNewAsync(t, () => OnRouteStill(t) && !Held(t.FromCell), async () => {   // 写库这一会儿车走开了、出故障了：没发出去，撤回，好了、回来了再发
            NoteSent(no);
            ReportExecuting(task.RouteId);
            await SendTaskAsync(t).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>写库这一会儿路线没换、没取消、没作废，这条指令还该发。车在轿厢里的（换层）、停在不能停的格上的，取消了也要接着做完</summary>
    private bool OnRouteStill(DeviceTask t) =>
        RouteActive && _route!.RouteId == t.RouteId && _exec == t.FromStep && _invalidateRequestId == null
        && (t.Kind == DeviceTaskKind.InPlace || _stopping == null && (!_cancelling || t.ToStep <= CancelGoesOnTo()));

    /// <summary>新任务已落库、马上发帧：记任务号，回执计时和重发次数从头算</summary>
    private void NoteSent(int no) {
        _lastTaskNo = no;
        _sentAt = Now;
        _resend = 0;
        _jump = null;
        _staleWarned.Clear();
    }

    private static readonly TimeSpan SlowWrite = TimeSpan.FromSeconds(5);   // 写了这么久还没结果，按写不进提示

    private Task Save(DeviceTask t) {
        try { return _h.Store.SaveAsync(t); }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    /// <summary>写库不占着本车邮箱（卡住时位置照收、身后的格照放）：有结果了投回来接着做</summary>
    private void WhenSaved(Task save, Func<Task> then) {
        if (_writing++ == 0) _writingSince = Now;
        _h.PostWhenDone(RmsId, save, async () => {
            if (--_writing > 0) _writingSince = Now;
            await then().ConfigureAwait(false);
            await AdvanceAsync().ConfigureAwait(false);
            PumpLift();
        });
    }

    /// <summary>
    /// 新任务先写库、写成了才发。当场写成的当场发，返回发了没有。写成时已经不该发、发不了（wanted = false）的补记取消；failed 的参数：写成了没有；
    /// 没写成的不发、稍后重试：可能是"已提交但结果不明"，记下这条任务，同一段重试沿用原 TaskId
    /// </summary>
    private async Task<bool> SaveNewAsync(DeviceTask t, Func<bool> wanted, Func<Task> send, Action<bool>? failed = null) {
        _newTask = t;
        var save = Save(t);
        if (!save.IsCompleted) { WhenSaved(save, Done); return false; }
        await Done().ConfigureAwait(false);
        return _task?.TaskId == t.TaskId;

        async Task Done() {
            _newTask = null;
            if (save.IsCompletedSuccessfully) {
                if (_retryNew?.TaskId == t.TaskId) _retryNew = null;
                DbWritten();
                _taskSeq = t.Seq;   // 写进库就算用掉了，不发、撤回也一样：再用同一个序号会和库里那条撞上，一直写不进
                if (SendBlocked) return;   // 写权被接管、网关正在关闭：留给重启后对账
                if (!wanted()) { EndUnsent(t); failed?.Invoke(true); return; }
                _task = t;
                await send().ConfigureAwait(false);
                return;
            }
            var ex = save.Exception?.GetBaseException() ?? new TaskCanceledException("写库被取消");
            if (ex is KernelWriterFencedException fenced) OnFenced(fenced);
            else {
                _retryNew = t;
                DbFailed(ex);
                _h.Warn(RmsId, $"设备任务落库失败，不下发，稍后按原任务号 {t.TaskId} 重试：{ex.Message}");
            }
            failed?.Invoke(false);
        }
    }

    /// <summary>没发给过车的任务记取消（不带任务号 = 没发过），免得一直当成已发出</summary>
    private void EndUnsent(DeviceTask t) => EndTask(t with { WireTaskNo = null }, DeviceTaskStatus.Cancelled);

    /// <summary>等着重试的新任务不发了（路线换了、取消了）：库里可能其实写进去了，补记取消</summary>
    private void DropRetry() {
        if (_retryNew is not { } t) return;
        _retryNew = null;
        EndUnsent(t);
    }

    /// <summary>
    /// 改任务状态：内存马上改，写库排队，同一任务只写最新状态、旧状态不会盖掉终态；写成前不发新任务（AdvanceAsync 门控）。
    /// 没写进的限频补写；进程重启时以库里的旧状态取回，按第一帧对账
    /// </summary>
    private void SaveTask(DeviceTask t) {
        if (_task?.TaskId == t.TaskId) _task = t;
        if (_fenced) return;
        if (!UnsavedIsFinal(t)) _unsaved[t.TaskId] = t;
        FlushUnsaved();
    }

    private void EndTask(DeviceTask t, DeviceTaskStatus status) => SaveTask(t with { Status = status, FinishedUtc = Now });

    /// <summary>把还没写进库的状态写进去，一次一条</summary>
    private void FlushUnsaved() {
        while (_flushing is null && _unsaved.Count > 0) {
            var t = _unsaved.Values.First();
            var save = Save(t);
            if (!save.IsCompleted) {
                _flushing = (t, save);
                WhenSaved(save, () => { _flushing = null; if (Flushed(t, save)) FlushUnsaved(); return Task.CompletedTask; });
            }
            else if (!Flushed(t, save)) return;
        }
    }

    private bool Flushed(DeviceTask t, Task save) {
        if (save.IsCompletedSuccessfully) {
            if (_unsaved.TryGetValue(t.TaskId, out var latest) && ReferenceEquals(latest, t)) _unsaved.Remove(t.TaskId);   // 写的这一会儿又变过的，再写一次
            if (t.Status == DeviceTaskStatus.Completed) EndService(t.TaskId, true, "完成");
            DbWritten();
            return true;
        }
        var ex = save.Exception?.GetBaseException() ?? new TaskCanceledException("写库被取消");
        if (ex is KernelWriterFencedException fenced) { OnFenced(fenced); return false; }
        DbFailed(ex);
        _h.Warn(RmsId, $"设备任务 {t.TaskId} 状态 {t.Status} 落库失败，稍后补写，补写成功前不发新任务：{ex.Message}");
        return false;
    }

    /// <summary>已记下待补写的是终态、这次却是非终态：旧状态，不能盖掉它</summary>
    private bool UnsavedIsFinal(DeviceTask t) => _unsaved.TryGetValue(t.TaskId, out var old) && IsFinal(old.Status) && !IsFinal(t.Status);

    private static bool IsFinal(DeviceTaskStatus s) => s is DeviceTaskStatus.Completed or DeviceTaskStatus.Cancelled;

    private void RetryLater() => _retryAt = Now + TimeSpan.FromMilliseconds(Opt.PermitRetryMs);

    /// <summary>指令台账没写进：稍后重试，车先不发新指令；连续满 1 分钟都写不进才报故障（用户定的口径：短暂出错自己会好，不报）</summary>
    private void DbFailed(Exception ex) {
        if (_dbBadSince == null || Now - _retryAt > TimeSpan.FromMinutes(1)) { _dbBadSince = Now; _dbTold = false; }   // 离上次出错太久，不算连续
        RetryLater();
        if (_dbTold || Now - _dbBadSince.Value < TimeSpan.FromMinutes(1)) return;
        _dbTold = true;
        Fault("PersistFailed", $"指令台账一直写不进库，已持续 1 分钟，车先停着等，写进后自动接着做：{ex.Message}");
    }

    // 写进了就马上接着发，不等重试的时刻：空等的那一会儿车停着没指令，会被当成空闲
    private void DbWritten() { if (_unsaved.Count == 0) { _dbBadSince = null; _dbTold = false; _retryAt = DateTime.MinValue; } }

    /// <summary>网关关闭前最后一项：未被接管时把还没写进库的设备任务状态写完（失败只记日志，交重启对账兜底）</summary>
    public async Task FlushOnShutdownAsync() {
        if (_flushing is { } f) { await Settle(f.Save).ConfigureAwait(false); _flushing = null; Flushed(f.Task, f.Save); }
        foreach (var t in _unsaved.Values.ToList()) {
            var save = Save(t);
            await Settle(save).ConfigureAwait(false);
            if (!Flushed(t, save)) return;
        }

        static Task Settle(Task t) => t.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    // 台账按写权令牌拒写 = 新会话已接管，重试永远不会成功：丢掉补写义务和待重试任务，只记一次日志，之后不再发新任务
    private void OnFenced(KernelWriterFencedException ex) {
        _unsaved.Clear();
        _dbBadSince = null;
        _retryNew = null;
        if (_fenced) return;
        _fenced = true;
        _h.Warn(RmsId, $"写权已被新实例接管，放弃设备任务补写，本实例不再发新任务：{ex.Message}");
    }

    // 发送口栅栏：写权被新会话接管（_fenced）或网关正在关闭时一律不发；链路已封口（ObjectDisposedException）只记一次说明，不当成"回执超时后重发"
    private bool SendBlocked => _fenced || _h.IsDisposing;

    // 发过一次、等回执这一会儿车出了故障或被开走的不再补发，照样按没回执计次：车收没收到说不清，次数用完报故障，由内核按车停稳的位置收尾，不会一直等
    private async Task SendTaskAsync(DeviceTask t) {
        if (SendBlocked) { _h.Log(RmsId, "本实例已被接管或网关正在关闭，不发帧"); return; }
        if (Held(t.FromCell)) return;
        try { await WriteFrameAsync(Convert.FromHexString(t.Payload!)).ConfigureAwait(false); }
        catch (ObjectDisposedException ex) { _h.Log(RmsId, $"链路已封口，不发帧：{ex.Message}"); }
        catch (Exception ex) { _h.Warn(RmsId, $"发帧失败（回执超时后同号重发）：{ex.Message}"); }
    }

    /// <summary>写给车，最多等 3 秒：对端一直不读、缓冲写满时不能把本车邮箱卡住</summary>
    private Task WriteFrameAsync(byte[] frame) {
        _lastSendAt = Now;
        return _h.Link.SendAsync(RmsId, frame).WaitAsync(TimeSpan.FromSeconds(3));
    }

    // 本段完成：已执行步推到段终点；原地动作带已完成步（同格步只能靠它推进）；末段 → Completed
    private void CompleteTask() {
        var t = _task!;
        var route = _route;
        _task = null;
        EndTask(t, DeviceTaskStatus.Completed);
        EndService(t.TaskId, true, "完成");   // 原地服务完成交回调用方（不涉及路线）
        if (route == null || route.RouteId != t.RouteId || _done) return;
        _cell = t.ToCell;   // 停下的这一格可能没扫到码（按逻辑坐标认的完成），下一段要从这一格起步
        if (t.Kind == DeviceTaskKind.Straight) ReportAlong(t.ToStep);   // 段内还没确认到的格逐格补报（已确认的步已推进，不重复）
        _exec = Math.Max(_exec, t.ToStep);
        _axis = route.Poses[_exec].Axis;
        if (t.IsInPlace) ReportInPlace(route, t.ToStep);
        if (_exec >= route.LastStep) { _done = true; _cancelling = false; Completed(route.RouteId); }
    }

    // =====================================================================
    // 停车流程（取消 / 失败 / 作废）：等停稳证据后按停稳步收尾
    // =====================================================================

    private void BeginStop(string kind, string reason, string? faultCode = null) {
        if (_stopping != null) return;
        _stopping = kind;
        _stopReason = reason;
        _stopBeganAt = Now;
        _settleCount = 0; _settleCell = null;   // 停稳证据从现在重新计
        if (faultCode != null) Fault(faultCode, reason);
    }

    /// <param name="evidence">false = 停稳证据超时（没有证据）</param>
    private void FinishStop(bool withStep = true, bool evidence = true) {
        var kind = _stopping;
        var reason = _stopReason;
        _stopping = null; _stopReason = null;
        int? stopStep = withStep && _settleCell is int c ? StepOfCell(c) : null;
        if (_task != null) {
            var t = _task;
            if (!evidence) {
                // 等不到停稳证据（作废 / 取消 / 失败一律）→ 车上这条任务是否已停、是否走完都不明：活动任务标 Unknown 并保留（不清、不释放、不误标 Cancelled），
                // 台账与车端保持"结果不明"；作废报失败，取消 / 失败按停稳步不明（StopUnknown 故障）收尾路线，交人工核实后重新登记
                SaveTask(t with { Status = DeviceTaskStatus.Unknown });
                EndService(t.TaskId, false, reason == null ? "停稳证据超时，结果不明" : $"{reason}：停稳证据超时，结果不明");
            } else {
                _task = null; _liftRiding = false;
                // 没发急停时车会把这段走完——车报本任务完成且完成证据成立就按完成记账（台账与实际一致），停稳步取本段终点
                bool doneOnCar = evidence && t.WireTaskNo is int no && _last is { } ls && ls.TaskNo == no
                                 && ls.TaskResult == VehicleTaskResult.Success && IsTaskDone(t, ls);
                EndTask(t, doneOnCar ? DeviceTaskStatus.Completed : DeviceTaskStatus.Cancelled);
                EndService(t.TaskId, doneOnCar, doneOnCar ? "完成" : reason ?? "停车");   // 原地服务被停车流程终止（车报异常等）→ 失败交回
                if (doneOnCar && _route is { } r && r.RouteId == t.RouteId && !_done) {
                    stopStep = t.ToStep;
                    _cell = t.ToCell;
                    if (t.IsInPlace) ReportInPlace(r, t.ToStep);
                }
            }
        }
        if (stopStep is int s && RouteActive) { ReportAlong(s); _exec = Math.Max(_exec, s); }
        if (kind == "Invalidate") {
            // 作废成功的确认在 AdvanceAsync 里发（活动任务已作废、车已停稳）；没有停稳证据 → 立即报作废失败，内核拒绝这次登记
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

    // 停稳格对应的步：在 [已执行步, 当前段终点 / 已许可步] 内找该格的最小步号；找不到返回 null（不猜，交内核收尾 / 人工）
    private int? StepOfCell(int cell) {
        if (_route == null) return null;
        int hi = Math.Min(_route.LastStep, Math.Max(_permitted, _exec));
        for (int k = _exec; k <= hi; k++) if (_route.Poses[k].CellIdx == cell) return k;
        return null;
    }

    // =====================================================================
    // 重启对账
    // =====================================================================

    /// <summary>
    /// 重启前的活动任务与车对账：车报同号完成 → 补记完成；车有空闲证据 → 任务已不在车上，记取消（位置由内核按空闲证据登记）；
    /// 车还在动 / 任务中 → 继续等；停着却说不清（收到未动、申请自恢复、没有条码等）超过 StopEvidenceTimeoutMs → 标结果不明并报故障
    /// </summary>
    private void ReconcileRecovered(VehicleStatus s) {
        var t = _recovered!;
        if (t.Kind == DeviceTaskKind.Wait) { _recovered = null; EndTask(t, DeviceTaskStatus.Cancelled); return; }
        if (s.TaskNo == t.WireTaskNo && s.TaskResult == VehicleTaskResult.Success && Settled && (t.Kind == DeviceTaskKind.InPlace || IsTaskDone(t, s))) {
            _recovered = null;
            EndTask(t, DeviceTaskStatus.Completed);
            _h.Log(RmsId, $"重启对账：任务 {t.WireTaskNo} 车上已完成，补记完成");
            return;
        }
        // 乘梯这一段没给车发过帧（无任务号），或车停在要接着做的那台提升机轿厢里、已空闲、这条任务不在车上 → 记取消，换层由"重启后接着换层"续上
        bool neverSent = Settled && t.WireTaskNo == null;
        bool inResumeCabin = _liftResume is { } lg && Settled && _settleCell is int lc && LiftOfCell(lc) == lg.LiftId && IdleOnCar(s);
        if (neverSent || inResumeCabin || IdleEvidence(s)) {
            _recovered = null;
            EndTask(t, DeviceTaskStatus.Cancelled);
            _h.Log(RmsId, $"重启对账：库里活动任务号 {t.WireTaskNo}，车上报 {s.TaskNo}（结果 {s.RawTaskResult}）且空闲停稳在 Cell{s.Cell}，任务已不在车上，记取消");
            return;
        }
        if (_recoverSince == null || s.Moving || s.Run is VehicleRunState.Busy or VehicleRunState.ManualMoving) { _recoverSince = Now; return; }
        if (Now - _recoverSince.Value <= TimeSpan.FromMilliseconds(Opt.StopEvidenceTimeoutMs)) return;
        // 留作当前任务：库里它还算在用的指令，丢掉的话之后的指令一直写不进；车空闲了由内核来作废。换层还没接上的不报空闲，留着接着对账
        t = t with { Status = DeviceTaskStatus.Unknown };
        if (_liftResume == null) { _recovered = null; _task = t; }
        else { _recovered = t; _recoverSince = DateTime.MaxValue; }
        SaveTask(t);
        Fault("RecoverMismatch", $"重启对账：库里活动任务号 {t.WireTaskNo}，车上报 {s.TaskNo}（结果 {s.RawTaskResult}、状态 {s.RawCarStatus}），{Opt.StopEvidenceTimeoutMs} ms 内不能证明车空闲，标为结果不明");
    }

    // =====================================================================
    // 自恢复：人工确认回退距离后调用，不走路线
    // =====================================================================

    public async Task SendSelfRecoverAsync(int backMm) {
        if (_fenced) throw new InvalidOperationException("写权已被新实例接管，不能下发自恢复");
        if (_h.IsDisposing) throw new ObjectDisposedException(nameof(TcpVehicleGateway), "网关正在关闭，不能下发自恢复");
        // 原指令没结束就发自恢复，原指令回执超时会按旧号重发，车可能当成新指令执行
        if (!_online) throw new InvalidOperationException("车不在线，不能下发自恢复");
        if (_lift != null || _liftResume != null) throw new InvalidOperationException("车正在换层，或重启前的换层还没接上，不能下发自恢复");
        if (RouteActive || _pending != null || _stopping != null || _recovered != null || _newTask != null || _retryNew != null || _service != null || _task is { Status: DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted })
            throw new InvalidOperationException("车上还有没结束的指令，不能下发自恢复，等它结束后再试");
        int here = _cell ?? throw new InvalidOperationException("车位置未知，不能下发自恢复");
        int no = AllocateNextWireTaskNo();
        var enc = await _h.Codec.EncodeAsync(RmsId, new VehicleCommand(VehicleCommandKind.SelfRecover, no, here, here, _axis, Loaded, backMm)).ConfigureAwait(false);
        _lastTaskNo = no;
        await WriteFrameAsync(enc.Frame).ConfigureAwait(false);   // 没发出去就抛给人工接口，不能回“已下发”
        _h.Log(RmsId, $"下发自恢复：回退 {backMm} mm，任务号 {no}");
    }

    // =====================================================================
    // 上报工具
    // =====================================================================

    /// <summary>
    /// 条码确认到新格：在当前直线段 (已执行步, 段终点] 内找到该格，逐格补发确认（一帧跨多格）；不在段内（无路线 / 原地 / 意外位置）原样上报该格，由内核按越界规则判定。
    /// 两种多半是误读，先不报、以下次为准：漏了 2 格以上的（漏扫一般只漏一格），下一次又读到这一格或更前面的才认；已许可、但在本段终点以后的，车还没收到那一段指令，开不到那里
    /// </summary>
    private void ReportPosition(int cell) {
        var jump = _jump;
        _jump = null;
        if (RouteActive && _task is { Kind: DeviceTaskKind.Straight } t) {
            var poses = _route!.Poses;
            int k = _exec + 1;
            while (k <= _permitted && poses[k].CellIdx != cell) k++;
            if (k <= t.ToStep) {
                if (k > _exec + 2 && !(k >= jump)) { _jump = k; return; }
                _forcePosition = false;
                ReportAlong(k, jump is int j ? poses[j].CellIdx : null);
                return;
            }
            if (poses[_exec].CellIdx == cell) { _forcePosition = false; Position(poses[_exec], _route.RouteId); return; }
            if (k <= _permitted) return;
        }
        _forcePosition = false;
        var layer = _h.Map.LayerOf(cell);
        Position(new Pose(layer, cell, _axis), RouteActive && _task != null ? _route!.RouteId : null);
    }

    // 把已执行步推进到 k，途经的每一格各报一条 Confirmed。车扫到后面的格、或报了完成才知道前面漏扫了，漏的格在这里一起补上
    private void ReportAlong(int k, int? read = null) {
        var route = _route!;
        var passed = Enumerable.Range(_exec + 1, Math.Max(0, k - _exec)).Select(s => route.Poses[s].CellIdx).Where(c => c != route.Poses[_exec].CellIdx).Distinct().ToList();
        var missed = passed.Where(c => c != _last?.Cell && c != read).ToList();
        foreach (int c in passed) _h.CountScan(RmsId, c, missed.Contains(c));
        if (missed.Count > 0) _h.Log(RmsId, $"漏扫：格 {string.Join("、", missed)} 没收到格码，已补报（路线 {route.RouteId}）");
        int from = route.Poses[_exec].CellIdx;
        for (int s = _exec + 1; s <= k; s++)
            if (route.Poses[s].CellIdx != route.Poses[s - 1].CellIdx) Position(route.Poses[s], route.RouteId);
        if (k > _exec) { _exec = k; _axis = route.Poses[k].Axis; }
        // 车自己开出了轿厢：还是原来的路线，或者在轿厢里恢复以后换的新路线
        if (_lift is { Phase: LiftPhase.ExitReady } lr && passed.Count > 0 && (lr.RouteId == route.RouteId ? _exec > lr.RideStep : LiftOfCell(from) == lr.LiftId)) lr.Out = true;
    }

    private void Position(Pose pose, string? routeId) {
        if (!_online) return;
        _lastReportedCell = pose.CellIdx;
        var cap = _h.Model.PositionReporting;
        _h.RaisePosition(new VehiclePositionEvent(RmsId, routeId, ++_seq, cap.HasDeviceTime ? Now : null, PositionSource.CellArrival, pose, true, false));
    }

    private void Progress(VehicleTaskProgress p) {
        if (!_online && _lastFrameAt != default) { _missed.Add(p); return; }   // 离线期间积压，上线后补发
        _h.RaiseProgress(p);
    }

    // 每条路线只报一次执行中
    private void ReportExecuting(string routeId) {
        if (_executingReported) return;
        _executingReported = true;
        Progress(new VehicleTaskProgress(RmsId, routeId, KernelTaskStatus.Executing));
    }

    // 原地动作（取 / 放 / 换层）做完：同格步只能靠完成步推进
    private void ReportInPlace(Route route, int step) {
        Position(route.Poses[step], route.RouteId);
        Progress(new VehicleTaskProgress(RmsId, route.RouteId, KernelTaskStatus.Executing, CompletedStep: step));
    }

    // 路线走不下去：按失败结束，停在已执行步
    private void FailRoute(string reason) {
        _done = true;
        Progress(new VehicleTaskProgress(RmsId, _route!.RouteId, KernelTaskStatus.Failed, _exec, reason));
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

    // 故障判定：管制 / 手动 → Manual；异常态、顶升异常、告警位 → 故障码列表；同一故障只报一次，消除后再出现再报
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

    // 只提示的告警码（电量低、需保养等）：变化时记日志，不报故障、不冻结车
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
        bool moving = _last?.Moving == true;
        bool changed = _sentLoad != _load || _sentCharging != _charging || _sentMoving != moving || Math.Abs(_sentBattery - _battery) >= 1;
        if (!force && !changed && now - _lastTelemetryAt < TimeSpan.FromMilliseconds(moving ? Math.Min(MovingPeriodMs, Opt.TelemetryPeriodMs) : Opt.TelemetryPeriodMs)) return;
        _sentLoad = _load; _sentBattery = _battery; _sentCharging = _charging; _sentMoving = moving; _lastTelemetryAt = now;
        _h.RaiseTelemetry(new VehicleTelemetry(RmsId, _battery, _load, Charging: _charging, Moving: moving));
    }
}
