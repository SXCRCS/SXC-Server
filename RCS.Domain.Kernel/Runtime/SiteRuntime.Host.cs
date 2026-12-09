// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Host.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

using System.Threading.Channels;

// shk：生产宿主接入用的内核机制（迁移方案 §2.2 / §5）：
// shk：① 有序外发通道——许可推送（宿主异步模式下）、审计事件、告警都在循环线程上按产生顺序写入同一条通道，
// shk：   由一个独立发布任务逐条回调宿主；循环线程从不直接回调宿主代码，宿主回调慢也不拖住调度【§5-C-7 / C-14】；
// shk：② 设备端口与落库的限时等待——循环线程上调用外部 I/O 一律有上限，超时按"结果未知 / 写失败"走内核既有的冻结与对账出口【§5-C-1 / C-2】。
public sealed partial class SiteRuntime {

    /// <summary>shk：有序外发通道里的一项：许可推送 / 审计事件 / 告警三选一</summary>
    private sealed record HostItem(PermitPush? Push, KernelAuditEvent? AuditEvent, Alarm? AlarmItem);

    // shk：可选审计外发端口（构造参数），为空时审计 / 告警只留在内存环形缓冲（与 demo 原行为一致）
    private readonly IKernelAuditSink? _auditSink;
    // shk：快照版本号（BuildSnapshot 原子加一）【§5-C-8】
    private long _snapshotVersion;
    // shk：有序外发通道：只有循环线程写（单写者），发布任务单读，所以顺序 = 内核产生顺序
    private readonly Channel<HostItem> _hostOut =
        Channel.CreateUnbounded<HostItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    // shk：审计端口连续失败计数：只在一轮连续失败的第一次告警，避免"告警写失败 → 再告警 → 再写失败"自激
    private int _sinkFailStreak;

    /// <summary>shk：是否需要启动外发任务：宿主异步模式（推送走通道）或接了审计端口</summary>
    private bool HostOutEnabled => _cfg.HostedAsyncMode || _auditSink != null;

    /// <summary>shk：构造末尾由 StartLoop 调用：需要时启动有序外发任务（与快照发布任务相互独立）</summary>
    private void StartHostPublisher() {
        if (HostOutEnabled) _ = Task.Run(PublishHostItemsAsync);
    }

    /// <summary>shk：审计事件进外发通道（循环线程调用；未接审计端口时什么也不做）</summary>
    private void EmitAudit(KernelAuditEvent e) {
        if (_auditSink != null) _hostOut.Writer.TryWrite(new HostItem(null, e, null));
    }

    /// <summary>shk：告警进外发通道（循环线程调用；未接审计端口时什么也不做）</summary>
    private void EmitAlarm(Alarm a) {
        if (_auditSink != null) _hostOut.Writer.TryWrite(new HostItem(null, null, a));
    }

    /// <summary>
    /// shk：宿主异步模式下，把本条消息产生的许可推送按循环处理顺序写进外发通道，由发布任务统一发布；
    /// shk：返回 true 表示已接管（调用方不再在等待方线程发布）。同步模式返回 false，保持 demo 的"调用方线程发布"语义【§5-C-7】
    /// </summary>
    private bool RoutePushesToHost(List<PermitPush>? pushes) {
        if (!_cfg.HostedAsyncMode) return false;
        if (pushes != null)
            foreach (var p in pushes) _hostOut.Writer.TryWrite(new HostItem(p, null, null));
        return true;
    }

