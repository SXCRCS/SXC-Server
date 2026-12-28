using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Kean.Domain.Kernel.Vehicles;

/// <summary>
/// TCP 车辆网关（线 D）：实现内核的下发端口与上报端口，订阅段许可推送；每车一个执行器 + 一个邮箱。
/// 内核命令（单写者循环线程）、链路收帧（连接消费线程）、定时（定时器线程）、外部异步结果（许可 / 乘梯）都只投进该车邮箱就返回，
/// 由该车一个处理循环串行执行 → 单车状态无锁、不与内核互等（端口方法只入队，不等 ACK）。事件订阅者异常只记日志，不抛回执行器
/// </summary>
public sealed class TcpVehicleGateway : IVehicleCommandPort, IVehicleEventPort, IExecutorHost, IAsyncDisposable {
    private sealed class Mailbox {
        public readonly Channel<Func<Task>> Queue = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions { SingleReader = true });
        public Task Loop = Task.CompletedTask;
        public int TickQueued;
        // 队列深度自计数（入队 +1、取出 -1）：SingleReader 的无界 Channel 不支持 Reader.Count（NotSupportedException），积压告警与关闭日志用它
        public int Depth;
        public long LastDepthWarn = long.MinValue / 4;
    }

    private readonly ConcurrentDictionary<int, VehicleExecutor> _exec = new();
    private readonly ConcurrentDictionary<int, Mailbox> _boxes = new();
    private readonly Action<string>? _log;
    private readonly Action<string>? _warn;   // 异常类日志（Warning 级）；不给时退回 _log
    private Timer? _timer;
    private long _taskId;
    private int _pending;
    private ISegmentPermitPort? _permits;
    private volatile bool _disposed;
    // 网关交出去、尚未完成的原地服务 TCS；关闭时统一以失败收尾，避免等待者永远挂起（不改执行器，由网关自己登记 / 移除）
    private readonly ConcurrentDictionary<TaskCompletionSource<VehicleServiceResult>, byte> _services = new();
    private readonly object _addLock = new();
    // 关停屏障：自恢复交出去的等待（同 _services，关闭时统一失败收尾）；关闭令牌（在途乘梯 / 进梯许可等待联动取消）
    private readonly ConcurrentDictionary<TaskCompletionSource, byte> _recoveries = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly CancellationToken _shutdownToken;
    // 外部事件订阅用具名委托保存，关闭时第一步退订，旧网关不再被单例链路 / 许可端口引用
    private readonly Action<int, byte[]> _onFrame;
    private readonly Action<int> _onDisconnected;
    private Action<PermitPush>? _onPermit;

    public TcpVehicleGateway(SiteMap map, IVehicleAdapter model, IVehicleCodec codec, IVehicleLink link, IDeviceTaskStore store,
                             IClock clock, VehicleGatewayOptions? options = null, LiftBinding? lift = null, Action<string>? log = null, Action<string>? warn = null)
    {
        Map = map; Model = model; Codec = codec; Link = link; Store = store; Clock = clock; Options = options ?? new(); Lift = lift?.Service; LiftLog = lift?.Log; _log = log; _warn = warn;
        _shutdownToken = _shutdownCts.Token;
        // 设备任务号：毫秒时间戳 × 1000 起步、进程内递增；重启后从新的时间戳起，不与库里旧号冲突（库里 task_id 是主键）
        _taskId = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * 1000;
        _onFrame = (rms, frame) => { if (_exec.TryGetValue(rms, out var e)) Post(rms, () => e.OnFrameAsync(frame)); else Warn(rms, "收到未登记车的帧，丢弃"); };
        _onDisconnected = rms => { if (_exec.TryGetValue(rms, out var e)) Post(rms, e.OnDisconnectedAsync); };
        link.FrameReceived += _onFrame;
        link.Disconnected += _onDisconnected;
        if (Options.TimerMs > 0) _timer = new Timer(_ => TickAll(), null, Options.TimerMs, Options.TimerMs);
    }

    // ---------- IExecutorHost ----------
    public IVehicleCodec Codec { get; }
    public IVehicleLink Link { get; }
    public IDeviceTaskStore Store { get; }
    public ISegmentPermitPort? Permits => _permits;
    public ILiftService? Lift { get; set; }
    /// <summary>换层设备指令组台账（T_DEVICE_TASK）；与 Lift 同时为 null 或同时有</summary>
    public ILiftTaskLog? LiftLog { get; set; }
    public IClock Clock { get; }
    public VehicleGatewayOptions Options { get; }
    public SiteMap Map { get; }
    public IVehicleAdapter Model { get; }
    bool IExecutorHost.IsDisposing => _disposed;
    CancellationToken IExecutorHost.ShutdownToken => _shutdownToken;
    long IExecutorHost.NextTaskId() => Interlocked.Increment(ref _taskId);

    /// <summary>投一项工作到该车邮箱（首次投递时启动该车处理循环）</summary>
    public void Post(int rmsId, Func<Task> work) => TryPost(rmsId, work, out _);

    /// <summary>
    /// 投递并返回是否入队；被拒时给出原因（网关已关闭 / 车未登记 / 邮箱已关闭）。
    /// 内部定时、上报类投递仍走 Post（拒投静默丢弃）；端口调用走 PostPort，把拒投显式化
    /// </summary>
    private bool TryPost(int rmsId, Func<Task> work, out string reason) {
        reason = "";
        if (_disposed) { reason = "网关已关闭"; return false; }
        if (!_boxes.TryGetValue(rmsId, out var box)) { reason = "车未登记"; return false; }
        Interlocked.Increment(ref _pending);
        Interlocked.Increment(ref box.Depth);
        if (!box.Queue.Writer.TryWrite(work)) { Interlocked.Decrement(ref box.Depth); Interlocked.Decrement(ref _pending); reason = "网关已关闭（邮箱已停止接收）"; return false; }
        WarnIfBacklogged(rmsId, box);
        return true;
    }

    /// <summary>端口入口统一投递：车未登记 / 网关已关闭时返回已出错的 Task（InvalidOperationException），不再静默当成功</summary>
    private Task PostPort(int rmsId, string what, Func<VehicleExecutor, Func<Task>> make) {
        if (_disposed) return Task.FromException(new InvalidOperationException($"车 {rmsId} {what}被拒：网关已关闭"));
        if (!_exec.TryGetValue(rmsId, out var e)) { Warn(rmsId, $"未登记的车，{what}被拒"); return Task.FromException(new InvalidOperationException($"车 {rmsId} {what}被拒：车未登记到网关")); }
        if (!TryPost(rmsId, make(e), out var reason)) return Task.FromException(new InvalidOperationException($"车 {rmsId} {what}被拒：{reason}"));
        return Task.CompletedTask;
    }

    // 邮箱积压告警：只告警不丢弃（停稳证据要数连续帧、任务回执可能只在某一帧出现，丢帧会漏判）；10 秒内同车只告警一次
    private void WarnIfBacklogged(int rmsId, Mailbox box) {
        int limit = Options.MailboxWarnDepth;
        if (limit <= 0) return;
        int depth = Volatile.Read(ref box.Depth);
        if (depth < limit) return;
        long now = Environment.TickCount64, last = Interlocked.Read(ref box.LastDepthWarn);
        if (now - last < 10000 || Interlocked.CompareExchange(ref box.LastDepthWarn, now, last) != last) return;
        Warn(rmsId, $"邮箱积压 {depth} 项（阈值 {limit}），内核处理跟不上上报，检查写库 / 发帧耗时");
    }

    /// <summary>
    /// 上行入口（生产快路）：连接层收帧后直接将原始报文投进该车邮箱，由该车邮箱线程调用 Codec.Decode → OnStatusAsync，
    /// 消除每帧建 Scope / CommandBus 与 JObject 往返转换；未登记的车、网关已关闭时静默丢弃。
    /// </summary>
    public void PostRawFrame(int rmsId, byte[] frame) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnFrameAsync(frame));
    }

    /// <summary>
    /// 上行入口（生产）：原程序 AutoReceiveTcpCommandHandler 用原驱动解码、规范化后投进该车邮箱，只入队就返回，不等处理（不拖住原连接的消费循环和心跳应答）；
    /// 未登记的车、网关已关闭时静默丢弃
    /// </summary>
    public void PostStatus(int rmsId, VehicleStatus status) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnStatusAsync(status));
    }

    /// <summary>上行入口（生产）：原连接报该车断开，投进该车邮箱立即离线（与状态帧同一顺序）</summary>
    public void PostOffline(int rmsId) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, e.OnDisconnectedAsync);
    }

    void IExecutorHost.PostWhenDone(int rmsId, Task external, Func<Task> work) {
        Interlocked.Increment(ref _pending);
        external.ContinueWith(_ => { Post(rmsId, work); Interlocked.Decrement(ref _pending); }, TaskScheduler.Default);
    }

    private async Task RunAsync(int rmsId, Mailbox box, VehicleExecutor exec) {
        await foreach (var work in box.Queue.Reader.ReadAllAsync().ConfigureAwait(false)) {
            Interlocked.Decrement(ref box.Depth);
            try { await work().ConfigureAwait(false); }
            catch (Exception ex) { Warn(rmsId, $"执行器异常：{ex}"); }
            finally {
                // 每项工作做完立即发布一致快照（先于计数递减，DrainAsync 返回后 View 一定是最新的）；外部线程只读快照，不读执行器可变字段
                try { exec.PublishSnapshot(); } catch (Exception ex) { Warn(rmsId, $"发布视图快照异常：{ex.Message}"); }
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    public void Log(int rmsId, string message) { try { _log?.Invoke($"[车{rmsId}] {message}"); } catch { } }

    /// <summary>格号 → 界面上的货位编号，日志里用</summary>
    public Func<int, string?>? CodeOf { get; set; }

    private const int BadCodeMisses = 5, ScanWindow = 200;
    private readonly Dictionary<int, (int Passed, int Missed, HashSet<int> Cars)> _scans = new();   // 格 → 经过几次、漏了几次、哪些车漏的

    /// <summary>按格统计漏扫：漏满 5 次、而且不少于经过次数的一半，提示检查这个码，然后重新数。车比状态上报快时偶尔漏一格是正常的，所以要看比例</summary>
    void IExecutorHost.CountScan(int rmsId, int cell, bool missed) {
        string? text = null;
        lock (_scans) {
            var (passed, count, cars) = _scans.TryGetValue(cell, out var s) ? s : (0, 0, []);
            passed++;
            if (missed) { count++; cars.Add(rmsId); }
            if (count >= BadCodeMisses && count * 2 >= passed) {
                text = $"格 {CodeOf?.Invoke(cell) ?? cell.ToString()} 经常收不到格码：最近经过 {passed} 次、漏了 {count} 次（车 {string.Join("、", cars.Order())}），请检查二维码有没有脏、破、贴偏";
                _scans.Remove(cell);
            }
            else if (passed >= ScanWindow) _scans.Remove(cell);
            else _scans[cell] = (passed, count, cars);
        }
        if (text is not null) WarnGateway(text);
    }

    /// <summary>异常类日志（发帧 / 落库 / 乘梯失败、执行器异常、积压、故障等）：Warning 级，现场调高日志级别也看得到</summary>
    public void Warn(int rmsId, string message) { try { (_warn ?? _log)?.Invoke($"[车{rmsId}] {message}"); } catch { } }

    private void WarnGateway(string message) { try { (_warn ?? _log)?.Invoke($"[网关] {message}"); } catch { } }

    // ---------- 车辆登记、许可端口、重启对账 ----------

    /// <summary>登记一台车（内核车号）；重复登记忽略</summary>
    public void AddVehicle(int rmsId) {
        // 登记原子化：加锁、先建好执行器与邮箱，再依次登记；端口与定时读取处用 TryGetValue，窗口内取不到只当未登记 / 跳过
        lock (_addLock) {
            if (_disposed || _boxes.ContainsKey(rmsId)) return;
            var box = new Mailbox();
            var exec = new VehicleExecutor(rmsId, this);
            _exec[rmsId] = exec;
            _boxes[rmsId] = box;
            box.Loop = Task.Run(() => RunAsync(rmsId, box, exec));
        }
    }

    /// <summary>重新通告某车（内核刚登记它之后调用）：投进该车邮箱，下一帧重发上线、位置、遥测；未登记的车忽略</summary>
    public void Reannounce(int rmsId) {
        if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, e.ReannounceAsync);
    }

    /// <summary>
    /// 原地取 / 放货（顶升 / 放下），业务桥接在段完成后调用；at = 该在哪一格做，车不在那里不发；claim = 作业认领版本，记进指令台账供重启后核对，人工单步取放不传；投进该车邮箱执行，返回车的完成结果（条件不满足立即返回原因）
    /// </summary>
    public Task<VehicleServiceResult> ServiceAsync(int rmsId, MoveKind kind, int at, long? claim = null) {
        if (_disposed) return Task.FromResult(new VehicleServiceResult(false, "网关已关闭"));
        if (!_exec.TryGetValue(rmsId, out var e)) return Task.FromResult(new VehicleServiceResult(false, $"车 {rmsId} 未登记到网关"));
        var tcs = new TaskCompletionSource<VehicleServiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        // 登记 TCS，完成后移除；关闭时未完成的统一以失败收尾
        _services[tcs] = 0;
        _ = tcs.Task.ContinueWith(done => _services.TryRemove(tcs, out _), TaskScheduler.Default);
        if (_disposed) { tcs.TrySetResult(new VehicleServiceResult(false, "网关已关闭")); return tcs.Task; }
        if (!TryPost(rmsId, () => e.StartServiceAsync(kind, claim, at, tcs), out var reason)) tcs.TrySetResult(new VehicleServiceResult(false, $"车 {rmsId} 服务被拒：{reason}"));
        return tcs.Task;
    }

    /// <summary>
    /// 人工结束换层（设备任务界面对换层指令组"完成指令组 / 删除指令组"）：投进该车邮箱，
    /// 车好好的但没停稳 / 在轿厢里拒绝；否则该车路线按失败结束（车交人工），不写 6，车确实在外面才释放提升机租约。返回是否执行与说明
    /// </summary>
    public Task<(bool Done, string Message)> EndLiftAsync(int rmsId, int liftId) {
        if (_disposed) return Task.FromResult((false, "网关已关闭"));
        if (!_exec.TryGetValue(rmsId, out var e)) return Task.FromResult((false, $"车 {rmsId} 未登记到网关"));
        var tcs = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int? usedBy = _exec.Values.FirstOrDefault(o => o.RmsId != rmsId && o.View.LiftId == liftId)?.RmsId;
        if (!TryPost(rmsId, () => e.EndLiftAsync(liftId, usedBy, tcs), out var reason)) tcs.TrySetResult((false, $"车 {rmsId} 结束换层被拒：{reason}"));
        return tcs.Task;
    }

    /// <summary>
    /// 人工取消了这张作业：车还停在口外、等提升机上别的换层组结束、没建组也没叫过梯的，就不再叫梯，报 LiftNotCalled，内核不用等车开出来就能取消；
    /// 别的情形什么都不做
    /// </summary>
    public void DropLiftWait(int rmsId, string jobId) { if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => e.OnDropLiftWaitAsync(jobId)); }

    /// <summary>人取消了这台车的路线：没做完的换层收尾时不写 6</summary>
    public void MarkLiftByHand(int rmsId) { if (_exec.TryGetValue(rmsId, out var e)) Post(rmsId, () => { e.MarkLiftByHand(); return Task.CompletedTask; }); }

    /// <summary>订阅段许可端口（问询 + 推送）</summary>
    public void AttachPermitPort(ISegmentPermitPort permits) {
        if (_disposed) return;
        if (_permits != null && _onPermit != null) _permits.PermitAvailable -= _onPermit;   // 重复挂接时先退订旧端口
        _permits = permits;
        _onPermit = p => { if (_exec.TryGetValue(p.RmsId, out var e)) Post(p.RmsId, () => e.OnPermitPushAsync(p)); };
        permits.PermitAvailable += _onPermit;
    }

    /// <summary>重启对账：取回库里的活动设备任务和没做完的换层组，交各车执行器等第一帧判定（第五节）；返回取回的设备任务条数</summary>
    public async Task<int> RecoverAsync() {
        var active = await Store.LoadActiveAsync().ConfigureAwait(false);
        int n = 0;
        foreach (var t in active)
            if (_exec.TryGetValue(t.RmsId, out var e)) { var tt = t; Post(t.RmsId, () => { e.Adopt(tt); return Task.CompletedTask; }); n++; }
        await AdoptLiftGroupsAsync().ConfigureAwait(false);
        await DrainAsync().ConfigureAwait(false);
        return n;
    }

    // 重启前没做完的换层组按车号交给执行器接着做。同一台提升机 / 同一辆车有多组时只认最新的：旧的是残留，
    // 照着它写 6 会把正在用的提升机解锁，只告警、留给人处理。读台账失败照常抛出（内核启动失败、宿主重试），不能当成没有换层
    private async Task AdoptLiftGroupsAsync() {
        if (Options.Shadow || Lift == null || LiftLog == null) return;
        var lifts = new HashSet<int>(); var cars = new HashSet<int>();
        foreach (var g in await LiftLog.LoadOpenAsync(_shutdownToken).ConfigureAwait(false)) {
            bool newLift = lifts.Add(g.LiftId), newCar = cars.Add(g.RmsId);
            if (!newLift || !newCar) { Warn(g.RmsId, $"重启对账：换层指令组 {g.Group.Group}（提升机 {g.LiftId}）比同提升机 / 同车的另一组旧，是残留，不接着做，请在任务中心核对"); continue; }
            if (!_exec.TryGetValue(g.RmsId, out var e)) { WarnGateway($"重启对账：换层指令组 {g.Group.Group} 的车 {g.RmsId} 未登记，不能接着做，请在任务中心处理"); continue; }
            var gg = g;
            Post(g.RmsId, () => { e.AdoptLift(gg); return Task.CompletedTask; });
        }
    }

    // ---------- 定时 ----------

    private void TickAll() {
        foreach (var (rms, box) in _boxes) {
            if (Interlocked.Exchange(ref box.TickQueued, 1) == 1) continue;   // 上一拍还没处理完不再堆积
            if (!_exec.TryGetValue(rms, out var e)) { Interlocked.Exchange(ref box.TickQueued, 0); continue; }   // 登记窗口内取不到执行器就跳过本拍
            Post(rms, async () => { Interlocked.Exchange(ref box.TickQueued, 0); await e.OnTickAsync().ConfigureAwait(false); });
        }
    }

    /// <summary>手动推一拍并等处理完（TimerMs = 0 的测试用）</summary>
    public async Task TickAsync() { TickAll(); await DrainAsync().ConfigureAwait(false); }

    /// <summary>等所有邮箱处理完、在途许可 / 乘梯结果投回并处理完（测试与关停用）</summary>
    public async Task DrainAsync(int timeoutMs = 10000) {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (Volatile.Read(ref _pending) > 0) {
            if (DateTime.UtcNow > until) throw new TimeoutException($"网关 {timeoutMs} ms 内未排空（未完成 {Volatile.Read(ref _pending)} 项）");
            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    /// <summary>单车视图</summary>
    public VehicleExecutorView? View(int rmsId) => _exec.TryGetValue(rmsId, out var e) ? e.View : null;

    /// <summary>自恢复：人工确认回退距离后调用（线 E 的人工控制器），等发出后返回</summary>
    public async Task SendSelfRecoverAsync(int rmsId, int backMm) {
        if (!_exec.TryGetValue(rmsId, out var e)) throw new KeyNotFoundException($"网关没有车 {rmsId}");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 登记等待，关闭时与原地服务一并以失败收尾（关闭恰好卡在投递之后也不会挂死调用方）
        _recoveries[done] = 0;
        try {
            if (_disposed) throw new ObjectDisposedException(nameof(TcpVehicleGateway), $"车 {rmsId} 自恢复被拒：网关已关闭");
            // 被拒时直接抛（否则 done 永远不完成）
            if (!TryPost(rmsId, async () => {
                try { await e.SendSelfRecoverAsync(backMm).ConfigureAwait(false); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
            }, out var reason)) throw new InvalidOperationException($"车 {rmsId} 自恢复被拒：{reason}");
            await done.Task.ConfigureAwait(false);
        } finally { _recoveries.TryRemove(done, out _); }
    }

    // ---------- IVehicleCommandPort（只入邮箱就返回）----------

    // 以下端口：车未登记 / 网关已关闭时返回已出错的 Task（InvalidOperationException），符合"拒投应及时以异常结束"的契约
    public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default)
        => PostPort(rmsId, $"路线 {route.RouteId} 下发", e => () => e.OnRouteAsync(route));

    public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default)
        => PostPort(rmsId, "取消路线", e => () => e.OnCancelAsync(mode));

    public Task RequestStatusReportAsync(int rmsId, CancellationToken ct = default)
        => PostPort(rmsId, "状态补报请求", e => e.OnStatusReportRequestAsync);

    public Task InvalidateCommandsAsync(int rmsId, string requestId, bool offlineByHand, CancellationToken ct = default)
        => PostPort(rmsId, "作废命令", e => () => e.OnInvalidateAsync(requestId, offlineByHand));

    // ---------- IVehicleEventPort ----------

    public event Action<VehiclePositionEvent>? PositionChanged;
    public event Action<VehicleTaskProgress>? TaskProgress;
    public event Action<VehicleFaulted>? Faulted;
    public event Action<VehicleOffline>? Offline;
    public event Action<VehicleOnline>? Online;
    public event Action<VehicleTelemetry>? Telemetry;
    public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;
    public event Action<VehicleIdleConfirmed>? IdleConfirmed;
    public event Action<VehicleLiftReleased>? LiftReleased;
    public event Action<VehicleLiftNotCalled>? LiftNotCalled;
    public event Action<VehicleLiftResume>? LiftResume;

    // 逐订阅者隔离：一个订阅者抛异常只记日志，不影响后面的订阅者
    private void Raise<T>(Action<T>? h, T e, int rmsId) {
        if (h == null) return;
        foreach (var d in h.GetInvocationList()) {
            try { ((Action<T>)d)(e); } catch (Exception ex) { Warn(rmsId, $"事件订阅者异常（已忽略）：{ex.Message}"); }
        }
    }

    void IExecutorHost.RaisePosition(VehiclePositionEvent e) => Raise(PositionChanged, e, e.RmsId);
    void IExecutorHost.RaiseProgress(VehicleTaskProgress e) => Raise(TaskProgress, e, e.RmsId);
    void IExecutorHost.RaiseFaulted(VehicleFaulted e) => Raise(Faulted, e, e.RmsId);
    void IExecutorHost.RaiseOffline(VehicleOffline e) => Raise(Offline, e, e.RmsId);
    void IExecutorHost.RaiseOnline(VehicleOnline e) => Raise(Online, e, e.RmsId);
    void IExecutorHost.RaiseTelemetry(VehicleTelemetry e) => Raise(Telemetry, e, e.RmsId);
    void IExecutorHost.RaiseInvalidated(VehicleCommandsInvalidated e) => Raise(CommandsInvalidated, e, e.RmsId);
    void IExecutorHost.RaiseIdleConfirmed(VehicleIdleConfirmed e) => Raise(IdleConfirmed, e, e.RmsId);
    void IExecutorHost.RaiseLiftReleased(VehicleLiftReleased e) => Raise(LiftReleased, e, e.RmsId);
    void IExecutorHost.RaiseLiftNotCalled(VehicleLiftNotCalled e) => Raise(LiftNotCalled, e, e.RmsId);
    void IExecutorHost.RaiseLiftResume(VehicleLiftResume e) => Raise(LiftResume, e, e.RmsId);

    /// <summary>
    /// 关停屏障：① 与登记互斥地置关闭标记（之后执行器一律不发帧、端口拒投、AddVehicle 不再建邮箱）② 退订外部事件 ③ 取消在途外部等待（乘梯 / 进梯许可）
    /// ④ 停定时器 ⑤ 每车投最后一项"有界补写落库失败的设备任务状态"后封邮箱，等排空（5 秒保护）⑥ 未完成的原地服务、自恢复等待统一失败收尾
    /// </summary>
    public async ValueTask DisposeAsync() {
        lock (_addLock) {
            if (_disposed) return;
            _disposed = true;
        }
        Link.FrameReceived -= _onFrame;
        Link.Disconnected -= _onDisconnected;
        if (_permits != null && _onPermit != null) _permits.PermitAvailable -= _onPermit;
        try { _shutdownCts.Cancel(); } catch (Exception ex) { WarnGateway($"关闭令牌回调异常（已忽略）：{ex.Message}"); }
        if (_timer != null) await _timer.DisposeAsync().ConfigureAwait(false);
        foreach (var (rms, b) in _boxes) {
            // 关闭前给每车一次补写机会（落库失败的终态别等重启对账）；直接写邮箱（TryPost 在关闭后拒投）
            if (_exec.TryGetValue(rms, out var e)) {
                Interlocked.Increment(ref _pending);
                Interlocked.Increment(ref b.Depth);
                if (!b.Queue.Writer.TryWrite(e.FlushOnShutdownAsync)) { Interlocked.Decrement(ref b.Depth); Interlocked.Decrement(ref _pending); }
            }
            b.Queue.Writer.TryComplete();
        }
        try { await Task.WhenAll(_boxes.Values.Select(b => b.Loop)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception ex) {
            // 排空超时 / 异常要明确记日志（含仍未完成的车与项数），不再吞掉
            foreach (var (rms, b) in _boxes) {
                int left = Volatile.Read(ref b.Depth);
                if (!b.Loop.IsCompleted || left > 0) Warn(rms, $"网关关闭：5 秒内未排空（{ex.GetType().Name}），邮箱剩余 {left} 项、处理循环{(b.Loop.IsCompleted ? "已结束" : "仍在运行")}，总未完成 {Volatile.Read(ref _pending)} 项");
            }
        }
        // 网关交出去、尚未完成的原地服务统一以失败收尾
        int failed = 0;
        foreach (var tcs in _services.Keys)
            if (tcs.TrySetResult(new VehicleServiceResult(false, "网关已关闭"))) failed++;
        if (failed > 0) WarnGateway($"关闭时有 {failed} 个未完成的原地服务以失败收尾");
        int recFailed = 0;
        foreach (var done in _recoveries.Keys)
            if (done.TrySetException(new ObjectDisposedException(nameof(TcpVehicleGateway), "网关已关闭，自恢复未确认发出"))) recFailed++;
        if (recFailed > 0) WarnGateway($"关闭时有 {recFailed} 个未完成的自恢复以失败收尾");
    }
}
