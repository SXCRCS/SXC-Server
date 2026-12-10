using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Kean.Domain.Kernel.Vehicles;

/// <summary>
/// shk：TCP 车辆网关（线 D）：实现内核的下发端口与上报端口，订阅段许可推送；每车一个执行器 + 一个邮箱。
/// shk：内核命令（单写者循环线程）、链路收帧（连接消费线程）、定时（定时器线程）、外部异步结果（许可 / 乘梯）都只投进该车邮箱就返回，
/// shk：由该车一个处理循环串行执行 → 单车状态无锁、不与内核互等（C-1：端口方法只入队，不等 ACK）。事件订阅者异常只记日志，不抛回执行器【迁移方案§2.3.11 第二节】
/// </summary>
public sealed class TcpVehicleGateway : IVehicleCommandPort, IVehicleEventPort, IExecutorHost, IAsyncDisposable {
    private sealed class Mailbox {
        public readonly Channel<Func<Task>> Queue = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
        public Task Loop = Task.CompletedTask;
        public int TickQueued;
        public long LastDepthWarn = long.MinValue / 4;
    }

    private readonly ConcurrentDictionary<int, VehicleExecutor> _exec = new();
    private readonly ConcurrentDictionary<int, Mailbox> _boxes = new();
    private readonly Action<string>? _log;
    private Timer? _timer;
    private long _taskId;
    private int _pending;
    private ISegmentPermitPort? _permits;
    private bool _disposed;

    public TcpVehicleGateway(SiteMap map, IVehicleAdapter model, IVehicleCodec codec, IVehicleLink link, IDeviceTaskStore store,
                             IClock clock, VehicleGatewayOptions? options = null, ILiftPort? lift = null, Action<string>? log = null)
    {
        Map = map; Model = model; Codec = codec; Link = link; Store = store; Clock = clock; Options = options ?? new(); Lift = lift; _log = log;
        // shk：设备任务号：毫秒时间戳 × 1000 起步、进程内递增；重启后从新的时间戳起，不与库里旧号冲突（库里 task_id 是主键）
        _taskId = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * 1000;
        link.FrameReceived += (rms, frame) => { if (_exec.TryGetValue(rms, out var e)) Post(rms, () => e.OnFrameAsync(frame)); else Log(rms, "收到未登记车的帧，丢弃"); };
        link.Disconnected += rms => { if (_exec.TryGetValue(rms, out var e)) Post(rms, e.OnDisconnectedAsync); };
        if (Options.TimerMs > 0) _timer = new Timer(_ => TickAll(), null, Options.TimerMs, Options.TimerMs);
    }

    // ---------- IExecutorHost ----------
    public IVehicleCodec Codec { get; }
    public IVehicleLink Link { get; }
    public IDeviceTaskStore Store { get; }
    public ISegmentPermitPort? Permits => _permits;
    public ILiftPort? Lift { get; set; }
    public IClock Clock { get; }
    public VehicleGatewayOptions Options { get; }
    public SiteMap Map { get; }
    public IVehicleAdapter Model { get; }
    long IExecutorHost.NextTaskId() => Interlocked.Increment(ref _taskId);

    /// <summary>shk：投一项工作到该车邮箱（首次投递时启动该车处理循环）</summary>
    public void Post(int rmsId, Func<Task> work) {
        if (_disposed || !_boxes.TryGetValue(rmsId, out var box)) return;
        Interlocked.Increment(ref _pending);
        if (!box.Queue.Writer.TryWrite(work)) { Interlocked.Decrement(ref _pending); return; }
        WarnIfBacklogged(rmsId, box);
    }

    // shk：邮箱积压告警：只告警不丢弃（停稳证据要数连续帧、任务回执可能只在某一帧出现，丢帧会漏判）；10 秒内同车只告警一次
    private void WarnIfBacklogged(int rmsId, Mailbox box) {
        int limit = Options.MailboxWarnDepth;
        if (limit <= 0) return;
        int depth = box.Queue.Reader.Count;
        if (depth < limit) return;
        long now = Environment.TickCount64, last = Interlocked.Read(ref box.LastDepthWarn);
        if (now - last < 10000 || Interlocked.CompareExchange(ref box.LastDepthWarn, now, last) != last) return;
        Log(rmsId, $"邮箱积压 {depth} 项（阈值 {limit}），内核处理跟不上上报，检查写库 / 发帧耗时");
    }

