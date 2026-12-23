using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Loop.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

using System.Runtime.CompilerServices;
using System.Threading.Channels;

// yzc: 【章节13-编排层】每场地一个单写者消息循环（v0.7E §13）。
// yzc: · 收件箱 = Channel<KernelMessage>（多写单读）；只有循环线程执行消息、改内核状态，内核状态不加任何锁（原 lock(_gate) 门锁取消）；
// yzc: · 进队列的消息：位置事件 / 任务进度 / 离线 / 上线 / 故障 / 遥测 / 作废确认（Event）、段许可请求（Permit）、规划结果提交（PlanCommit）、
// yzc:   定时拍 / 人工指令 / 业务移动请求 / 注册 / 恢复 / 重置（Write）、只读查询（Query）、关闭（Dispose）；
// yzc: · 不进队列的：业务移动请求的算路——在线程池里对不可变快照（PlanningView）执行，算完作为"规划结果提交"消息进队列，由循环做提交校验与提交；
// yzc: · 同步入口 = 投递并等待本条消息处理完（FIFO：先到先处理）；许可推送在等待方线程、本条消息处理完之后发布（订阅者不会在写者半途被回调）；
// yzc: · 循环线程上的同步重入（下发调用里适配层同步回事件）只进本条消息的内部收件箱，本条消息结束前逐条处理（同原语义）；写入口重入直接拒绝；
// yzc: · 输入消息按处理顺序记录（IKernelInputRecorder），即回放 / 现场复现 / 审计日志（§15）；只读查询不记。

/// <summary>yzc: 【章节13-编排层】单写者循环的消息种类</summary>
public enum KernelMessageKind { Event, Permit, Write, PlanCommit, Query, Dispose }

/// <summary>
/// yzc: 【章节13-编排层】一条已处理的输入消息（按循环处理顺序编号）。Payload 是原始输入对象（事件记录 / 人工指令 / 提交参数 / 规划结果路线），
/// yzc: 同一串输入按序重放必然得到同一串输出（内核只从 IClock 取时间、不碰随机数）
/// </summary>
public sealed record KernelInputRecord(long Seq, DateTime Utc, KernelMessageKind Kind, string Name, object? Payload);

/// <summary>yzc: 【章节13-编排层】输入消息记录器（回放日志）。在循环线程上同步调用，实现方不得回调内核，异常会被隔离并告警</summary>
public interface IKernelInputRecorder {
    void Record(KernelInputRecord input);
}

/// <summary>
/// yzc: 【章节13-编排层】快照增量推送（Query() 的推送形式）：循环每处理完一批消息，若场地有可见变化就发布一次。
/// yzc: ChangedVehicles = 与上次推送相比车辆视图有变化的车号（首次推送为全部车）；订阅者只读，不能回写内核状态
/// </summary>
public sealed record SiteSnapshotPush(long Version, SiteSnapshot Snapshot, IReadOnlyList<int> ChangedVehicles);

