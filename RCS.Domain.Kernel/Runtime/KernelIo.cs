using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 内核对外 IO（循环线程上调用）：设备端口与落库的限时等待、写权与操作身份、唯一的车辆整行快照写、异步写失败观测队列。
/// 只依赖存储端口、配置、写权、拍号与内核日志，不回调任何领域服务。
/// </summary>
internal sealed class KernelIo(IKernelStore store, KernelConfig cfg, IClock clock, WriterFence fence, SiteTicks ticks, KernelJournal journal)
{
    private readonly IKernelStore _store = store;
    private readonly KernelConfig _cfg = cfg;
    private readonly IClock _clock = clock;
    private readonly WriterFence _fence = fence;
    private readonly SiteTicks _ticks = ticks;
    private readonly KernelJournal _journal = journal;

    // ==================== 限时等待 ====================

    /// <summary>设备端口"尽力而为"调用：限时等待，失败只记 Warning 告警（结果未知由各处既有出口继续处理）</summary>
    public async Task TryDeviceAsync(Func<CancellationToken, Task> call, string what, AlarmKind kind, int rmsId, Func<Exception, string> message) {
        try { await WaitDeviceAsync(call, what).ConfigureAwait(false); }
        catch (Exception ex) { _journal.Raise(AlarmLevel.Warning, kind, rmsId, message(ex)); }
    }

    /// <summary>循环线程上调用设备端口的限时等待（DevicePortTimeoutMs；0 = 不限时）</summary>
    public Task WaitDeviceAsync(Func<CancellationToken, Task> call, string what) =>
        BoundedWait.DeviceAsync(call, what, _cfg.DevicePortTimeoutMs);

    /// <summary>
    /// 循环线程上同步落库的限时等待（StoreTimeoutMs；0 = 不限时），超时交给调用点既有的写失败出口；
    /// 写权已被接管时先转 fail-closed 再把异常交给调用点
    /// </summary>
    public async Task WaitStoreAsync(Task t, string what) {
        try { await BoundedWait.StoreAsync(t, what, _cfg.StoreTimeoutMs).ConfigureAwait(false); }
        catch (Exception ex) {
            StoreFaults++;
            if (ex is KernelWriterFencedException fenced) EnterFenced(fenced, what);
            throw;
        }
    }

    /// <summary>同步落库出错的次数：做一件事前后比一下，就知道没办成是不是因为库</summary>
    public long StoreFaults { get; private set; }

    /// <summary>带返回值的限时落库等待（LoadAsync / NextRouteSeqAsync / GetCommitVersionAsync 用），语义同 WaitStoreAsync</summary>
    public async Task<T> WaitStoreAsync<T>(Task<T> t, string what) {
        await WaitStoreAsync((Task)t, what).ConfigureAwait(false);
        return await t.ConfigureAwait(false);
    }

    // ==================== 写权与操作回执 ====================

    /// <summary>Recover 第一步：向存储取场地写权（fencing_token 原子加一），记下令牌并把操作序号清零</summary>
    public async Task AcquireWriterAsync(string writerInstanceId) {
        var grant = await WaitStoreAsync(_store.AcquireWriterAsync(writerInstanceId), "AcquireWriterAsync").ConfigureAwait(false);
        _fence.Acquire(grant.FencingToken);
    }

