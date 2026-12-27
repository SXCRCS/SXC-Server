using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 一处要写库的东西：一台车，或一条不属于哪台车的记录。只记有没有改动、是不是正在写、写没写成；内容到真要写时才取最新的，不攒旧的
/// </summary>
internal sealed class StoreSlot
{
    /// <summary>取最新的内容开始写；Done = 有结果后做什么（true = 写成）</summary>
    public required Func<(Task Write, Action<bool> Done)> Begin;
    public int? RmsId;
    public bool Dirty;                                  // 有改动还没开始写
    public (Task Write, Action<bool> Done)? Work;       // 正在写的那次
    public DateTime StartedAt, RetryAt;
    /// <summary>上一次没写成，或这次太久没有结果：一直重写，写成前不给这台车放行、不接新路线</summary>
    public bool Failing;
    /// <summary>写成了，等着它的（路线、取消、放行）还没看过要不要发</summary>
    public bool Untold;
    private int _begun, _saved;                         // 开始过几次写、写成到第几次
    private readonly List<(int Upto, TaskCompletionSource<bool> Tcs)> _waiters = new();

    public bool Settled => !Dirty && Work is null;
    public void Started() => _begun++;
    public void Saved() => _saved = _begun;

    /// <summary>等到现在为止的改动写库有结果：true = 都写进去了，false = 这次没写成（后台接着重写）</summary>
    public Task<bool> WhenSaved()
    {
        if (Settled) return Task.FromResult(true);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiters.Add((Dirty ? _begun + 1 : _begun, tcs));
        return tcs.Task;
    }

    /// <summary>写成以后该做的都做完了，再放开等着的</summary>
    public void Release()
    {
        if (_waiters.Count == 0) return;
        foreach (var w in _waiters.Where(w => w.Upto <= _saved)) w.Tcs.TrySetResult(true);
        _waiters.RemoveAll(w => w.Upto <= _saved);
    }

    /// <summary>没写成，或以后不再写了（写权被接管、停机）：等着的都放开，告诉他们没写成</summary>
    public void Fail()
    {
        foreach (var w in _waiters) w.Tcs.TrySetResult(false);
        _waiters.Clear();
    }
}