    /// <summary>
    /// shk：上行入口（生产）：原程序 AutoReceiveTcpCommandHandler 用原驱动解码、规范化后投进该车邮箱，只入队就返回，不等处理（不拖住原连接的消费循环和心跳应答）；
    /// shk：未登记的车、网关已关闭时静默丢弃
    /// </summary>
    public void PostStatus(int rmsId, VehicleStatus status) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnStatusAsync(status));
    }

    /// <summary>shk：上行入口（生产）：原连接报该车断开，投进该车邮箱立即离线（与状态帧同一顺序）</summary>
    public void PostOffline(int rmsId) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, e.OnDisconnectedAsync);
    }

    void IExecutorHost.PostWhenDone(int rmsId, Task external, Func<Task> work) {
        Interlocked.Increment(ref _pending);
        external.ContinueWith(_ => { Post(rmsId, work); Interlocked.Decrement(ref _pending); }, TaskScheduler.Default);
    }

    private async Task RunAsync(int rmsId, Mailbox box) {
        await foreach (var work in box.Queue.Reader.ReadAllAsync().ConfigureAwait(false)) {
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { Log(rmsId, $"执行器异常：{ex}"); }
            finally { Interlocked.Decrement(ref _pending); }
        }
    }

    public void Log(int rmsId, string message) { try { _log?.Invoke($"[车{rmsId}] {message}"); } catch { } }

    // ---------- 车辆登记、许可端口、重启对账 ----------

    /// <summary>shk：登记一台车（内核车号）；重复登记忽略</summary>
    public void AddVehicle(int rmsId) {
        var box = new Mailbox();
        if (!_boxes.TryAdd(rmsId, box)) return;
        _exec[rmsId] = new VehicleExecutor(rmsId, this);
        box.Loop = Task.Run(() => RunAsync(rmsId, box));
    }

    /// <summary>shk：重新通告某车（内核刚登记它之后调用）：投进该车邮箱，下一帧重发上线、位置、遥测；未登记的车忽略【迁移方案§2.3.12 E-1】</summary>
    public void Reannounce(int rmsId) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, e.ReannounceAsync);
    }

    /// <summary>
    /// shk：原地取 / 放货（顶升 / 放下），业务桥接在段完成后调用；投进该车邮箱执行，返回车的完成结果（条件不满足立即返回原因）【迁移方案§2.3.12 E-3】
    /// </summary>
    public Task<VehicleServiceResult> ServiceAsync(int rmsId, MoveKind kind) {
        if (!_exec.TryGetValue(rmsId, out var e)) return Task.FromResult(new VehicleServiceResult(false, $"车 {rmsId} 未登记到网关"));
        var tcs = new TaskCompletionSource<VehicleServiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(rmsId, () => e.StartServiceAsync(kind, tcs));
        return tcs.Task;
    }

    /// <summary>shk：订阅段许可端口（问询 + 推送）</summary>
    public void AttachPermitPort(ISegmentPermitPort permits) {
        _permits = permits;
        permits.PermitAvailable += p => { if (_exec.TryGetValue(p.RmsId, out var e)) Post(p.RmsId, () => e.OnPermitPushAsync(p)); };
    }

    /// <summary>shk：重启对账：取回库里的活动设备任务，交各车执行器等第一帧判定（§2.3.11 第五节）；返回取回条数</summary>
    public async Task<int> RecoverAsync() {
        var active = await Store.LoadActiveAsync().ConfigureAwait(false);
        int n = 0;
        foreach (var t in active)
            if (_exec.TryGetValue(t.RmsId, out var e)) { var tt = t; Post(t.RmsId, () => { e.Adopt(tt); return Task.CompletedTask; }); n++; }
        await DrainAsync().ConfigureAwait(false);
        return n;
    }

    // ---------- 定时 ----------

    private void TickAll() {
        foreach (var (rms, box) in _boxes) {
            if (Interlocked.Exchange(ref box.TickQueued, 1) == 1) continue;   // shk：上一拍还没处理完不再堆积
            var e = _exec[rms];
            Post(rms, async () => { Interlocked.Exchange(ref box.TickQueued, 0); await e.OnTickAsync().ConfigureAwait(false); });
        }
    }

    /// <summary>shk：手动推一拍并等处理完（TimerMs = 0 的测试用）</summary>
    public async Task TickAsync() { TickAll(); await DrainAsync().ConfigureAwait(false); }

    /// <summary>shk：等所有邮箱处理完、在途许可 / 乘梯结果投回并处理完（测试与关停用）</summary>
    public async Task DrainAsync(int timeoutMs = 10000) {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (Volatile.Read(ref _pending) > 0) {
            if (DateTime.UtcNow > until) throw new TimeoutException($"网关 {timeoutMs} ms 内未排空（未完成 {Volatile.Read(ref _pending)} 项）");
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    /// <summary>shk：单车视图</summary>
    public VehicleExecutorView? View(int rmsId) => _exec.TryGetValue(rmsId, out var e) ? e.View : null;

    /// <summary>shk：自恢复（D-9）：人工确认回退距离后调用（线 E 的人工控制器），等发出后返回</summary>
    public async Task SendSelfRecoverAsync(int rmsId, int backMm) {
        if (!_exec.TryGetValue(rmsId, out var e)) throw new KeyNotFoundException($"网关没有车 {rmsId}");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(rmsId, async () => {
            try { await e.SendSelfRecoverAsync(backMm).ConfigureAwait(false); done.TrySetResult(); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        await done.Task.ConfigureAwait(false);
    }

    // ---------- IVehicleCommandPort（只入邮箱就返回，C-1）----------

    public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnRouteAsync(route)); else Log(rmsId, $"未登记的车，路线 {route.RouteId} 丢弃");
        return Task.CompletedTask;
    }

    public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnCancelAsync(mode));
        return Task.CompletedTask;
    }

    public Task RequestStatusReportAsync(int rmsId, CancellationToken ct = default) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, e.OnStatusReportRequestAsync);
        return Task.CompletedTask;
    }

    public Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnInvalidateAsync(requestId));
        return Task.CompletedTask;
    }

    // ---------- IVehicleEventPort ----------

    public event Action<VehiclePositionEvent>? PositionChanged;
    public event Action<VehicleTaskProgress>? TaskProgress;
    public event Action<VehicleFaulted>? Faulted;
    public event Action<VehicleOffline>? Offline;
    public event Action<VehicleOnline>? Online;
    public event Action<VehicleTelemetry>? Telemetry;
    public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;

    private void Raise<T>(Action<T>? h, T e, int rmsId) {
        try { h?.Invoke(e); } catch (Exception ex) { Log(rmsId, $"事件订阅者异常（已忽略）：{ex.Message}"); }
    }

    void IExecutorHost.RaisePosition(VehiclePositionEvent e) => Raise(PositionChanged, e, e.RmsId);
    void IExecutorHost.RaiseProgress(VehicleTaskProgress e) => Raise(TaskProgress, e, e.RmsId);
    void IExecutorHost.RaiseFaulted(VehicleFaulted e) => Raise(Faulted, e, e.RmsId);
    void IExecutorHost.RaiseOffline(VehicleOffline e) => Raise(Offline, e, e.RmsId);
    void IExecutorHost.RaiseOnline(VehicleOnline e) => Raise(Online, e, e.RmsId);
    void IExecutorHost.RaiseTelemetry(VehicleTelemetry e) => Raise(Telemetry, e, e.RmsId);
    void IExecutorHost.RaiseInvalidated(VehicleCommandsInvalidated e) => Raise(CommandsInvalidated, e, e.RmsId);

    public async ValueTask DisposeAsync() {
        if (_disposed) return;
        _disposed = true;
        if (_timer != null) await _timer.DisposeAsync().ConfigureAwait(false);
        foreach (var b in _boxes.Values) b.Queue.Writer.TryComplete();
        try { await Task.WhenAll(_boxes.Values.Select(b => b.Loop)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
    }
}