    /// <summary>
    /// 从存储的持久序列取下一个号，格式 "{前缀}{序号}-V{车号}"（路线号 R、请求号 Q 共用一个序列）。序列全历史单调，进程重启、
    /// 库里路线删净都不会复用旧号，迟到的旧路线事件不会被当成新路线的输入。取号失败告警并返回 null
    /// </summary>
    public async Task<string?> NewIdAsync(char prefix, int rmsId, string what) {
        try { return $"{prefix}{await WaitStoreAsync(_store.NextRouteSeqAsync(), "NextRouteSeqAsync").ConfigureAwait(false)}-V{rmsId}"; }
        catch (Exception ex) {
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, rmsId, $"车{rmsId} 取{what}失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>限时落一条租约 / 隔离记录</summary>
    public Task SaveLeaseAsync(Lease lease) => WaitStoreAsync(_store.SaveLeaseAsync(lease), "SaveLeaseAsync");

    /// <summary>生成一次安全写操作的身份（令牌 + 序号，确定性，可回放）</summary>
    public KernelOperation NewOp(string kind, int rmsId, string? requestId) =>
        _fence.NewOperation(kind, rmsId, requestId, _clock.UtcNow);

    /// <summary>存储报告写权被接管：置 fail-closed 标志，发一次 Critical（之后的拒绝不重复告警）</summary>
    private void EnterFenced(KernelWriterFencedException ex, string what) {
        if (!_fence.TryEnterFenced()) return;
        _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null,
              $"场地写权已被新实例接管（落库{what}被拒：{ex.Message}），本实例已 fail-closed：不再写入、不再签发许可，由新实例接管");
    }

    // ==================== 落库辅助 ====================

    /// <summary>
    /// 位置组原子写——已确认步（带路线号）、车尾格、残余、最后确认位姿一次写成，版本单调加一。
    /// 扩大或保持占用（注册、生成残余、结束路线、人工登记、空闲车移动）同步写；只缩小占用（确认推进、残余推进 / 清除）可异步写，
    /// 存储按版本丢弃晚到的旧写，异步写不会覆盖之后的同步写，也不会出现"步号写成、车尾没写"的半成功
    /// 附加冻结格也在这一行里：增加（扩大占用）必须同步，清空可异步
    /// </summary>
    /// <param name="what">写失败时报警里的叫法</param>
    public Task SaveProgressAsync(VehicleRuntime v, bool sync, string what = "位置组") {
        var task = SaveVehicleTask(v);
        if (sync) return WaitStoreAsync(task, what);   // 同步写限时等待，超时按写失败走调用点的 PersistFault 出口
        ObserveAsyncWrite(task, v.RmsId, what);   // 异步写失败入观测队列，Pump 里补写
        return Task.CompletedTask;
    }

    /// <summary>
    /// 按当前内存组装整行单车快照（版本加一）。
    /// 只有状态列例外：取最近一次写成的状态写组 PersistedStateRecord（状态只由状态写组 / 对账写组改变；状态写组写失败时内存照常迁移、
    /// 库里在对账前保持旧写组）。其余字段一律取内存现值：内存先于库只会让库里偏新，不会少占
    /// </summary>
    public VehicleSnapshot BuildSnapshot(VehicleRuntime v) {
        var rec = v.PersistedStateRecord;
        return new VehicleSnapshot(
            v.RmsId, v.ModelId, v.TimingMultiplier,
            rec?.State ?? v.State,
            v.LastConfirmed,
            v.Route,
            v.Route != null && v.GrantedStep >= 0 ? new StepMark(v.Route.RouteId, v.GrantedStep) : null,
            v.Route != null && v.ConfirmedStep >= 0 ? new StepMark(v.Route.RouteId, v.ConfirmedStep) : null,
            v.Residual is { } r ? new ResidualRecord(r.Route, r.Confirmed, r.Granted) : null,
            v.ExtraCells.OrderBy(c => c).ToList(),
            v.TailCells.OrderBy(c => c).ToList(),
            v.Continuation,
            ++v.SnapshotVersion,
            v.Pending,
            v.ReqProgress,
            v.Command,
            v.CommitVersion,
            v.Height, v.Load,
            rec,
            ClosingRouteId: v.IsClosing ? v.Route!.RouteId : null,   // 收尾中标记派生自 IsClosing
            OrderBasis: v.OrderBasis,   // 排序基准与水位同一快照写（位置组）
            RouteState: v.RouteState,   // 路线状态记录（活跃路线的状态 / 收尾意图 / 取消属性，或最近一条终态）随位置组写
            LastEndedRequestId: v.LastEndedRequestId, LastEndedOutcome: v.LastEndedOutcome, LastCompletedRequestId: v.LastCompletedRequestId,
            ModelVersion: v.Model.ModelVersion,
            StateBeforeFreeze: v.StateBeforeFreeze,
            CompletionSeen: v.CompletedReported,
            LastConfirmedAtUtc: _ticks.TickToUtc(v.ConfirmedAtTick),
            LastOperationId: v.LastOperationId,
            Generation: v.Generation);
    }

    /// <summary>
    /// 唯一的车辆写：组装整行快照（with 带出"先落库后改内存"的待生效新值）→ 交存储。带操作身份时快照的 LastOperationId 记成本次操作号，
    /// 内存的 LastOperationId 由调用方在同步写成功后更新（OnOpPersisted）。返回存储任务，同步 / 异步由调用方决定
    /// </summary>
    public Task SaveVehicleTask(VehicleRuntime v, Func<VehicleSnapshot, VehicleSnapshot>? with = null,
                                KernelOperation? op = null, IReadOnlyList<string>? deleteRouteIds = null) {
        var snap = BuildSnapshot(v);
        if (with != null) snap = with(snap);
        if (op != null) snap = snap with { LastOperationId = op.OperationId };
        return _store.SaveVehicleAsync(new VehicleWrite(snap, op, deleteRouteIds));
    }

    /// <summary>带操作身份的写已写成：内存记下最近操作号（之后的整行快照都带它）</summary>
    public static void OnOpPersisted(VehicleRuntime v, KernelOperation? op) { if (op != null) v.LastOperationId = op.OperationId; }

    // ==================== 异步写失败观测 ====================

    // 异步写（只缩小占用的写）失败的观测队列。回调线程只入队，不碰内核状态，单写者不变；Pump 里由写者线程取出处理
    public System.Collections.Concurrent.ConcurrentQueue<(int RmsId, string What, string Error)> AsyncWriteFaults { get; } = new();

    /// <summary>给异步写挂故障观察；回调线程只入队，不碰内核状态</summary>
    public void ObserveAsyncWrite(Task t, int rmsId, string what) {
        if (t.IsCompletedSuccessfully) return;
        t.ContinueWith(x => AsyncWriteFaults.Enqueue((rmsId, what, x.Exception?.GetBaseException().Message ?? "未知错误")),
                       TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }
}