/// <summary>
/// 写库队列（只在循环线程上调用）。内部计算马上生效，不等库；对外发的指令、放行、报的成功，都等对应的内容写进库（VehicleRuntime.Saved）。
/// 每台车各写各的，一次只有一份在写：一条消息处理完，有改动又没在写的，取一份最新快照去写；写完投一条消息回循环，由 OnSaved 把等着的发出去。
/// 没写成就一直重写最新的，不回滚：当场提示是哪台车、为什么，满 1 分钟才报警（StepGuard）。
/// 存储当场写完的（内存库）当场就算写成。
/// </summary>
/// <param name="post">把写库结果投进收件箱（可能在别的线程上调用）</param>
internal sealed class StoreQueue(IKernelStore store, KernelConfig cfg, SiteMap map, IClock clock, SiteTicks ticks, WriterFence fence,
    SiteState state, StepGuard guard, KernelJournal journal, Dictionary<int, VehicleRuntime> vehicles, Action<string, Func<Task>> post)
{
    private static readonly TimeSpan SlowAfter = TimeSpan.FromSeconds(2);   // 写了这么久还没结果就提示
    private bool _stopped;                                                  // 停机写完了，不会再写
    private readonly Dictionary<object, StoreSlot> _loose = new();          // 不属于哪台车的：隔离格、停用设施、无主租约（键 = 租约号），认领关闭（键 = 作业号 + 认领版本）
    private TimeSpan RetryAfter => TimeSpan.FromMilliseconds(cfg.PersistRetryIntervalTicks * map.TickMs);

    /// <summary>一台车写成以后做什么：发等着的路线、取消、放行；返回有没有发出东西</summary>
    public Func<VehicleRuntime, Task<bool>> OnSaved { get; set; } = _ => Task.FromResult(false);

    // ==================== 车 ====================

    /// <summary>这台车有改动，消息处理完再写</summary>
    public void Mark(VehicleRuntime v) => SlotOf(v).Dirty = true;

    /// <summary>这台车有改动，现在就写。返回是不是当场写成了；没有的等写完由 OnSaved 接着做</summary>
    public bool Save(VehicleRuntime v)
    {
        var slot = SlotOf(v);
        slot.Dirty = true;
        return Start(slot);
    }

    /// <summary>租约变了：归哪台车的随那台车一起写，不属于哪台车的单独写</summary>
    public void SaveLease(Lease lease)
    {
        if (vehicles.TryGetValue(lease.OwnerRmsId, out var v)) { v.UnsavedLeases[lease.LeaseId] = lease; Mark(v); }
        else Put(lease.LeaseId, () => store.SaveLeaseAsync(lease));
    }

    /// <summary>请求账本改了一行，随所属的车一起写。没登记的车没有地方跟，不写（重启后同号再提交照样拒绝）</summary>
    public void SaveMove(MoveRequestRecord record)
    {
        if (!vehicles.TryGetValue(record.RmsId, out var v)) return;
        v.UnsavedMoves[record.RequestId] = record;
        Mark(v);
    }

    /// <summary>写一条不属于哪台车的，现在就写；saved = 写成后做什么。同一条又改了，写最新的</summary>
    public void Put(object key, Func<Task> write, Action? saved = null)
    {
        (Task, Action<bool>) Begin() => (Run(write), ok => { if (ok) saved?.Invoke(); });
        if (_loose.TryGetValue(key, out var slot)) slot.Begin = Begin;
        else _loose[key] = slot = new StoreSlot { Begin = Begin };
        slot.Dirty = true;
        Start(slot);
    }

    private StoreSlot SlotOf(VehicleRuntime v) => v.Store ??= new StoreSlot { RmsId = v.RmsId, Begin = () => Begin(v) };

    private (Task, Action<bool>) Begin(VehicleRuntime v)
    {
        var snap = Snapshot(v);
        var leases = v.UnsavedLeases.Values.ToList();
        var moves = v.UnsavedMoves.Values.ToList();
        v.UnsavedLeases.Clear(); v.UnsavedMoves.Clear();
        return (Run(() => store.SaveVehicleAsync(new VehicleWrite(snap, leases, moves))), ok =>
        {
            if (ok) { v.Saved = snap; return; }
            // 没写成的带到下一次；这期间又变过的以新的为准
            foreach (var l in leases) v.UnsavedLeases.TryAdd(l.LeaseId, l);
            foreach (var m in moves) v.UnsavedMoves.TryAdd(m.RequestId, m);
        });
    }

    /// <summary>这台车现在的样子：内存里的全部，版本加一。库里只会偏旧不会少占：缩小占用晚写没关系，扩大的写成了才放行</summary>
    private VehicleSnapshot Snapshot(VehicleRuntime v) => new(
        v.RmsId, v.ModelId, v.TimingMultiplier, v.State, v.LastConfirmed, v.Route,
        v.Route != null && v.GrantedStep >= 0 ? new StepMark(v.Route.RouteId, v.GrantedStep) : null,
        v.Route != null && v.ConfirmedStep >= 0 ? new StepMark(v.Route.RouteId, v.ConfirmedStep) : null,
        v.Residual is { } r ? new ResidualRecord(r.Route, r.Confirmed, r.Granted) : null,
        v.ExtraCells.Order().ToList(),
        v.TailCells.Order().ToList(),
        v.Continuation, ++v.SnapshotVersion, v.Pending, v.ReqProgress, v.Command, v.CommitVersion, v.Height, v.Load,
        v.StateRecord is { } rec ? rec with { State = v.State } : null,
        ClosingRouteId: v.IsClosing ? v.Route!.RouteId : null,
        OrderBasis: v.OrderBasis,
        RouteState: v.RouteState,
        LastEndedRequestId: v.LastEndedRequestId, LastEndedOutcome: v.LastEndedOutcome, LastCompletedRequestId: v.LastCompletedRequestId,
        ModelVersion: v.Model.ModelVersion,
        StateBeforeFreeze: v.StateBeforeFreeze,
        CompletionSeen: v.CompletedReported,
        LastConfirmedAtUtc: ticks.TickToUtc(v.ConfirmedAtTick),
        Generation: v.Generation);

    // ==================== 写 ====================

    /// <summary>有改动、没在写、没在等重试的，开始写。返回是不是当场写成了</summary>
    private bool Start(StoreSlot slot)
    {
        if (!slot.Dirty || slot.Work is not null || fence.IsFenced || clock.UtcNow < slot.RetryAt) return false;
        slot.Dirty = false;
        slot.StartedAt = clock.UtcNow;
        slot.Started();
        var work = slot.Begin();
        slot.Work = work;
        if (work.Write.IsCompleted) return Finish(slot);
        _ = work.Write.ContinueWith(_ => post("StoreWritten", () => FinishLaterAsync(slot)), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return false;
    }

    private static Task Run(Func<Task> write)
    {
        try { return write(); }
        catch (Exception ex) { return Task.FromException(ex); }
    }

    /// <summary>一次写有结果了。没写成的隔一会儿重写最新的</summary>
    private bool Finish(StoreSlot slot)
    {
        var (write, done) = slot.Work!.Value;
        slot.Work = null;
        bool ok = write.IsCompletedSuccessfully;
        done(ok);
        if (ok)
        {
            slot.Failing = false;
            slot.Untold = true;
            slot.RetryAt = default;
            slot.Saved();
            guard.Report("写库", slot.RmsId, null);
            return true;
        }
        var ex = write.Exception?.GetBaseException() ?? new TaskCanceledException("写库被取消");
        slot.Dirty = true;
        slot.RetryAt = clock.UtcNow + RetryAfter;
        slot.Fail();
        if (ex is KernelWriterFencedException) EnterFenced(ex);
        else Fail(slot, ex);
        return false;
    }

    private void Fail(StoreSlot slot, Exception ex)
    {
        if (!slot.Failing && slot.RmsId is int rms)
            journal.Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, rms, ex.Message, "一直重写最新的，写成前不给这台车放行、不下发"));
        slot.Failing = true;
        guard.Report("写库", slot.RmsId, ex);
    }

    private async Task FinishLaterAsync(StoreSlot slot)
    {
        if (slot.Work is null) return;
        var v = slot.RmsId is int rms && vehicles.TryGetValue(rms, out var x) && x.Store == slot ? x : null;
        bool blocked = v is not null && RouteDispatcher.CommitBlockedReason(v) is not null;
        if (!Finish(slot) || v is null) return;
        slot.Untold = false;
        await OnSaved(v).ConfigureAwait(false);
        if (blocked) state.ChangeVersion++;   // 之前在等它写成的（排队的请求）可以再试了
    }

    /// <summary>一条消息处理完：有改动的都开始写，当场写成的把等着的都发出去。处理消息时就写成的也算：那时只发了它自己要发的，别的（如还没发给车的路线）在这里补。返回有没有又发出东西</summary>
    public async Task<bool> FlushAsync()
    {
        bool sent = false;
        foreach (var v in vehicles.Values.Where(v => v.Store is { Dirty: true } or { Untold: true }).ToList())
        {
            Start(v.Store!);
            if (!v.Store!.Untold) continue;
            v.Store.Untold = false;
            sent |= await OnSaved(v).ConfigureAwait(false);
        }
        foreach (var v in vehicles.Values) v.Store?.Release();
        if (_loose.Count == 0) return sent;
        foreach (var (key, slot) in _loose.ToList())
        {
            Start(slot);
            slot.Release();
            if (slot.Settled) _loose.Remove(key);
        }
        return sent;
    }

    /// <summary>每拍看一眼：写了很久还没结果的，提示并先不给这台车放行</summary>
    public void Watch()
    {
        foreach (var slot in Slots())
            if (slot.Work is not null && clock.UtcNow - slot.StartedAt > SlowAfter) Fail(slot, new TimeoutException("写库一直没有结果，数据库慢或者被锁住了"));
    }

    private List<StoreSlot> Slots() => vehicles.Values.Select(v => v.Store).OfType<StoreSlot>().Concat(_loose.Values).ToList();

    /// <summary>等到现在为止的改动写库有结果（true = 都写成了），给循环外面等的人用：这台车的；没给车号 = 不属于哪台车的，all = 全部（一键登记会动好几台车）</summary>
    public Task<bool> WhenSaved(int? rmsId, bool all = false)
    {
        List<StoreSlot> slots = rmsId is not int rms ? all ? Slots() : [.. _loose.Values] : vehicles.TryGetValue(rms, out var v) && v.Store is { } slot ? [slot] : [];
        return fence.IsFenced || _stopped ? Task.FromResult(slots.All(s => s.Settled)) : AllAsync(slots.Select(s => s.WhenSaved()).ToList());
        static async Task<bool> AllAsync(List<Task<bool>> waits) => (await Task.WhenAll(waits).ConfigureAwait(false)).All(ok => ok);
    }

    /// <summary>停机：循环已经关了，内存不会再变，把没写完的写完。返回限时内没写完的（空 = 都写完了）</summary>
    public async Task<IReadOnlyList<string>> DrainAsync()
    {
        var until = DateTime.UtcNow.AddMilliseconds(cfg.StoreTimeoutMs > 0 ? cfg.StoreTimeoutMs : 5000);
        while (true)
        {
            foreach (var slot in Slots())
            {
                if (slot.Work is { Write.IsCompleted: true }) Finish(slot);
                slot.RetryAt = default;   // 要停了，不等下次重试的时间
                Start(slot);
            }
            var left = Slots().Where(s => !s.Settled).ToList();
            if (left.Count == 0 || fence.IsFenced || DateTime.UtcNow >= until)
            {
                _stopped = true;
                foreach (var slot in Slots()) { slot.Release(); slot.Fail(); }   // 还有人在等的放开
                return left.Select(s => s.RmsId is int rms ? $"车{rms}" : "场地").Distinct().ToList();
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>写权被新实例接管：什么都不再写、不再放行，只告警一次</summary>
    public void EnterFenced(Exception ex)
    {
        foreach (var slot in Slots()) slot.Fail();
        if (fence.TryEnterFenced())
            journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"场地写权已被新实例接管（写库被拒：{ex.Message}），本实例已 fail-closed：不再写入、不再签发许可，由新实例接管");
    }

    // ==================== 路线号 ====================

    private long _next = 1, _last;                       // 手里这一段：还没用的 _next～_last
    private (long First, int Count)? _spare;             // 备着的下一段
    private Task? _taking;
    private DateTime _takeAt;

    /// <summary>号用完了、新的还没取到</summary>
    public bool OutOfIds => _next > _last && _spare is null;

    /// <summary>
    /// 下一个号，格式 "{前缀}{序号}-V{车号}"（路线号 R、请求号 Q 共用一个序列）。序列全历史单调，重启、路线删净都不会复用旧号，迟到的旧路线事件不会被当成新路线的。
    /// 手里剩一半就在后台取下一段；用完了还没取到返回 null
    /// </summary>
    public string? NewId(char prefix, int rmsId)
    {
        if (_spare is null && _last - _next < _size / 2) TakeIds();
        if (_next > _last && _spare is { } b) { (_next, _last, _size, _spare) = (b.First, b.First + b.Count - 1, b.Count, null); }
        return _next > _last ? null : $"{prefix}{_next++}-V{rmsId}";
    }
    private int _size;

    /// <summary>取一段号；返回的任务有结果时号已经备好（启动时等它，平时不等）</summary>
    public Task TakeIds()
    {
        if (_taking is not null || _spare is not null || fence.IsFenced || clock.UtcNow < _takeAt) return _taking ?? Task.CompletedTask;
        Task<(long, int)> take;
        try { take = store.TakeRouteSeqAsync(); }
        catch (Exception ex) { take = Task.FromException<(long, int)>(ex); }
        if (take.IsCompleted) { Taken(take); return Task.CompletedTask; }
        _taking = take;
        _ = take.ContinueWith(_ => post("RouteSeqTaken", () =>
        {
            _taking = null;
            if (OutOfIds) state.ChangeVersion++;   // 等着号的可以算路了
            Taken(take);
            return Task.CompletedTask;
        }), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return take;
    }

    private void Taken(Task<(long First, int Count)> take)
    {
        if (take.IsCompletedSuccessfully)
        {
            _spare = take.Result;
            guard.Report("取路线号", null, null);
            return;
        }
        _takeAt = clock.UtcNow + RetryAfter;
        guard.Report("取路线号", null, take.Exception?.GetBaseException() ?? new TaskCanceledException());
    }
}
