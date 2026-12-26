using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Execution;

public sealed record RoundReport(
    int Tick,
    AssignmentResult? Dispatch,
    AssignmentResult? Repair,
    IReadOnlyList<ChargingAdvice> ChargingAdvices,
    IReadOnlyList<(string JobId, int RmsId, SubmitStatus Status, string Reason)> Submits,
    IReadOnlyList<string> Notes);

/// <summary>业务取消 / 改车的处理结果：Cancelled = 已作废（或改车已回池）；Closing = 正在撤销请求、关闭认领（下一拍继续，完成后作废 / 回池）；
/// Rejected = 不能取消（载货中 / 作业不存在 / 已完成），Reason 说明</summary>
public enum CancelJobState { Cancelled, Closing, Rejected }

/// <summary>业务取消 / 改车结果</summary>
public sealed record CancelJobResult(CancelJobState State, string Reason);

/// <summary>
/// 派车执行器，一个场地只有一个。选哪台车由策略算，这里只管执行：先认领、后提交，再按内核的结果确认或释放认领，不直接改内核状态。
/// 普通任务、充电、换层各按自己的周期算；一台车同时只能有一个认领，不会互相抢车。
/// 只有一种认领可以让出来：闲时充电、电量已够干活、又不是必须充满的车，可以被普通任务或换层叫走。
/// 按职责分文件：本文件是每拍的流程和公共部分，Dispatch 派车，Jobs 作业收尾、对账和人工操作，Waits 等待提示和堵车，Holding 取了货还不能放，
/// Yield 让位和换层。充电、避让统计是独立的类：ChargingService、EvasionAdvisor。
/// </summary>
public sealed partial class DispatchCoordinator
{
    private readonly string _siteId;
    private readonly StrategyConfig _cfg;
    private readonly SiteMap _map;
    private readonly IReadOnlyDictionary<string, IVehicleAdapter> _models;
    private readonly IJobStore _store;
    private readonly IMoveGateway _gateway;
    private readonly StrategySnapshotBuilder _builder;
    private readonly IDispatchPolicy _dispatch;
    private readonly ChargingService _charging;
    private readonly EvasionAdvisor _evasion;
    private readonly StaticReachTable _reach;   // 静态路线查表，一次会话一份
    private readonly Func<DateTime> _nowUtc;
    private readonly Dictionary<string, MoveRequest> _requests = new(StringComparer.Ordinal);   // RequestId → 原请求（同 ID 幂等重发用）
    private bool _dirty = true;
    // 自动作业（充电 / 离桩 / 让位 / 换层）编号里的时间：用真实秒数，不用拍号——拍号和流水号重启都从头编，会与没做完或已完成的旧作业撞号
    internal long JobStamp => new DateTimeOffset(DateTime.SpecifyKind(_nowUtc(), DateTimeKind.Utc)).ToUnixTimeSeconds();
    private bool _recovered;            // 重启对账完成前暂停新派车
    private readonly HashSet<int> _orphans = new();                                            // 孤儿请求车：冻结新派车，人工处置

    public List<string> Alarms { get; } = new();
    /// <summary>每条告警同时交给宿主写日志，日志里能看到任务为什么没派</summary>
    public Action<string>? OnAlarm { get; init; }
    /// <summary>作业下发过的设备指令，新的在前。已取货的作业能不能自动接着做只认它：没接或查不到记录时一律等人工</summary>
    public Func<string, Task<IReadOnlyList<DeviceTask>>> TasksOfJob { get; init; } = _ => Task.FromResult<IReadOnlyList<DeviceTask>>([]);
    /// <summary>需要人到现场核对的事（车号、说明）：宿主写进报警记录</summary>
    public Func<int?, string, Task>? OnManualCheck { get; init; }
    /// <summary>接了站台检测：车进出站台口要按检测结果放行（SetStations）</summary>
    public bool CheckStations { get; init; }
    /// <summary>人工确认启用的软单向（起点格 → 终点格，要在同一路段里），配置 Kernel:Evasion:OneWay</summary>
    public IReadOnlyList<(int From, int To)> OneWay { get; init; } = [];
    /// <summary>全局格号 → 格码（报警文字用）</summary>
    public Func<int, string?> CodeOf { get; init; } = c => $"Cell{c}";