public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节13-编排层】一条收件箱消息：ExecuteAsync 在单写者循环里异步执行，Complete/Reject 完成调用方结果</summary>
    private sealed record KernelMessage(KernelMessageKind Kind, string Name, object? Payload, Func<Task> ExecuteAsync, Action Complete, Action Reject) {
        // yzc: 本条消息是否仍在执行（消息即令牌）：ProcessAsync 进入时置真、结束时置假。
        // yzc: 执行上下文复制到派生任务时只复制引用，消息一结束，所有泄漏出去的副本同时看到 false
        public volatile bool Active;
    }

    private readonly Channel<KernelMessage> _channel =
        Channel.CreateUnbounded<KernelMessage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    // yzc: 单写者循环上下文标记（AsyncLocal，随异步执行流在当前消息期间保持，避免阻塞专用线程）。
    // yzc: 存的是"当前正在执行的消息"而不是实例本身：.NET 会把执行上下文带进消息里新建的任务 / 续延（含端口实现内部的 Task.Run、定时器、后台循环），
    // yzc: 若只存实例，这些任务在消息结束后仍会被误判为"在循环上"（Post 跨线程写 _inbox、QueryAsync 跨线程读状态、许可问询误回 NotReady）。
    // yzc: 按实例存（非静态），多场地实例互不干扰。
    // yzc: 端口契约：端口在内核下行调用里需要启动脱离本次调用的后台工作时，先投进自己的队列 / 邮箱（Channel 不传执行上下文，见 TcpVehicleGateway），
    // yzc: 不得让后台任务在本条消息执行期间并发回调内核——这种并发 AsyncLocal 无法与本流区分
    private readonly AsyncLocal<KernelMessage?> _currentMessage = new();
    private readonly IKernelInputRecorder? _recorder;
    private long _inputSeq;

    // yzc: 同循环重入的上行事件缓冲（循环处理某条消息期间，适配层在下发调用里同步回的事件）：本条消息结束前逐条处理
    private readonly Queue<(object Payload, Func<Task> Handle)> _inbox = new();
    // yzc: 循环当前嵌套在消息处理里的深度（只有单写者顺序读写）
    private int _depth;
    private volatile bool _disposed;
    // yzc: 待发布的许可推送：本条消息（含内部收件箱）全部处理完后交给等待方或外发通道发布
    private readonly List<PermitPush> _pushes = new();
    // 同步模式（HostedAsyncMode=false）下的有序事件发布链（供 FlushEventsAsync 等待）
    private readonly object _eventTailLock = new();
    private Task _lastEventTask = Task.CompletedTask;

    // yzc: 快照增量推送：发布在独立的有序发布通道上（不在循环线程回调订阅者）
    public event Action<SiteSnapshotPush>? SnapshotPublished;
    private readonly Channel<SiteSnapshotPush> _snapshotOut =
        Channel.CreateUnbounded<SiteSnapshotPush>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private SiteSnapshot? _lastPushed;
    private long _pushVersion;

    // yzc: 在循环上 = 当前执行流挂着本实例的某条消息，且该消息仍在执行
    private bool OnLoop => _currentMessage.Value is { Active: true };

    /// <summary>yzc: 【章节13-编排层】构造末尾调用：启动单写者异步循环与快照发布任务</summary>
    private void StartLoop() {
        _ = Task.Run(LoopMainAsync);
        _ = Task.Run(PublishSnapshotsAsync);
        StartHostPublisher();   // shk：宿主异步模式 / 接了审计端口时，启动有序外发任务（许可推送、审计、告警按产生顺序发布）【迁移方案§5-C-7】
    }

    /// <summary>yzc: 【章节13-编排层】循环主体：逐条取消息异步执行；一批（收件箱暂时取空）处理完后发布一次快照增量；通道关闭后退出</summary>
    private async Task LoopMainAsync() {
        var reader = _channel.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false)) {
            while (reader.TryRead(out var m)) await ProcessAsync(m).ConfigureAwait(false);
            if (!_disposed) PublishSnapshotIfChanged();
        }
        _snapshotOut.Writer.TryComplete();
    }

    private async Task ProcessAsync(KernelMessage m) {
        if (_disposed && m.Kind != KernelMessageKind.Dispose) { m.Reject(); return; }
        var prev = _currentMessage.Value;
        m.Active = true;
        _currentMessage.Value = m;
        try {
            if (m.Kind != KernelMessageKind.Query) RecordInput(m.Kind, m.Name, m.Payload);
            await m.ExecuteAsync().ConfigureAwait(false);
        } finally {
            m.Active = false;   // yzc: 先作废令牌：本消息期间派生出去的执行流从此一律按非循环调用方处理
            _currentMessage.Value = prev;
        }
        m.Complete();
    }

    /// <summary>yzc: 【章节13-编排层】记录一条输入（循环上，按处理顺序）；记录器异常隔离为告警，不影响内核</summary>
    private void RecordInput(KernelMessageKind kind, string name, object? payload) {
        if (_recorder == null) return;
        try { _recorder.Record(new KernelInputRecord(++_inputSeq, _clock.UtcNow, kind, name, payload)); }
        catch (Exception ex) { Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, null, $"输入记录器异常（已隔离）：{ex.Message}"); }
    }

    /// <summary>
    /// yzc: 【章节13-编排层】把一个内核操作投递进收件箱，返回"结果 + 本次操作产生的许可推送"。
    /// yzc: 单写者执行：操作 → 处理内部收件箱 + 请求清扫（FinishOperationAsync）→ 取走推送；实例已关闭时按 onDisposed（无则抛 ObjectDisposedException）
    /// </summary>
    private Task<(T Result, List<PermitPush>? Pushes)> EnqueueAsync<T>(KernelMessageKind kind, string name, object? payload, Func<Task<T>> f, Func<T>? onDisposed = null) {
        var tcs = new TaskCompletionSource<(T, List<PermitPush>?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        T result = default!;
        Exception? error = null;
        List<PermitPush>? pushes = null;
        void Reject() {
            if (onDisposed != null) tcs.TrySetResult((onDisposed(), null));
            else tcs.TrySetException(new ObjectDisposedException(nameof(SiteRuntime), "内核实例已关闭（重启交接后旧实例不再接受写入）"));
        }
        async Task ExecuteAsync() {
            _depth++;
            try { result = await f().ConfigureAwait(false); }
            catch (Exception ex) { error = ex; }
            finally {
                _depth--;
                try { await FinishOperationAsync(kind == KernelMessageKind.Query).ConfigureAwait(false); }   // yzc: 【章节12-Shk-策略模块】E-13：处理内部收件箱 + 请求清扫（唯一出口）
                catch (Exception ex) { error ??= ex; }
            }
            pushes = TakePushes();
            // shk：宿主异步模式：推送在循环上按处理顺序写进有序外发通道，不再交给各自的等待方发布——
            // shk：多个任务谁先醒谁先发会让适配层先收到新许可、后收到旧许可；同步模式（demo）保持原语义【迁移方案§5-C-7】
            // shk：操作抛异常时保持原语义"本次推送丢弃"，只有成功的操作才把推送交给外发通道【迁移方案§5-C-7】
            if (error == null && RoutePushesToHost(pushes)) pushes = null;
        }
        void Complete() {
            if (error != null) tcs.TrySetException(error);   // yzc: 与原门锁语义相同：操作抛异常时本次推送丢弃，异常抛回调用方
            else tcs.TrySetResult((result, pushes));
        }
        var msg = new KernelMessage(kind, name, payload, ExecuteAsync, Complete, Reject);
        if (!_channel.Writer.TryWrite(msg)) Reject();   // yzc: 通道已关闭（DisposeAsync 之后）
        return tcs.Task;
    }

    /// <summary>yzc: 【章节13-编排层】写入口的异步形式：不阻塞调用线程，处理完后发布许可推送</summary>
    private Task RunAsync(Func<Task> a, object? payload = null, [CallerMemberName] string name = "") =>
        RunAsync<object?>(async () => { await a().ConfigureAwait(false); return null; }, payload, name);

    private async Task<T> RunAsync<T>(Func<Task<T>> f, object? payload = null, [CallerMemberName] string name = "") {
        GuardWrite(name);
        var (result, pushes) = await EnqueueAsync(KernelMessageKind.Write, name, payload, f).ConfigureAwait(false);
        Publish(pushes);
        return result;
    }

    /// <summary>yzc: 写入口前置校验：已关闭抛 ObjectDisposedException；循环上（内核回调里）重入写入口属于调用方编程错误，直接拒绝</summary>
    private void GuardWrite(string name) {
        // shk：写权已被新实例接管：任何写入口（含 Recover）都拒绝，由新实例接管场地【v0.4 §1.3】
        if (_fence.IsFenced)
            throw new InvalidOperationException("场地写权已被新实例接管，本实例已 fail-closed，不再接受写入");
        // shk：重启重建失败后 fail-closed：只放行再次 Recover，其余写入口一律拒绝【迁移方案§5-C-9】
        if (_recoveryFailed && name != nameof(RecoverAsync) && name != "Recover")
            throw new InvalidOperationException("内核重启重建失败、已 fail-closed：修正后重新调用 Recover 才能恢复写入");
        if (_disposed) throw new ObjectDisposedException(nameof(SiteRuntime), "内核实例已关闭（重启交接后旧实例不再接受写入）");
        if (OnLoop) throw new InvalidOperationException("禁止在内核回调中重入调用内核写入口（13-编排层 #18）");
    }

    /// <summary>
    /// yzc: 【章节13-编排层】上行事件投递：适配层只往收件箱投递，内核状态由单写者循环改。
    /// yzc: 循环上的重入事件进内部收件箱（本条消息结束前处理）；其他调用方投递进收件箱并在非宿主异步模式下串行发布推送（可通过 FlushEventsAsync 等待处理完）。
    /// yzc: 处理异常只告警，不抛回适配层；已关闭的实例直接丢弃
    /// </summary>
    private void Post(object payload, Func<Task> handle, [CallerMemberName] string name = "") {
        if (_disposed) return;
        if (OnLoop) {
            _inbox.Enqueue((payload, handle));
            if (_depth == 0) _ = DrainInboxAsync();
            return;
        }
        // shk：事件处理异常已在 HandleEventAsync 里隔离为告警；收尾（FinishOperationAsync）若抛异常，这里观察掉，避免成为未观察的任务异常
        var pending = EnqueueAsync(KernelMessageKind.Event, payload.GetType().Name, payload,
                                   async () => { await HandleEventAsync(handle).ConfigureAwait(false); return 0; }, onDisposed: () => 0);
        if (_cfg.HostedAsyncMode) {
            _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return;
        }
        lock (_eventTailLock) {
            _lastEventTask = ChainEventPublishAsync(_lastEventTask, pending);
        }
    }

    private async Task ChainEventPublishAsync(Task prev, Task<(int Result, List<PermitPush>? Pushes)> pending) {
        try { await prev.ConfigureAwait(false); } catch { }
        try {
            var (_, pushes) = await pending.ConfigureAwait(false);
            Publish(pushes);
        } catch { }
    }

    /// <summary>同步模式（测试 / 验收）：等待此前经 Post 投递的全部上行事件及其许可推送处理完成</summary>
    public Task FlushEventsAsync() {
        if (OnLoop) return Task.CompletedTask;
        lock (_eventTailLock) return _lastEventTask;
    }

    /// <summary>yzc: 单条上行事件处理：异常只告警（已隔离，未抛回适配层）</summary>
    private async Task HandleEventAsync(Func<Task> handle) {
        try { await handle().ConfigureAwait(false); }
        catch (Exception ex) { Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"上行事件处理异常（已隔离，未抛回适配层）：{ex.Message}"); }
    }

    /// <summary>yzc: 逐条处理内部收件箱（处理中新投递的事件排在后面一并处理）；每条按输入记录（重入事件同样是输入）</summary>
    private async Task DrainInboxAsync() {
        while (_inbox.Count > 0) {
            var (payload, handle) = _inbox.Dequeue();
            RecordInput(KernelMessageKind.Event, payload.GetType().Name + "(重入)", payload);
            _depth++;
            try { await HandleEventAsync(handle).ConfigureAwait(false); }
            finally { _depth--; }
        }
    }

    private List<PermitPush>? TakePushes() {
        if (_pushes.Count == 0) return null;
        var list = _pushes.ToList();
        _pushes.Clear();
        return list;
    }

    /// <summary>yzc: 在等待方（非循环）发布许可推送；订阅者异常隔离，告警经收件箱写入（不在本处改内核状态）</summary>
    private void Publish(List<PermitPush>? pushes) {
        if (pushes == null) return;
        foreach (var p in pushes) {
            try { PermitAvailable?.Invoke(p); }
            catch (Exception ex) {
                var msg = $"许可推送订阅者异常（已隔离）：{ex.Message}";
                Post(p, () => { Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, p.RmsId, msg); return Task.CompletedTask; }, "PermitPushFault");
            }
        }
    }

    /// <summary>
    /// yzc: 退订全部上行事件。之后本实例不再改任何状态；持久化数据留在 IKernelStore 里，由新实例 RecoverAsync 接管（方案 §8.9）。
    /// yzc: 【章节13-编排层】编排层 #21 生命周期交接：关闭作为一条消息进收件箱 = 在途写操作完成屏障（排在它前面的消息先处理完）；
    /// yzc: 置关闭标志后内部收件箱里没处理的旧事件丢弃，通道关闭，排在后面的消息一律拒绝（事件丢弃、问询回 NotReady、写入口抛 ObjectDisposedException）
    /// </summary>
    public async ValueTask DisposeAsync() {
        if (_disposed) return;
        if (OnLoop) { DisposeCore(); return; }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var msg = new KernelMessage(KernelMessageKind.Dispose, "Dispose", null,
                                    () => { DisposeCore(); return Task.CompletedTask; },
                                    () => done.TrySetResult(),
                                    () => done.TrySetResult());
        if (!_channel.Writer.TryWrite(msg)) return;   // yzc: 已关闭
        await done.Task.ConfigureAwait(false);
    }

    private void DisposeCore() {
        if (_disposed) return;
        _disposed = true;
        _inbox.Clear();
        _pushes.Clear();
        _events.PositionChanged -= _onPosition;
        _events.TaskProgress -= _onProgress;
        _events.Offline -= _onOffline;
        _events.Online -= _onOnline;
        _events.Faulted -= _onFaulted;
        _events.Telemetry -= _onTelemetry;
        _events.CommandsInvalidated -= _onInvalidated;
        _events.IdleConfirmed -= _onIdle;
        _events.LiftReleased -= _onLiftReleased;
        _events.LiftResume -= _onLiftResume;
        _channel.Writer.TryComplete();
        _host.Complete();   // shk：关闭有序外发通道：已排队的推送 / 审计 / 告警发完后发布任务退出【迁移方案§5-C-7】
    }

    /// <summary>
    /// yzc: 【章节13-编排层】只读快照：作为查询消息进收件箱，拿到的是"排在它前面的输入全部生效后"的一致视图。
    /// yzc: 循环上（内核回调里）或实例已关闭（不再有写者）时直接构造
    /// </summary>
    public async Task<SiteSnapshot> QueryAsync() {
        if (OnLoop || _disposed) return BuildSnapshot();
        var (snap, _) = await EnqueueAsync(KernelMessageKind.Query, "Query", null,
                                           () => Task.FromResult(BuildSnapshot()), onDisposed: BuildSnapshot).ConfigureAwait(false);
        return snap;
    }

    /// <summary>yzc: 【章节13-编排层】一批消息处理完后：有订阅者且场地有可见变化 → 构造快照、算出变化车辆，交给发布通道</summary>
    private void PublishSnapshotIfChanged() {
        if (SnapshotPublished == null) { _lastPushed = null; return; }
        SiteSnapshot snap;
        try { snap = BuildSnapshot(); }
        catch (Exception ex) { Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, null, $"快照构造异常（已隔离）：{ex.Message}"); return; }
        if (!SnapshotDiff.HasChanges(_lastPushed, snap, out var changed)) return;   // 比对逻辑见 SnapshotDiff（2026-12-09 抽出）
        _lastPushed = snap;
        _snapshotOut.Writer.TryWrite(new SiteSnapshotPush(++_pushVersion, snap, changed));
    }


    /// <summary>yzc: 【章节13-编排层】快照增量有序发布（独立任务，不在循环线程回调订阅者）；订阅者异常经收件箱告警</summary>
    private async Task PublishSnapshotsAsync() {
        await foreach (var p in _snapshotOut.Reader.ReadAllAsync().ConfigureAwait(false)) {
            try { SnapshotPublished?.Invoke(p); }
            catch (Exception ex) {
                var msg = $"快照订阅者异常（已隔离）：{ex.Message}";
                Post(p, () => { Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, null, msg); return Task.CompletedTask; }, "SnapshotPushFault");
            }
        }
    }
}