    /// <summary>
    /// shk：外发发布任务：逐条按序回调——推送给 PermitAvailable 订阅者、审计 / 告警给 IKernelAuditSink。
    /// shk：订阅者 / 端口异常隔离：推送订阅者异常经收件箱记告警；审计端口异常只在连续失败的第一次告警，成功一次即清零【§5-C-7 / C-14】
    /// </summary>
    private async Task PublishHostItemsAsync() {
        await foreach (var item in _hostOut.Reader.ReadAllAsync().ConfigureAwait(false)) {
            if (item.Push is { } p) {
                try { PermitAvailable?.Invoke(p); }
                catch (Exception ex) {
                    var msg = $"许可推送订阅者异常（已隔离）：{ex.Message}";
                    Post(p, () => Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, p.RmsId, msg), "PermitPushFault");
                }
                continue;
            }
            if (_auditSink == null) continue;
            try {
                if (item.AuditEvent is { } e) _auditSink.WriteAudit(e);
                else if (item.AlarmItem is { } a) _auditSink.WriteAlarm(a);
                _sinkFailStreak = 0;
            } catch (Exception ex) {
                if (_sinkFailStreak++ == 0) {
                    var msg = $"审计外发端口写入失败（已隔离，后续连续失败不再重复告警）：{ex.Message}";
                    Post(item, () => Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, null, msg), "AuditSinkFault");
                }
            }
        }
    }

    /// <summary>
    /// shk：循环线程上调用设备端口（下发 / 取消 / 补报 / 作废）的限时等待：把超时令牌传给实现，最多等 DevicePortTimeoutMs；
    /// shk：超时抛 TimeoutException，由各调用点既有的 catch 按"结果未知"处理（下发 → 冻结新增许可、按同一路线号重发；取消 → 照常等停稳证据）。
    /// shk：0 = 不限时（demo 的仿真适配器同步完成，行为不变）。超时后迟到的异常被观察掉，不会成为未观察异常【§5-C-1】
    /// </summary>
    private void WaitDevice(Func<CancellationToken, Task> call, string what) {
        int ms = _cfg.DevicePortTimeoutMs;
        if (ms <= 0) { call(CancellationToken.None).GetAwaiter().GetResult(); return; }
        using var cts = new CancellationTokenSource(ms);
        var t = call(cts.Token);
        if (!t.IsCompleted && Task.WhenAny(t, Task.Delay(ms)).GetAwaiter().GetResult() != t) {
            _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            throw new TimeoutException($"设备端口{what}超过 {ms}ms 未返回（端口实现不得等待设备回执，见 IVehicleCommandPort 契约）");
        }
        t.GetAwaiter().GetResult();   // shk：抛出实现自己的原始异常（不包 AggregateException），调用点按原语义处理
    }

    /// <summary>
    /// shk：循环线程上同步落库的限时等待：最多等 StoreTimeoutMs，超时抛 TimeoutException，交给调用点既有的写失败出口
    /// shk：（TryPersistSync → PersistFault 冻结、按拍整组重写对账；写组 → 按提交版本核对）。0 = 不限时（demo 内存库同步完成，行为不变）。
    /// shk：超时的那次写可能事后才完成：库里状态以对账时整组重写为准，迟到异常被观察掉【§5-C-2】
    /// </summary>
    private void WaitStore(Task t, string what) {
        try { WaitStoreCore(t, what); }
        catch (KernelWriterFencedException ex) {
            EnterFenced(ex, what);   // shk：写权已被接管：先转 fail-closed 再把异常交给调用点（调用点的既有出口照常处理）【v0.4 §1.3】
            throw;
        }
    }

    private void WaitStoreCore(Task t, string what) {
        int ms = _cfg.StoreTimeoutMs;
        if (ms <= 0 || t.IsCompleted) { t.GetAwaiter().GetResult(); return; }
        if (Task.WhenAny(t, Task.Delay(ms)).GetAwaiter().GetResult() != t) {
            _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            throw new TimeoutException($"落库{what}超过 {ms}ms 未完成");
        }
        t.GetAwaiter().GetResult();
    }

    /// <summary>shk：带返回值的限时落库等待（LoadAsync / NextRouteSeqAsync / GetCommitVersionAsync 用），语义同 WaitStore【§5-C-2】</summary>
    private T WaitStore<T>(Task<T> t, string what) {
        WaitStore((Task)t, what);
        return t.Result;
    }

    // ==================== shk：写权与操作回执（v0.4 §1.3 / §3.1 / §3.7；迁移方案 §2.1-阶段0 写组接口） ====================

    /// <summary>shk：写权实例标识（写进 site_runtime.writer_instance_id，只用于审计 / 交接告警）；宿主可在 Recover 前改成自己的节点名</summary>
    public string WriterInstanceId { get; set; } = $"{Environment.MachineName}#{Environment.ProcessId}";

    // shk：本实例持有的场地写权令牌（Recover 时取得；0 = 存储不支持写权 / 尚未取得）与操作序号（生成确定性操作号用，只在循环线程上读写）
    private long _writerToken;
    private long _opSeq;
    // shk：写权已被新实例接管：之后拒绝全部写入（含 Recover）与许可，只能由新实例接管场地
    private volatile bool _writerFenced;

    /// <summary>shk：当前持有的写权令牌（诊断 / 宿主日志用）</summary>
    public long WriterToken => Interlocked.Read(ref _writerToken);

    /// <summary>
    /// shk：Recover 第一步：向存储取场地写权（fencing_token 原子加一），记下令牌并把操作序号清零。
    /// shk：之后每个写组的操作号都由"令牌 + 序号"确定，换实例必然换令牌，所以操作号跨重启不重复【v0.4 §10.4-1】
    /// </summary>
    private void AcquireWriter() {
        var grant = WaitStore(_store.AcquireWriterAsync(WriterInstanceId), "AcquireWriterAsync");
        Interlocked.Exchange(ref _writerToken, grant.FencingToken);
        _opSeq = 0;
    }

    /// <summary>
    /// shk：生成一次安全写操作的身份：操作号 = 写权令牌（前 8 字节）+ 本实例操作序号（后 8 字节）组成的 Guid。
    /// shk：不用 Guid.NewGuid，保持内核"同一串输入重放得到同一串输出"；存储据操作号写 kernel_operation 回执、对同号重试做幂等【v0.4 §3.7】
    /// </summary>
    private KernelOperation NewOp(string kind, int rmsId, string? requestId) {
        Span<byte> b = stackalloc byte[16];
        BitConverter.TryWriteBytes(b[..8], Interlocked.Read(ref _writerToken));
        BitConverter.TryWriteBytes(b[8..], ++_opSeq);
        return new KernelOperation(new Guid(b), kind, rmsId, requestId, _clock.UtcNow);
    }

    /// <summary>shk：存储报告写权被接管：置 fail-closed 标志，发一次 Critical（之后的拒绝不重复告警）【v0.4 §1.3】</summary>
    private void EnterFenced(KernelWriterFencedException ex, string what) {
        if (_writerFenced) return;
        _writerFenced = true;
        Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null,
              $"场地写权已被新实例接管（落库{what}被拒：{ex.Message}），本实例已 fail-closed：不再写入、不再签发许可，由新实例接管");
    }
}