    // 孤儿车 / 重启对账状态
    // 对外给副本：执行器随时会改这个集合，不能让外面直接遍历
    public IReadOnlySet<int> OrphanVehicles { get { lock (_diagLock) return new HashSet<int>(_orphans); } }
    public bool Recovered => _recovered;
    public List<RoundReport> Reports { get; } = new();

    public DispatchCoordinator(string siteId, StrategyConfig cfg, SiteMap map, IReadOnlyDictionary<string, IVehicleAdapter> models,
        IJobStore store, IMoveGateway gateway, StrategySnapshotBuilder builder, IDispatchPolicy dispatch, IChargingPolicy charging, Func<DateTime> nowUtc,
        ILayerRebalancePolicy? layerRebalance = null,
        IReadOnlyDictionary<int, int>? chargeCounts = null)   // chargeCounts：启动时从作业表统计的充电次数；layerRebalance：不传就用 DefaultLayerRebalancePolicy
    {
        _siteId = siteId; _cfg = cfg.Validate(); _map = map; _models = models; _store = store; _gateway = gateway;
        _builder = builder; _dispatch = dispatch; _nowUtc = nowUtc;
        _reach = new StaticReachTable(map, _cfg.Charging.EffectivePower, _cfg.Layer.AllowChangeLayer);
        _charging = new ChargingService(this, siteId, _cfg, store, gateway, builder, charging, nowUtc, chargeCounts);
        _evasion = new EvasionAdvisor(this, _cfg, map, models, store, gateway, nowUtc);
        _laneOrder = new LaneOrder(map, _cfg.Layer.FreeParkingCells?.Values.SelectMany(x => x));
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>()) foreach (int c in lane.Cells) _laneOf[c] = lane.Cells;
        _layer = layerRebalance ?? new DefaultLayerRebalancePolicy(_cfg, map);   // 层均衡策略随执行器创建
    }

    /// <summary>触发置脏（作业到达、车转 Idle、认领释放、桩/口状态变化），合并为每 DispatchEveryTicks 至多一轮。</summary>
    public void MarkDirty() { lock (_diagLock) _dirty = true; }

    /// <summary>
    /// 暂停派新作业：暂停期间不跑派车轮（不认领新作业、不建议充电），
    /// 对账、处理堵车、在途作业的取放确认照常；人工命令同时落库（site_runtime.paused），重启后保持
    /// </summary>
    public bool DispatchPaused
    {
        get { lock (_diagLock) return _paused; }
        set { lock (_diagLock) { _paused = value; _dirty = true; } }
    }
    private bool _paused;

    // ==================== 后台派车轮：持锁取快照 → 锁外计算 → 逐单持锁复核提交 ====================
    // 计算期间执行器锁是放开的：取放货确认、取消、对账照常；同一时间只有一轮在算，充电 / 让位 / 层均衡等它提交完再做，不会抢走正被选中的车。
    // 以下状态只在执行器锁内改
    private readonly CancellationTokenSource _stop = new();   // 停机：中断计算、不再开新轮、不再提交
    private Task _round = Task.CompletedTask;                 // 最近一轮
    private bool _roundRunning;
    private bool _postponed;                                  // 计算期间来了新单：充电 / 让位 / 层均衡让一轮，等新单先挑车（最多让一轮）
    private int _tick;                                        // 最近一拍

    /// <summary>最近一轮派车（含提交和随后的充电 / 让位 / 层均衡）；没有在算的轮时为已完成。异常由下一拍 TickAsync 抛出</summary>
    public Task CurrentRound => Volatile.Read(ref _round);

    /// <summary>通知停机：中断正在算的轮、不再开新轮、不再提交；立即返回</summary>
    public void RequestStop() => _stop.Cancel();

    /// <summary>停机：等在途的一拍和派车轮退出后返回；之后不会再有计算或派车提交</summary>
    public async Task StopAsync()
    {
        _stop.Cancel();
        await LockedAsync(() => Task.FromResult(true)).ConfigureAwait(false);   // 在途的一拍已结束，之后不会再开新轮
        try { await CurrentRound.ConfigureAwait(false); } catch { /* 停机时该轮结果已不需要 */ }
        await _evasion.Running.ConfigureAwait(false);
        await LockedAsync(() => Task.FromResult(true)).ConfigureAwait(false);   // 排在前面的人工命令已做完
    }

    private async Task<T> LockedAsync<T>(Func<Task<T>> body)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await body().ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    // ==================== 执行器串行化 ====================
    // 执行器内部全是普通 Dictionary / HashSet / List（请求表、孤儿、准入计时、报告、告警），异步化后用 SemaphoreSlim 串行化公开异步入口；
    // 轻量只读快照（AlarmsSnapshot / ReportsSnapshot / OrphanVehicles / DispatchPaused / MarkDirty / ClearOrphan）走 _diagLock，不跨 await 持锁。
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly object _diagLock = new();

    /// <summary>诊断列表（Reports / Alarms）最多保留条数，超出丢最旧的，防止长期运行内存无界增长</summary>
    public int DiagnosticsKeep { get; init; } = 10000;
    private const int ReportsKeep = 200;   // 派车报告每份可能带几百上千条没派的单，只留最近的

    /// <summary>告警列表的线程安全副本（宿主 / 界面读这个，不要直接遍历 Alarms）</summary>
    public IReadOnlyList<string> AlarmsSnapshot() { lock (_diagLock) return Alarms.ToList(); }

    /// <summary>派车轮报告的线程安全副本</summary>
    public IReadOnlyList<RoundReport> ReportsSnapshot() { lock (_diagLock) return Reports.ToList(); }

    internal void AddAlarm(string msg) { lock (_diagLock) Alarms.Add(msg); OnAlarm?.Invoke(msg); }

    internal void AddReport(RoundReport report) { lock (_diagLock) Reports.Add(report); }

    private bool IsDirty { get { lock (_diagLock) return _dirty; } set { lock (_diagLock) _dirty = value; } }

    /// <summary>裁剪诊断列表到 DiagnosticsKeep 条（每个公开入口收尾时调用）</summary>
    private void TrimDiagnostics()
    {
        lock (_diagLock)
        {
            if (Alarms.Count > DiagnosticsKeep) Alarms.RemoveRange(0, Alarms.Count - DiagnosticsKeep);
            if (Reports.Count > ReportsKeep) Reports.RemoveRange(0, Reports.Count - ReportsKeep);
        }
    }

    /// <summary>每拍入口（串行化包装，逻辑见 TickCoreAsync）；只负责开启派车轮，不等它算完（要等用 CurrentRound）</summary>
    public async Task TickAsync(int nowTick)
    {
        Exception? failed = null;
        await _sync.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stop.IsCancellationRequested) return;
            _tick = nowTick;
            if (_round.IsFaulted) { failed = _round.Exception!.GetBaseException(); Volatile.Write(ref _round, Task.CompletedTask); }
            await TickCoreAsync(nowTick).ConfigureAwait(false);
        }
        finally { TrimDiagnostics(); _sync.Release(); }
        if (failed is not null) throw new InvalidOperationException("派车轮异常：" + failed.Message, failed);
    }

    /// <summary>每拍调用（宿主在 kernel.PumpAsync() 之后）：先对账/收尾，再按节拍开派车轮（后台算）；上一轮还在算时只做对账 / 收尾。</summary>
    private async Task TickCoreAsync(int nowTick)
    {
        // 先重启对账 → 常规对账 → 等太久的告警
        if (!_recovered) await RecoverCoreAsync(nowTick).ConfigureAwait(false);
        // 以下各步互相隔开：一步出错只跳过它自己，后面的照做
        await StepAsync("核对作业", () => ReconcileAsync(nowTick)).ConfigureAwait(false);
        AlarmAdmissionWait(nowTick);
        await StepAsync("移位收尾", () => FinishIdleMovesAsync(nowTick)).ConfigureAwait(false);   // 移位到位收尾：暂停派车时也要做，否则车一直被到位的作业占着
        // 可派的作业或空闲的车有变化就要重新算一轮；两轮之间至少隔 DispatchEveryTicks
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        _charging.TrackIdle(ks);
        await StepAsync("与空闲车解绑", () => ReleaseIdleVehiclesAsync(ks, nowTick)).ConfigureAwait(false);
        await StepAsync("放回堵死的单", () => ReleaseJamsAsync(ks, nowTick)).ConfigureAwait(false);
        await StepAsync("告诉内核任务占用", () => SendTrafficPlanAsync(ks)).ConfigureAwait(false);
        bool known = await StepAsync("核对先后", () => RefreshWaitsAsync(ks, nowTick)).ConfigureAwait(false);
        string sig = WorkSignature(ks);   // 对账之后取一次数（对账可能已改变内核状态）
        if (sig != _lastWorkSig) { _lastWorkSig = sig; IsDirty = true; }
        if (nowTick >= _retryAtTick) IsDirty = true;   // 有单还没派出：到兜底间隔再算一轮，平时只在车 / 任务 / 占位有变化时才算
        bool paused;
        lock (_diagLock) paused = _paused;
        await StepAsync("检查充电", async () =>
        {
            var onCars = await _charging.WatchAsync(ks, paused).ConfigureAwait(false);
            foreach (var (rms, w) in _carHalts) onCars[rms] = w;
            Volatile.Write(ref _carWaits, onCars);
        }).ConfigureAwait(false);
        if (!known) return;   // 哪些单现在不能派没算出来，这一拍不派新单
        if (paused) return;   // 暂停派新作业：不跑派车轮（脏标记保留，恢复后立即补一轮）
        if (_roundRunning) return;
        if (IsDirty && nowTick - _lastRoundTick >= _cfg.Dispatch.DispatchEveryTicks && await BeginRoundAsync(nowTick).ConfigureAwait(false))
            return;   // 充电 / 让位 / 层均衡由该轮提交完接着做
        await AfterRoundAsync(ks, nowTick, null).ConfigureAwait(false);
    }

    /// <summary>派车轮之后（执行器锁内）：充电 → 让位 → 层均衡。round = 刚提交完的那轮所用的快照，本拍没开轮为 null</summary>
    private async Task AfterRoundAsync(SiteSnapshot ks, int nowTick, StrategySnapshot? round)
    {
        if (round is not null)
        {
            // 计算期间来的新单还没挑过车：下面三项让它一轮；连续都有新单时不再让，免得充电一直轮不到
            var seen = round.Jobs.Where(j => j.Status == JobStatus.New).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
            _postponed = !_postponed && _store.All().Any(j => j.Status == JobStatus.New && j.Kind == IntentKind.Transport && j.PreconditionsMet && !seen.Contains(j.JobId));
            if (_postponed) IsDirty = true;
        }
        if (_postponed) return;
        await StepAsync("告诉内核任务占用", () => SendTrafficPlanAsync(ks)).ConfigureAwait(false);   // 刚派出的单也要算进去
        await StepAsync("充电", _charging.RoundAsync).ConfigureAwait(false);   // 充电独立周期，放在派车轮之后：真实作业先挑车
        await StepAsync("空闲车让位", () => YieldIdleBlockersAsync(ks, nowTick, round)).ConfigureAwait(false);
        _evasion.Start();
        await StepAsync("调车", () => RebalanceLayersAsync(nowTick, round is not null)).ConfigureAwait(false);   // 层均衡放在派车轮之后：真实作业先挑车，层均衡只用本拍之后仍然空闲的车
    }

    // ==================== 充电的对外入口（排队进执行器锁，逻辑见 ChargingService） ====================
    /// <summary>业务确认开始充电</summary>
    public Task ConfirmChargingStartedAsync(string jobId, int now) => LockedAsync(async () => { await _charging.ConfirmStartedAsync(jobId, now).ConfigureAwait(false); return true; });

    /// <summary>停用充电位，正在去该桩的车重新选桩</summary>
    public Task<(ManualResult? Result, IReadOnlyList<int> LowSoc, IReadOnlyList<int> Redirected)> DisableChargerAsync(
        ChargerConfig charger, Func<Task<ManualResult>> disable, int now, string reason) => LockedAsync(() => _charging.DisableAsync(charger, disable, now, reason));

    /// <summary>人工去充电</summary>
    public Task<(bool Done, string Message)> GoChargeAsync(int rms) => LockedAsync(() => _charging.GoAsync(rms));

    /// <summary>人工结束充电</summary>
    public Task<(bool Done, string Message)> EndChargeAsync(int rms, int now) => LockedAsync(() => _charging.EndAsync(rms, now));

    /// <summary>该格所在巷道的全部格；不在巷道里返回空</summary>
    internal IEnumerable<int> LaneCells(int cell) => _laneOf.TryGetValue(cell, out var lane) ? lane : Enumerable.Empty<int>();
    private readonly Dictionary<int, IReadOnlyList<int>> _laneOf = new();
}
