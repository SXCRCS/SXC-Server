using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Domain.Kernel.Vehicles;
// shk：迁自 kernel-demo Scheduling.Strategies/Execution/DispatchCoordinator.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Execution，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
// shk：原 using Scheduling.Strategies.Dispatch 已由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Execution;

// yzc: 策略规格 §3.6 / §3.8 / §8 —— 策略执行器 DispatchCoordinator（每场地唯一活动执行器，跑在内核单写者之外）。
//      只执行建议：按统一优先序逐个"先认领、后提交"，按结果确认/释放认领；不做启发式选择、不绕 SubmitMove、不直接写内核状态。
//      三类作业各自独立：派车轮只算普通作业；充电按自己的周期评估（ChargingRoundAsync）；层均衡按自己的周期评估。三者共用"一车一个活动认领"，不会抢同一辆车。
//      唯一允许让出的认领：闲充中、电量已达工作电量且不是强制充满的车，可被普通作业 / 层均衡叫走。

public sealed record RoundReport(
    int Tick,
    AssignmentResult? Dispatch,
    AssignmentResult? Repair,
    IReadOnlyList<ChargingAdvice> ChargingAdvices,
    IReadOnlyList<(string JobId, int RmsId, SubmitStatus Status, string Reason)> Submits,
    IReadOnlyList<string> Notes);

/// <summary>shk：业务取消 / 改车的处理结果：Cancelled = 已作废（或改车已回池）；Closing = 正在撤销请求、关闭认领（下一拍继续，完成后作废 / 回池）；
/// shk：Rejected = 不能取消（载货中 / 作业不存在 / 已完成），Reason 说明【迁移方案§2.3.12 E-3】</summary>
public enum CancelJobState { Cancelled, Closing, Rejected }

/// <summary>shk：业务取消 / 改车结果【迁移方案§2.3.12 E-3】</summary>
public sealed record CancelJobResult(CancelJobState State, string Reason);

public sealed class DispatchCoordinator
{
    private readonly string _siteId;
    private readonly StrategyConfig _cfg;
    private readonly SiteMap _map;
    private readonly IReadOnlyDictionary<string, IVehicleAdapter> _models;
    private readonly IJobStore _store;
    private readonly IMoveGateway _gateway;
    private readonly StrategySnapshotBuilder _builder;
    private readonly IDispatchPolicy _dispatch;
    private readonly IChargingPolicy _charging;
    private readonly Func<DateTime> _nowUtc;
    private readonly Dictionary<string, MoveRequest> _requests = new(StringComparer.Ordinal);   // yzc: RequestId → 原请求（同 ID 幂等重发用）
    private readonly Dictionary<int, int> _lastAdvice = new();
    private readonly Dictionary<int, int> _lastUnreachable = new();
    private int _lastRoundTick = int.MinValue / 2;
    private bool _dirty = true;
    private string _lastWorkSig = "";   // yzc: 上一拍的可派作业 + 空闲车签名（自动置脏用）
    private long _chargeSeq;            // yzc: 充电意图作业号单调序号（同一拍重复建议也不撞号）
    private readonly StaticReachTable _reach;                                 // 静态路线查表（到桩能耗），一次会话一份
    private DateTime _chargeNextEvalUtc = DateTime.MinValue;                  // 下次充电评估时刻（周期 EvalPeriodSeconds）
    private readonly Dictionary<int, DateTime> _idleSince = new();            // 车号 → 从何时起空闲（无路线、无认领、可派），充电等待时间用
    private readonly Dictionary<int, int> _chargeCounts;                      // 车号 → 上次充到 100% 之后正常充完的次数
    private readonly Dictionary<int, (string JobId, double Soc, DateTime SinceUtc, bool Alarmed)> _chargeProgress = new();   // 充电中电量停滞检查
    private readonly Dictionary<string, DateTime> _chargeSince = new(StringComparer.Ordinal);   // 充电作业 → 开始充的时刻（换桩要看充了多久；重启后从头计）
    private long _parkSeq;
    // 自动作业（充电 / 离桩 / 让位 / 换层）编号里的时间：用真实秒数，不用拍号——拍号和流水号重启都从头编，会与没做完或已完成的旧作业撞号
    private long JobStamp => new DateTimeOffset(DateTime.SpecifyKind(_nowUtc(), DateTimeKind.Utc)).ToUnixTimeSeconds();
    private int _retryAtTick = int.MaxValue;                                  // 有单没派出时，下次兜底重算的拍
    private readonly Dictionary<(int RmsId, string Why), int?> _yielded = new();   // 空闲车为这个原因让过位：null = 让过了，不重复让；有值 = 当时没让成，场上变了再试
    private readonly Dictionary<int, int> _yieldAlarmedAt = new();            // 车号 → 已报过"无法自动让位"的停车格
    private bool _recovered;            // yzc: 【章节12-Shk-策略模块】重启对账完成前暂停新派车（§3.6 重启对账 / ST-23）
    private readonly HashSet<int> _orphans = new();                                            // yzc: 【章节12-Shk-策略模块】孤儿请求车：冻结新派车，人工处置
    private readonly Dictionary<string, int> _newSince = new(StringComparer.Ordinal);           // yzc: 【章节12-Shk-策略模块】作业进入 New 的拍（准入等待告警）
    // yzc: 【章节12-Shk-策略模块】准入等待告警去重（§3.2 AdmissionWaitExceeded）
    private readonly HashSet<string> _admissionAlarmed = new(StringComparer.Ordinal);

    private readonly PutBackGuard _putBack = new();   // 被堵死放回的单：哪些车先不派、要不要停派

    // shk：【TCP车辆链路补齐方案 L6】层均衡：策略 + 防抖记忆（内存）+ 作业号序号 + 下次评估时刻（评估周期 EvalPeriodSeconds，按壁钟 UTC，与快照取数时钟同源）
    private readonly ILayerRebalancePolicy _layer;
    private readonly LayerRebalanceMemory _layerMemory = new();
    private long _layerSeq;
    private DateTime _layerNextEvalUtc = DateTime.MinValue;

    public List<string> Alarms { get; } = new();
    /// <summary>每条告警同时交给宿主写日志（原来只留在内存里，日志里看不到任务为什么没派）</summary>
    public Action<string>? OnAlarm { get; init; }
    /// <summary>作业下发过的设备指令，新的在前。已取货的作业能不能自动接着做只认它：没接或查不到记录时一律等人工</summary>
    public Func<string, Task<IReadOnlyList<DeviceTask>>> TasksOfJob { get; init; } = _ => Task.FromResult<IReadOnlyList<DeviceTask>>([]);
    /// <summary>需要人到现场核对的事（车号、说明）：宿主写进报警记录</summary>
    public Func<int?, string, Task>? OnManualCheck { get; init; }
    /// <summary>人工确认启用的软单向（起点格 → 终点格，要在同一路段里），配置 Kernel:Evasion:OneWay</summary>
    public IReadOnlyList<(int From, int To)> OneWay { get; init; } = [];
    /// <summary>全局格号 → 格码（报警文字用）</summary>
    public Func<int, string?> CodeOf { get; init; } = c => $"Cell{c}";
    /// <summary>接了站台检测：车进出站台口要按检测结果放行（SetStations）</summary>
    public bool CheckStations { get; init; }
    // yzc: 【章节12-Shk-策略模块】孤儿车 / 重启对账状态（ST-23）
    // shk：对外返回副本（原来直接返回内部 HashSet，调用方遍历时执行器线程在改，会抛"集合已修改"）【迁移方案§5-C-3】
    public IReadOnlySet<int> OrphanVehicles { get { lock (_diagLock) return new HashSet<int>(_orphans); } }
    public bool Recovered => _recovered;
    public List<RoundReport> Reports { get; } = new();

    public DispatchCoordinator(string siteId, StrategyConfig cfg, SiteMap map, IReadOnlyDictionary<string, IVehicleAdapter> models,
        IJobStore store, IMoveGateway gateway, StrategySnapshotBuilder builder, IDispatchPolicy dispatch, IChargingPolicy charging, Func<DateTime> nowUtc,
        ILayerRebalancePolicy? layerRebalance = null,
        IReadOnlyDictionary<int, int>? chargeCounts = null)   // chargeCounts：启动时从作业表统计的充电次数；shk：【TCP车辆链路补齐方案 L6】可选层均衡策略（默认 DefaultLayerRebalancePolicy），放在末尾不影响现有构造调用
    {
        _siteId = siteId; _cfg = cfg.Validate(); _map = map; _models = models; _store = store; _gateway = gateway;
        _builder = builder; _dispatch = dispatch; _charging = charging; _nowUtc = nowUtc;
        _reach = new StaticReachTable(map, _cfg.Charging.EffectivePower, _cfg.Layer.AllowChangeLayer);
        _chargeCounts = chargeCounts?.ToDictionary(x => x.Key, x => x.Value) ?? new Dictionary<int, int>();
        _laneOrder = new LaneOrder(map, _cfg.Layer.FreeParkingCells?.Values.SelectMany(x => x));
        foreach (var lane in map.Lanes ?? Array.Empty<Lane>()) foreach (int c in lane.Cells) _laneOf[c] = lane.Cells;
        _layer = layerRebalance ?? new DefaultLayerRebalancePolicy(_cfg, map);   // shk：【TCP车辆链路补齐方案 L6】层均衡策略随执行器创建
    }

    /// <summary>yzc: 触发置脏（作业到达、车转 Idle、认领释放、桩/口状态变化），合并为每 DispatchEveryTicks 至多一轮。</summary>
    public void MarkDirty() { lock (_diagLock) _dirty = true; }   // shk：置脏走轻量诊断状态锁，不阻塞外部查询或等待异步执行器【迁移方案§5-C-3】

    /// <summary>
    /// shk：暂停派新作业（旧"一键禁用"在 Active 下转到这里，用户 2026-12-09 确认）：暂停期间不跑派车轮（不认领新作业、不建议充电），
    /// shk：对账、处理堵车、在途作业的取放确认照常；人工命令同时落库（site_runtime.paused），重启后保持【迁移方案§2.3.12 E-4】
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
        await _statsTask.ConfigureAwait(false);
        await LockedAsync(() => Task.FromResult(true)).ConfigureAwait(false);   // 排在前面的人工命令已做完
    }

    private async Task<T> LockedAsync<T>(Func<Task<T>> body)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await body().ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    // ==================== shk：执行器串行化（迁移方案 §5-C-3） ====================
    // shk：执行器内部全是普通 Dictionary / HashSet / List（请求表、孤儿、准入计时、报告、告警），异步化后用 SemaphoreSlim 串行化公开异步入口；
    // shk：轻量只读快照（AlarmsSnapshot / ReportsSnapshot / OrphanVehicles / DispatchPaused / MarkDirty / ClearOrphan）走 _diagLock，不跨 await 持锁。
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly object _diagLock = new();

    /// <summary>shk：诊断列表（Reports / Alarms）最多保留条数，超出丢最旧的，防止长期运行内存无界增长【迁移方案§5-C-14】</summary>
    public int DiagnosticsKeep { get; init; } = 10000;
    private const int ReportsKeep = 200;   // 派车报告每份可能带几百上千条没派的单，只留最近的

    /// <summary>shk：告警列表的线程安全副本（宿主 / 界面读这个，不要直接遍历 Alarms）【迁移方案§5-C-3】</summary>
    public IReadOnlyList<string> AlarmsSnapshot() { lock (_diagLock) return Alarms.ToList(); }

    /// <summary>shk：派车轮报告的线程安全副本【迁移方案§5-C-3】</summary>
    public IReadOnlyList<RoundReport> ReportsSnapshot() { lock (_diagLock) return Reports.ToList(); }

    private void AddAlarm(string msg) { lock (_diagLock) Alarms.Add(msg); OnAlarm?.Invoke(msg); }

    private void AddReport(RoundReport report) { lock (_diagLock) Reports.Add(report); }

    private bool IsDirty { get { lock (_diagLock) return _dirty; } set { lock (_diagLock) _dirty = value; } }

    /// <summary>shk：裁剪诊断列表到 DiagnosticsKeep 条（每个公开入口收尾时调用）【迁移方案§5-C-14】</summary>
    private void TrimDiagnostics()
    {
        lock (_diagLock)
        {
            if (Alarms.Count > DiagnosticsKeep) Alarms.RemoveRange(0, Alarms.Count - DiagnosticsKeep);
            if (Reports.Count > ReportsKeep) Reports.RemoveRange(0, Reports.Count - ReportsKeep);
        }
    }

    /// <summary>shk：每拍入口（串行化包装，逻辑见 TickCoreAsync）【迁移方案§5-C-3】；只负责开启派车轮，不等它算完（要等用 CurrentRound）</summary>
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

    /// <summary>shk：重启对账入口（串行化包装，逻辑见 RecoverCoreAsync）【迁移方案§5-C-3】</summary>
    public async Task<IReadOnlyList<string>> RecoverAsync(int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await RecoverCoreAsync(now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>shk：业务确认取货入口（控制器线程调用，串行化包装）【迁移方案§5-C-3】</summary>
    public async Task<SubmitOutcome> ConfirmPickupAsync(string jobId, int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await ConfirmPickupCoreAsync(jobId, now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>shk：业务确认放货入口（控制器线程调用，串行化包装）【迁移方案§5-C-3】</summary>
    public async Task ConfirmDropoffAsync(string jobId, int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { await ConfirmDropoffCoreAsync(jobId, now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>shk：业务确认开始充电入口（控制器线程调用，串行化包装）【迁移方案§5-C-3】</summary>
    public async Task ConfirmChargingStartedAsync(string jobId, int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { await ConfirmChargingStartedCoreAsync(jobId, now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>
    /// shk：业务取消 / 改车入口（业务桥接、人工命令调用，串行化包装）：reassign = false 取消（旧 900 / 删行），true 改车（旧 600，回池重新选车）。
    /// shk：作用逻辑：未认领 → 直接作废（改车无事可做）；已认领未取货（段 1，含排队 / 待人工 / 关闭中）→ 撤销本段请求 + 关闭认领，
    /// shk：认领 Closed 后取消的作废、改车的回池（Closed 可能要等停稳证据，期间返回 Closing，调用方可重复调用，幂等）；
    /// 已取货载货中（段 2）→ 只拒绝，作业照常送货（用户 2026-12-22 定）；业务行已经写成取消 / 改车的，由业务桥接转人工
    /// </summary>
    public async Task<CancelJobResult> CancelJobAsync(string jobId, int now, bool reassign, string reason)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try
        {
            // 充电作业：电量低于低电量线时取消，车会停在半路。已经转人工的除外（车本来就停着，要能清掉）
            if (_store.Get(jobId) is { Kind: IntentKind.Charging, ClaimedBy: int rms, Status: not JobStatus.ManualRequired } j && JobRules.IsActive(j.Status) && LowSoc(rms) is { } low)
                return new CancelJobResult(CancelJobState.Rejected, $"{low}，不能取消充电");
            return await CancelJobCoreAsync(jobId, now, reassign, reason).ConfigureAwait(false);
        }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>
    /// 停用充电位：先停用（disable，经内核落库），再取消正在去该桩的充电作业，车停稳后由充电评估重新选桩。整个过程在执行器信号量内，不会和选桩交错。
    /// 已到桩 / 充电中的车不动。途中有电量低于关机保护线或未知的车时不停用（Result 为 null、LowSoc 返回这些车）：取消后策略不再派它，会停在半路
    /// </summary>
    public async Task<(ManualResult? Result, IReadOnlyList<int> LowSoc, IReadOnlyList<int> Redirected)> DisableChargerAsync(
        ChargerConfig charger, Func<Task<ManualResult>> disable, int now, string reason)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try
        {
            var ks = await _builder.CaptureAsync().ConfigureAwait(false);
            var arrived = ks.Vehicles.Where(v => v.LastConfirmed.CellIdx == charger.CellIdx).Select(v => v.RmsId).ToHashSet();
            var heading = _store.All().Where(j => j.Kind == IntentKind.Charging && j.ChargerCode == charger.Code && JobRules.IsActive(j.Status)
                && j.Status != JobStatus.InService && j.ClaimedBy is int r && !arrived.Contains(r)).ToList();
            var low = heading.Select(j => j.ClaimedBy!.Value).Where(r => !(_builder.SocOf(r) >= _cfg.Charging.ShutdownSoc)).ToList();
            if (low.Count > 0) return (null, low, []);
            var result = await disable().ConfigureAwait(false);
            if (!result.Accepted) return (result, [], []);
            foreach (var j in heading) await CancelJobCoreAsync(j.JobId, now, false, reason).ConfigureAwait(false);
            return (result, [], heading.Select(j => j.ClaimedBy!.Value).ToList());
        }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    // 人工结束充电的车：不再闲时充电，电量低于低电量线（或人工再派）才去充；只在内存，重启后恢复自动
    private readonly HashSet<int> _noIdleCharge = new();

    /// <summary>人工去充电：系统按自动充电同一规则选桩，充到 100%，中途不接任务</summary>
    public Task<(bool Done, string Message)> GoChargeAsync(int rms) => LockedAsync(async () =>
    {
        var c = _cfg.Charging;
        if (!c.Enabled) return (false, "充电功能没有启用（Kernel:Charging:Enabled）");
        var snap = await BuildAsync().ConfigureAwait(false);
        if (!_recovered || snap.RunState != SiteRunState.Running) return (false, "调度内核还没恢复运行，请稍后再试");
        if (snap.Vehicles.FirstOrDefault(x => x.RmsId == rms) is not { } v) return (false, $"车 {rms} 未在内核登记");
        if (_store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status)) is { } busy)
            return (false, busy.Kind == IntentKind.Charging
                ? $"车 {rms} 已经{(busy.Status == JobStatus.InService ? "在充电" : "在去充电的路上")}（充电位 {busy.ChargerCode}）"
                : $"车 {rms} 有作业 {busy.JobId}（{busy.Status}），做完或取消后再去充电");
        if (!DispatchEligibility.IsCandidate(v)) return (false, $"车 {rms} 不是空闲状态（{v.State}{(v.Blocks == VehicleBlock.None ? "" : "，" + v.Blocks)}），不能去充电");
        var energy = EnergyEstimator.Of(v, snap, c);
        if (energy.Wh is not double avail || energy.SocPercent is not double soc) return (false, $"车 {rms} 电量未知，不能去充电");
        if (soc >= 100) return (false, $"车 {rms} 电量已经是 100%");
        var pick = ChargerReach.Options(snap, PlannerFor(snap), v, c, new LayerCapacity(snap, _cfg.Layer), _cfg.Layer.AllowChangeLayer)
            .FirstOrDefault(o => o.Charger.OccupiedByRmsId == rms || (o.Charger.OccupiedByRmsId is null ? 0 : 1) + o.Charger.QueueLength < 1 + c.MaxQueueLength);
        if (pick is null) return (false, "没有空闲又能到的充电位");
        if (avail < pick.EtoWh) return (false, $"车 {rms} 电量 {soc:F0}% 不够开到充电位 {pick.Charger.Code}，请到现场处理");
        var submits = new List<(string, int, SubmitStatus Status, string Reason)>();
        var notes = new List<string>();
        await StartChargingAsync(snap, rms, pick.Charger.Code, urgent: true, full: true, submits, notes).ConfigureAwait(false);
        AddReport(new RoundReport(snap.NowTick, null, null, Array.Empty<ChargingAdvice>(), submits, notes));
        if (!_store.All().Any(j => j.ClaimedBy == rms && j.Kind == IntentKind.Charging && JobRules.IsActive(j.Status)))
            return (false, submits.Count > 0 ? submits[0].Reason : string.Join("；", notes));
        return (true, submits.Count == 0 ? $"车 {rms} 已在充电位 {pick.Charger.Code} 上，开始充电"
            : $"车 {rms} 去充电位 {pick.Charger.Code} 充电，充到 100% 或人工结束{(submits[0].Status == SubmitStatus.Queued ? "；路线正在排队，条件满足后自动出发" : "")}");
    });

    /// <summary>电量低于低电量线（或电量未知）时返回说明，够用返回 null</summary>
    private string? LowSoc(int rms) => _builder.SocOf(rms) is var soc && soc >= _cfg.Charging.ChargeThreshold ? null
        : $"车 {rms} 电量 {(soc is double v ? $"{v:F0}%" : "未知")}，低于低电量线 {_cfg.Charging.ChargeThreshold:F0}%";

    /// <summary>人工结束充电：在桩上的离桩到停车点，还在路上的取消。之后不再闲时充电，见 _noIdleCharge</summary>
    public Task<(bool Done, string Message)> EndChargeAsync(int rms, int now) => LockedAsync(async () =>
    {
        if (_store.All().FirstOrDefault(j => j.ClaimedBy == rms && j.Kind == IntentKind.Charging && JobRules.IsActive(j.Status)) is not { } job)
            return (false, $"车 {rms} 没有在充电，也没有去充电");
        double low = _cfg.Charging.ChargeThreshold;
        if (LowSoc(rms) is { } lowSoc) return (false, $"{lowSoc}，结束后马上又会去充，请充到 {low:F0}% 以上再结束");
        const string why = "人工结束充电";
        var snap = await BuildAsync().ConfigureAwait(false);
        string? failed;
        if (job.Status == JobStatus.InService)
            failed = await LeaveChargerAsync(snap, rms, why, why, [], []).ConfigureAwait(false);
        else if (snap.Chargers.Any(ch => ch.Code == job.ChargerCode && ch.CellIdx == snap.Vehicles.FirstOrDefault(v => v.RmsId == rms)?.Pose.CellIdx))
            failed = $"车 {rms} 刚到充电位，正在开始充电，请稍后再结束";   // 这时只取消作业，车会留在桩上又自动充起来
        else
            failed = await CancelJobCoreAsync(job.JobId, now, false, why).ConfigureAwait(false) is { State: CancelJobState.Rejected } r ? r.Reason : null;
        if (failed is not null) return (false, failed);
        _noIdleCharge.Add(rms);
        IsDirty = true;
        return (true, $"车 {rms} 已结束充电；电量低于 {low:F0}% 才会再自动去充");
    });

    // shk：取消中的作业（作业号 → 原因）：关闭认领完成回池后再作废；只在内存，重启丢失由调用方（桥接每轮复核业务行）再次取消兜底【迁移方案§2.3.12 E-3】
    private readonly Dictionary<string, string> _cancelPending = new(StringComparer.Ordinal);

    /// <summary>shk：CancelJob 的实现（已在执行器信号量内）【迁移方案§2.3.12 E-3】</summary>
    private async Task<CancelJobResult> CancelJobCoreAsync(string jobId, int now, bool reassign, string reason)
    {
        if (_stop.IsCancellationRequested) return new CancelJobResult(CancelJobState.Rejected, "调度内核正在停止");
        var j = _store.Get(jobId);
        if (j is null) return new CancelJobResult(CancelJobState.Rejected, "作业不存在");
        string what = reassign ? "改车" : "取消";
        switch (j.Status)
        {
            case JobStatus.Completed:
                return new CancelJobResult(CancelJobState.Rejected, "作业已完成");
            case JobStatus.Cancelled:
                return new CancelJobResult(CancelJobState.Cancelled, "作业已作废");
            case JobStatus.New:
                if (reassign) return new CancelJobResult(CancelJobState.Cancelled, "作业未认领，无需改车");
                _cancelPending.Remove(jobId);
                if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.New, JobStatus.Cancelled, now).ConfigureAwait(false))
                    return new CancelJobResult(CancelJobState.Closing, "作业状态刚变化，下一拍重试");
                IsDirty = true;
                AddAlarm($"[{now}] {jobId} 业务{what}：未认领，已作废（{reason}）");
                return new CancelJobResult(CancelJobState.Cancelled, "未认领，已作废");
        }
        // 已与车解绑的待人工作业（货不在车上）：没有车、没有路线要收，业务取消即作废
        if (j.Status == JobStatus.ManualRequired && j.ClaimedBy is null && !reassign)
        {
            if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.ManualRequired, JobStatus.Cancelled, now).ConfigureAwait(false))
                return new CancelJobResult(CancelJobState.Closing, "作业状态刚变化，下一拍重试");
            AddAlarm($"[{now}] {jobId} 业务取消：作业已与车解绑，已作废（{reason}）");
            return new CancelJobResult(CancelJobState.Cancelled, "已与车解绑，已作废");
        }
        // 载货中（已取货 / 段 2）不能放弃：只拒绝，不改作业状态
        if (j.Status == JobStatus.PickedUp || (j.Kind == IntentKind.Transport && j.Segment == 2))
            return new CancelJobResult(CancelJobState.Rejected, j.Status == JobStatus.ManualRequired ? $"货在车上，不能{what}，请先核对货物、确认解绑" : $"货在车上，不能{what}，作业继续送货");
        // 取货指令已经下发：货可能已在车上，不能撤销认领
        if (j.ClaimedBy is not null && await PickupSentAsync(j).ConfigureAwait(false))
            return new CancelJobResult(CancelJobState.Rejected, j.Status == JobStatus.ManualRequired ? "取货结果要人工核对，请先确认解绑再" + what : "正在取货，取完货再处理" + what);
        if (reassign) _cancelPending.Remove(jobId); else _cancelPending[jobId] = reason;
        if (j.Status != JobStatus.Closing && j.RequestId is not null) await _gateway.CancelRequestAsync(j.RequestId).ConfigureAwait(false);
        bool released = await CloseAndReleaseAsync(jobId, j.ClaimVersion, now, $"业务{what}：{reason}").ConfigureAwait(false);
        if (released) IsDirty = true;   // 还在收尾时没有新车 / 新单可派，不触发派车轮（桥接会反复重试取消，原来每次都触发整轮）
        if (!released) return new CancelJobResult(CancelJobState.Closing, "正在撤销请求、关闭认领");
        // shk：CloseAndRelease 回池时已按取消名单作废
        return _store.Get(jobId)?.Status == JobStatus.Cancelled
            ? new CancelJobResult(CancelJobState.Cancelled, "已撤销并作废")
            : new CancelJobResult(CancelJobState.Cancelled, reassign ? "已关闭认领回池，重新选车" : "已关闭认领");
    }

    /// <summary>shk：回池之后：若该作业在取消中，把 New 作废（改车的不在名单里，留在池中重新选车）；返回是否作废【迁移方案§2.3.12 E-3】</summary>
    private async Task<bool> FinishPendingCancelAsync(string jobId, int now)
    {
        if (!_cancelPending.Remove(jobId, out var why)) return false;
        var j = _store.Get(jobId);
        if (j is null || j.Status != JobStatus.New) return j?.Status == JobStatus.Cancelled;
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.New, JobStatus.Cancelled, now).ConfigureAwait(false)) return false;
        AddAlarm($"[{now}] {jobId} 业务取消：已撤销请求、关闭认领并作废（{why}）");
        return true;
    }

    /// <summary>yzc: 可派作业（New 且前置满足，带版本）+ 内核空闲车集合的签名，二者任一变化就该重新派车</summary>
    // yzc: 【章节12-Shk-策略模块】E-12：空闲车集合取自传入的同一份内核快照，口径 = DispatchEligibility.IsIdle
    private string WorkSignature(SiteSnapshot ks)
    {
        var jobs = _store.All().Where(j => j.Status == JobStatus.New && j.PreconditionsMet && !_gated.Contains(j.JobId)).Select(j => $"{j.JobId}:{j.Version}{(_putBack.Barred(j.JobId) is { } cars ? "!" + string.Join("+", cars) : "")}");
        // 空闲车带上"是否低于低电量线"，闲充可让出的车单列：电量跨线后可派车集合变了，要重新派车
        var idle = StrategySnapshotBuilder.IdleVehicleIds(ks).Select(r => _cfg.Charging.Enabled && _builder.SocOf(r) < _cfg.Charging.ChargeThreshold ? $"{r}L" : $"{r}");
        // 起终点被占而挂起的单：占位车变了（开走 / 换了一辆 / 解除隔离）就重新算
        var quarantined = ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell).Select(l => l.Resource.CellIdx).ToHashSet();
        string Held(int cell) => string.Join("+", StrategySnapshotBuilder.HoldersOf(ks, cell)) + (quarantined.Contains(cell) ? "Q" : "");
        var waiting = WaitingJobs().Where(w => w.Skip.Blockers is not null).Select(w => $"{w.Job.JobId}@{Held(w.Job.Pickup.CellIdx)}/{Held(w.Job.Dropoff.CellIdx)}");
        // 设了上限的层：车数变了（有车离开）就重新算，等名额的单不用等兜底间隔
        var onLayer = (_cfg.Layer.MaxVehicles?.Keys ?? Enumerable.Empty<int>()).OrderBy(l => l).Select(l => ks.Vehicles.Count(v => v.LastConfirmed.Layer == l));
        return string.Join(",", _lead.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}:{x.Value.Priority}:{x.Value.Order.Ticks}")) + "|" + string.Join(",", onLayer) + "|" + string.Join(",", jobs) + "|" + string.Join(",", waiting) + "|" + string.Join(",", idle) + "|" + string.Join(",", InterruptibleCharging().Concat(InterruptibleMoves()).Select(j => j.ClaimedBy));
    }

    /// <summary>shk 2026-12-18：该层是否配了自由避让点（人工按层移车用，与层均衡同一配置）</summary>
    public bool LayerParkingConfigured(int layer) => LayerParking.Configured(_cfg.Layer, layer);

    /// <summary>shk 2026-12-18：人工按层移车选停车格：取一次策略快照，按层均衡同一规则（LayerParking.Pick）选；没有可用格返回 null</summary>
    public async Task<PoseGoal?> LayerParkingGoalAsync(int layer) =>
        LayerParking.Pick(await _builder.BuildAsync().ConfigureAwait(false), _map, _cfg.Layer, layer);

    // shk：传入策略配置，试算才按 AllowChangeLayer 做跨层估算（本层 → 梯口 + 乘梯 + 目标层梯口 → 终点）【TCP车辆链路补齐方案 L5】
    public ITrialPlanner PlannerFor(StrategySnapshot snap, CancellationToken stop = default) => new SnapshotTrialPlanner(_map, _models, snap, _cfg.Charging.EffectivePower, _cfg, _reach, stop);

    /// <summary>yzc: 每拍调用（宿主在 kernel.PumpAsync() 之后）：先对账/收尾，再按节拍开派车轮（后台算）；上一轮还在算时只做对账 / 收尾。</summary>
    private async Task TickCoreAsync(int nowTick)
    {
        // yzc: 【章节12-Shk-策略模块】先重启对账（ST-23）→ 常规对账 → 准入等待告警（每拍检查，§3.2）
        if (!_recovered) await RecoverCoreAsync(nowTick).ConfigureAwait(false);
        await ReconcileAsync(nowTick).ConfigureAwait(false);
        AlarmAdmissionWait(nowTick);
        await FinishIdleMovesAsync(nowTick).ConfigureAwait(false);   // 移位到位收尾：暂停派车时也要做，否则车一直被到位的作业占着
        // yzc: 评审修正：全仓没有调用方 MarkDirty，作业到达 / 车转空闲都不触发派车轮（本轮结果完整清脏后，新作业要等下一次释放才派）。
        // yzc: 这里自己比对“可派作业集合 + 空闲车集合”的签名，变化即置脏（仍受 DispatchEveryTicks 节拍合并）
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        TrackIdle(ks);
        await ReleaseIdleVehiclesAsync(ks, nowTick).ConfigureAwait(false);
        await ReleaseJamsAsync(ks, nowTick).ConfigureAwait(false);
        await SendTrafficPlanAsync(ks).ConfigureAwait(false);
        await RefreshWaitsAsync(ks, nowTick).ConfigureAwait(false);
        string sig = WorkSignature(ks);   // yzc: 【章节12-Shk-策略模块】对账之后取一次数（对账可能已改变内核状态）
        if (sig != _lastWorkSig) { _lastWorkSig = sig; IsDirty = true; }
        if (nowTick >= _retryAtTick) IsDirty = true;   // 有单还没派出：到兜底间隔再算一轮，平时只在车 / 任务 / 占位有变化时才算
        bool paused;
        lock (_diagLock) paused = _paused;
        if (paused) return;   // shk：暂停派新作业：不跑派车轮（脏标记保留，恢复后立即补一轮）【迁移方案§2.3.12 E-4】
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
        await SendTrafficPlanAsync(ks).ConfigureAwait(false);   // 刚派出的单也要算进去
        await ChargingRoundAsync().ConfigureAwait(false);   // 充电独立周期，放在派车轮之后：真实作业先挑车
        await YieldIdleBlockersAsync(ks, nowTick, round).ConfigureAwait(false);
        StartEvasionStats();
        await RebalanceLayersAsync(nowTick, round is not null).ConfigureAwait(false);   // shk：【TCP车辆链路补齐方案 L6】层均衡放在派车轮之后：真实作业先挑车，层均衡只用本拍之后仍然空闲的车
    }

    /// <summary>开一轮（执行器锁内）：取快照后交后台计算，立即返回；场地非运行时不开，返回 false</summary>
    private async Task<bool> BeginRoundAsync(int nowTick)
    {
        _lastRoundTick = nowTick;
        // 先清脏再取快照：取快照之后的变化都会重新置脏，本轮提交完再算一轮
        IsDirty = false;
        StrategySnapshot snap;
        try { snap = await BuildAsync().ConfigureAwait(false); }
        catch { IsDirty = true; throw; }
        if (snap.RunState != SiteRunState.Running)
        {
            IsDirty = true;
            AddReport(new RoundReport(snap.NowTick, null, null, Array.Empty<ChargingAdvice>(), Array.Empty<(string, int, SubmitStatus, string)>(), new[] { $"场地 {snap.RunState}，暂停派车" }));
            return false;
        }
        // 充电不在派车轮里算（见 ChargingRoundAsync）；闲充且达到工作电量的车按空闲车参与选车，选中后提交前先结束充电
        snap = ForDispatch(snap);
        _retryAtTick = int.MaxValue;
        _roundRunning = true;
        Volatile.Write(ref _round, Task.Run(() => RunRoundAsync(snap)));
        return true;
    }

    /// <summary>后台跑一轮：计算不持锁，提交逐单持锁；停机时结果作废</summary>
    private async Task RunRoundAsync(StrategySnapshot snap)
    {
        try { await RunRoundCoreAsync(snap).ConfigureAwait(false); }
        catch (Exception)
        {
            await LockedAsync(() =>
            {
                _roundRunning = _postponed = false;
                _retryAtTick = _tick + _cfg.Dispatch.RetryIncompleteTicks;
                return Task.FromResult(true);
            }).ConfigureAwait(false);
            if (!_stop.IsCancellationRequested) throw;   // 停机中断计算是正常退出
        }
    }

    private async Task RunRoundCoreAsync(StrategySnapshot snap)
    {
        var notes = new List<string>();
        var submits = new List<(string, int, SubmitStatus, string)>();
        // ---------- 普通作业 ----------
        var planner = PlannerFor(snap, _stop.Token);
        var result = _dispatch.Assign(snap, planner, snap.Budget);
        if (result.RejectedReason is not null) notes.Add("派车整轮拒绝：" + result.RejectedReason);
        var (rejected, aborted) = await ProcessAsync(snap, result, submits, notes).ConfigureAwait(false);

        // ---------- 失败重排 / 过半重跑（每轮最多 1 次，只对确定拒绝且已条件释放的对）----------
        AssignmentResult? repair = null;
        if (!aborted && rejected.Count > 0)
        {
            var fresh = ForDispatch(await LockedAsync(BuildAsync).ConfigureAwait(false));
            bool overHalf = rejected.Count * 2 > result.Assignments.Count;
            // yzc: 评审修正：刚被内核确定拒绝的车本轮不再参与重排。内核拒绝无副作用，车的代次 / 快照都不变，
            // yzc: 试算与匹配是纯函数，不排除就会原样再选出同一对、再被拒一次，“在残余未用车上补配”实际没发生
            var rejRms = result.Assignments.Where(a => rejected.Contains(a.JobId)).Select(a => a.RmsId).ToHashSet();
            fresh = fresh with { Vehicles = fresh.Vehicles.Select(v => rejRms.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.Frozen } : v).ToList() };
            // yzc: 过半 → 重取快照重派残余集合；否则只对被拒作业在残余未用车上补配一次。已 Accepted/Queued/未知的车不动（它们已有认领）
            var scoped = overHalf ? fresh : fresh with { Jobs = fresh.Jobs.Where(j => rejected.Contains(j.JobId)).ToList() };
            repair = _dispatch.Assign(scoped, PlannerFor(scoped, _stop.Token), scoped.Budget);
            await ProcessAsync(scoped, repair, submits, notes).ConfigureAwait(false);
            notes.Add(overHalf ? $"过半拒绝（{rejected.Count}/{result.Assignments.Count}），整组重派残余一次" : $"失败单车重排 {rejected.Count} 单");
        }
        await LockedAsync(() => FinishRoundAsync(snap, result, repair, submits, notes)).ConfigureAwait(false);
    }

    /// <summary>一轮提交完的收尾（执行器锁内）：准入等待记录、兜底重算时刻、报告，然后接着做充电 / 让位 / 层均衡</summary>
    private async Task<bool> FinishRoundAsync(StrategySnapshot snap, AssignmentResult result, AssignmentResult? repair, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        // yzc: 【章节12-Shk-策略模块】记录 New 起始拍与最近跳过原因，供 AdmissionWaitExceeded 告警
        CheckAdmissionWait(snap, result);

        // 没派出的单不再立即重算整轮（同样的输入只会得到同样的结果）：没算完的短间隔重试，确定派不出的等变化 + 长间隔兜底；没有空闲车时只等变化
        var left = _store.All().Where(j => j.Status == JobStatus.New && j.Kind == IntentKind.Transport && j.PreconditionsMet && !_gated.Contains(j.JobId)).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        bool unsubmitted = result.Assignments.Any(x => left.Contains(x.JobId));
        _retryAtTick = left.Count == 0 || (result.Scope.CandidateRmsIds.Count <= result.Assignments.Count && !unsubmitted) ? int.MaxValue
            : ks.NowTick + (result.IsComplete && !unsubmitted ? _cfg.Dispatch.RetryWaitingTicks : _cfg.Dispatch.RetryIncompleteTicks);
        AddReport(new RoundReport(snap.NowTick, result, repair, Array.Empty<ChargingAdvice>(), submits, notes));
        _roundRunning = false;
        if (!_stop.IsCancellationRequested && !DispatchPaused) await AfterRoundAsync(ks, ks.NowTick, snap).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// yzc: §3.6 逐个处理建议：① 核验依据 → 作业库条件认领 ② 经授权入口提交 ③ 按结果确认/释放。
    ///      返回确定性拒绝且已条件释放的作业；Build/Config 变化则整轮作废（aborted）。
    /// 计算期间车 / 作业可能已变，每单单独持锁、按当前状态复核后再认领；两单之间放开锁，让取放货确认插进来。停机或暂停派车后其余不再提交。
    /// </summary>
    private async Task<(HashSet<string> Rejected, bool Aborted)> ProcessAsync(StrategySnapshot snap, AssignmentResult result, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var chosen = result.Assignments.Select(a => a.RmsId).ToHashSet();
        // 停在别的单取货通道里的车先走，后面的车才进得去
        var at = snap.Vehicles.ToDictionary(v => v.RmsId, v => v.Pose.CellIdx);
        var pickLanes = result.Assignments.ToDictionary(a => a.JobId, a => snap.Jobs.First(j => j.JobId == a.JobId).Pickup.CellIdx is var c ? LaneCells(c).ToHashSet() : []);
        foreach (var a in result.Assignments.OrderBy(a => pickLanes.Any(l => l.Key != a.JobId && l.Value.Contains(at[a.RmsId])) ? 0 : 1).ToList())
            if (!await LockedAsync(() => CommitAsync(a, chosen, rejected, submits, notes)).ConfigureAwait(false)) return (rejected, true);
        return (rejected, false);
    }

    /// <summary>复核并提交一单（执行器锁内）；返回 false 表示其余各单都不再提交</summary>
    private async Task<bool> CommitAsync(Assignment a, IReadOnlySet<int> chosen, HashSet<string> rejected, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        if (_stop.IsCancellationRequested || DispatchPaused)
        {
            notes.Add($"{(_stop.IsCancellationRequested ? "正在停止" : "已暂停派车")}，{a.JobId} 起未提交");
            IsDirty = true;   // 恢复派车后重新算
            return false;
        }
        var cur = await BuildAsync().ConfigureAwait(false);
        if (cur.BuildId != a.Basis.BuildId || cur.ConfigVersion != a.Basis.ConfigVersion)
        {
            notes.Add($"Build/Config 改变，整轮作废（{a.JobId} 起未提交）");
            return false;
        }
        var v = cur.Vehicles.FirstOrDefault(x => x.RmsId == a.RmsId);
        // yzc: 局部依据：只校验本行涉及的车（其他车确认不使本行作废，ST-7）
        // 正在让位、离桩途中的车一直在动，代次总在变：按现在的位置提交
        if (v is null || v.Blocks != VehicleBlock.None || v.Generation != a.Basis.VehicleGeneration && !InterruptibleMoves().Any(j => j.ClaimedBy == a.RmsId))
        {
            notes.Add($"{a.JobId}→车{a.RmsId} 依据过期（本车有变化，或现在不能派），本行作废");
            IsDirty = true;
            return true;
        }
        if (_gated.Contains(a.JobId) || _store.Get(a.JobId) is not { Status: JobStatus.New } pending || pending.Version != a.Basis.JobVersion)
        {
            notes.Add($"{a.JobId}→车{a.RmsId} 作业已变化，本行作废");
            IsDirty = true;
            return true;
        }
        // 计算期间可能有人工换层或别的车先进了该层：提交前按现状再查一次名额
        var capacity = new LayerCapacity(cur, _cfg.Layer);
        if (capacity.FullLayer(a.RmsId, pending.Pickup.Layer, pending.Dropoff.Layer) is int full)
        {
            notes.Add($"{a.JobId}→车{a.RmsId} 未提交：{capacity.Text(full)}");
            IsDirty = true;
            return true;
        }
        if (!await YieldChargingAsync(a.RmsId, cur.NowTick, a.JobId, notes).ConfigureAwait(false)) return true;
        var claim = await _store.TryClaimAsync(a.JobId, a.Basis.JobVersion, a.RmsId, cur.NowTick).ConfigureAwait(false);
        if (!claim.Success)
        {
            notes.Add($"{a.JobId}→车{a.RmsId} 认领失败：{claim.Reason}");
            return true;
        }
        var job = _store.Get(a.JobId)!;
        if (_cfg.Dispatch.InOutRatio is { } ratio && cur.Jobs.FirstOrDefault(x => x.JobId == a.JobId) is { } done) _turns[job.Pickup.Layer] = _turns.GetValueOrDefault(job.Pickup.Layer).After(done.Flow, ratio);
        await ClearLaneAsync(job.JobId, job.Pickup.CellIdx, chosen, cur.NowTick).ConfigureAwait(false);
        var req = new MoveRequest(_siteId, claim.RequestId!, a.RmsId, a.JobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc,
            DispatchPurpose.JobEmpty, job.Abortable, claim.ClaimVersion, cur.BuildId, cur.ConfigVersion, v.Generation,
            new RemainingIntentSpec(job.Dropoff, MoveKind.DropOff, "段1取货后段2卸货"));
        var outcome = await SubmitAsync(req, cur.NowTick).ConfigureAwait(false);
        submits.Add((a.JobId, a.RmsId, outcome.Status, outcome.Reason));
        // yzc: 确定性拒绝：关闭整次认领，Closed 后条件释放回池（不刷新 OrderTimeUtc）；关闭未完成仍保留认领
        if (outcome.Status != SubmitStatus.Rejected) return true;
        AddAlarm($"[{cur.NowTick}] {a.JobId} 派给车{a.RmsId} 被内核拒绝，重新派车：{outcome.Reason}");
        if (await CloseAndReleaseAsync(job.JobId, claim.ClaimVersion, cur.NowTick, "提交被拒：" + outcome.Reason).ConfigureAwait(false)) rejected.Add(a.JobId);
        return true;
    }

    private async Task<SubmitOutcome> SubmitAsync(MoveRequest req, int now)
    {
        _requests[req.RequestId] = req;
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        var cv = req.ClaimVersion;
        var claimed = _store.Get(req.JobId!)!;
        var from = claimed.Status;
        if (o.BlockedBy is int ring) _putBack.AddRing(BarKey(claimed), req.RmsId, ring, await _builder.CaptureAsync().ConfigureAwait(false), LaneCells);
        switch (o.Status)
        {
            case SubmitStatus.Accepted:
                if (from is JobStatus.Claimed or JobStatus.Queued) await _store.TransitionAsync(req.JobId!, cv, from, JobStatus.Dispatched, now).ConfigureAwait(false);
                break;
            case SubmitStatus.Queued:
                if (from == JobStatus.Claimed) await _store.TransitionAsync(req.JobId!, cv, from, JobStatus.Queued, now, j => j.QueuedSinceTick = now).ConfigureAwait(false);
                break;
            case SubmitStatus.Unknown:
                // yzc: 结果未知：保留认领与执行占用，按 RequestId 对账，不重派
                await _store.TransitionAsync(req.JobId!, cv, from, from, now, j => j.UnknownSinceTick ??= now).ConfigureAwait(false);
                break;
        }
        return o;
    }

    private async Task<bool> CloseAndReleaseAsync(string jobId, long cv, int now, string reason)
    {
        var st = await _gateway.CloseClaimAsync(_siteId, jobId, cv).ConfigureAwait(false);
        var job = _store.Get(jobId);
        if (job is null) return false;
        if (st == ClaimCloseState.Closed)
        {
            // shk：回池后若是业务取消中的作业，接着作废（排队超时 / 请求终止等路径回池时同样生效）【迁移方案§2.3.12 E-3】
            if (await _store.ReleaseToPoolAsync(jobId, cv, now, reason).ConfigureAwait(false)) { await FinishPendingCancelAsync(jobId, now).ConfigureAwait(false); return true; }
            // yzc: 评审修正：载货作业（段2 / 已取货）不能回池；原来 Closed 后什么也不做，作业永远停在原状态、无告警
            if (job.Segment == 2 || job.Status == JobStatus.PickedUp) await ToManualAsync(job, now, reason + "；载货作业不能回池").ConfigureAwait(false);
            return false;
        }
        if (job.Status != JobStatus.Closing) await _store.TransitionAsync(jobId, cv, job.Status, JobStatus.Closing, now).ConfigureAwait(false);
        return false;
    }

    /// <summary>yzc: 转人工（保留认领与占用），同时清掉未知 / 失联计时，避免下一拍再次进入对账分支重复迁移、重复告警</summary>
    private async Task ToManualAsync(JobRecord j, int now, string why, bool alarm = true)
    {
        if (j.Status == JobStatus.ManualRequired) return;
        if (!await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, JobStatus.ManualRequired, now, x => { x.UnknownSinceTick = null; x.LostSinceTick = null; }).ConfigureAwait(false)) return;
        _holding.TryRemove(j.JobId, out _);
        AddAlarm($"[{now}] {j.JobId} {why}，转人工（保留认领与占用）");
        if (alarm) await ManualCheckAsync(j.ClaimedBy, $"作业 {j.JobId}（车 {j.ClaimedBy}）停在当前步骤，等人工处理：{why}").ConfigureAwait(false);
    }

    /// <summary>写报警记录；写不进去不影响调度</summary>
    private async Task ManualCheckAsync(int? rms, string message)
    {
        if (OnManualCheck is null) return;
        try { await OnManualCheck(rms, message).ConfigureAwait(false); }
        catch (Exception ex) { AddAlarm($"报警记录没写上（{message}）：{ex.GetBaseException().Message}"); }
    }

    /// <summary>本次认领是否已下发过取货指令（结果不论）：下发过的不能自动退回排队</summary>
    private async Task<bool> PickupSentAsync(JobRecord j) =>
        j is { Kind: IntentKind.Transport, Segment: 1 } && (await TasksOfJob(j.JobId).ConfigureAwait(false)).Any(t => t.IsServiceOf(DeviceTaskKind.PickUp, j.ClaimVersion));

    /// <summary>
    /// yzc: 请求在内核侧确定不会再推进（拒绝 / 撤销 / 结束未完成）：段1 与充电关闭认领回池；
    /// 段1 已下发取货指令的、段2（载货）不放车：载货段核对得上就自动接着送，其余转人工
    /// </summary>
    private async Task SettleDeadRequestAsync(JobRecord j, int now, string why)
    {
        if (j.Segment == 2 || j.Status == JobStatus.PickedUp) { await SettleLoadedAsync(j, now, why).ConfigureAwait(false); return; }
        if (await PickupSentAsync(j).ConfigureAwait(false)) { await ToManualAsync(j, now, why + "；取货指令已下发，结果要人核对").ConfigureAwait(false); return; }
        if (await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, why).ConfigureAwait(false)) AddAlarm($"[{now}] {j.JobId} {why}，已关闭认领并回池");
        IsDirty = true;
    }

    /// <summary>
    /// yzc: 对账（§3.6 结果表 / 有限等待）：排队的一直等到有路走，路被堵死由 ReleaseJamsAsync 放回；未知按 RequestId 查询，NotFound 同 ID 重发，
    ///      一直发到有回音，不转人工；Closing 继续关闭直到 Closed。
    ///      评审修正：已下发（Dispatched / PickedUp）的请求在内核侧结束未完成或查不到，连着两次都这样就收尾；
    ///      ManualRequired / InService 等状态不再进入未知分支；对账重发得到的确定拒绝按拒绝收尾，不再误报“未知超时”。
    /// yzc: 【章节12-Shk-策略模块】E-12 §12.5：请求状态"事件为主、快照为辅"（一拍一次批量查询，网关一次取数一次拉事件）：
    ///      · 事件确认的终态（Failed / Rejected / Cancelled）当拍收尾，结束原因写进作业记录（T6）；
    ///      · Closing（收尾中 / 取消中）= 仍在途，等停稳证据，不计丢失；它说明内核已接收该请求，未知 / 排队分支按已接收处理；
    ///      · 只有快照推断的 Ended / NotFound 再确认一次。
    /// 认领到提交都在一次持锁里做完，所以对账时还停在 Claimed 的，就是中途出错或状态没写进库的：按"结果未知"对账。
    /// </summary>
    private async Task ReconcileAsync(int now)
    {
        var active = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null).ToList();
        var states = await _gateway.QueryRequestsAsync(active.Where(j => j.Status != JobStatus.Closing).Select(j => j.RequestId!)).ConfigureAwait(false);
        foreach (var id in _requests.Keys.Except(active.Select(j => j.RequestId!)).ToList()) _requests.Remove(id);   // 作业不再用的请求不留，否则一直攒着
        string Why(string rid, RequestState st) => _gateway.DescribeRequest(rid) is { } d ? $"{st}：{d}" : st.ToString();
        foreach (var j in active)
        {
            var rid = j.RequestId!;
            if (_holding.ContainsKey(j.JobId) && j.Status == JobStatus.PickedUp) continue;   // 送货请求还没提交：在小黑屋等，见 RefreshWaitsAsync
            switch (j.Status)
            {
                case JobStatus.Closing:
                    if (await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false) == ClaimCloseState.Closed)
                    {
                        if (j.Segment == 2) await ToManualAsync(j, now, "载货作业关闭完成").ConfigureAwait(false);
                        // shk：回池后若是业务取消中的作业，接着作废（不再被重新派车）【迁移方案§2.3.12 E-3】
                        else { if (await _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, "关闭完成").ConfigureAwait(false)) await FinishPendingCancelAsync(j.JobId, now).ConfigureAwait(false); IsDirty = true; }
                    }
                    break;
                case JobStatus.Queued:
                {
                    var st = states[rid];
                    if (st is RequestState.Accepted or RequestState.Completed or RequestState.Closing)
                        await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Queued, JobStatus.Dispatched, now).ConfigureAwait(false);
                    else if (RequestProgressRules.IsConfirmedEnd(st) || st == RequestState.Ended)
                        await SettleDeadRequestAsync(j, now, $"排队请求在内核侧已终止（{Why(rid, st)}）").ConfigureAwait(false);
                    break;
                }
                case JobStatus.Claimed when j.UnknownSinceTick is null:
                    await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Claimed, JobStatus.Claimed, now, x => x.UnknownSinceTick = now).ConfigureAwait(false);
                    break;
                case JobStatus.Claimed or JobStatus.Dispatched or JobStatus.PickedUp when j.UnknownSinceTick is int since:
                {
                    var st = states[rid];
                    if (st is RequestState.Accepted or RequestState.Completed or RequestState.Closing)
                    {
                        var to = j.Status == JobStatus.Claimed ? JobStatus.Dispatched : j.Status;
                        await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, to, now, x => x.UnknownSinceTick = null).ConfigureAwait(false);
                    }
                    else if (st == RequestState.Queued)
                    {
                        // yzc: 只有未下发的段1 转 Queued；已取货的段2 保持 PickedUp（只清未知），不进排队超时撤销
                        if (j.Status == JobStatus.Claimed)
                            await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, JobStatus.Queued, now, x => { x.UnknownSinceTick = null; x.QueuedSinceTick = now; }).ConfigureAwait(false);
                        else await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Status, now, x => x.UnknownSinceTick = null).ConfigureAwait(false);
                    }
                    else if (RequestProgressRules.IsConfirmedEnd(st) || st == RequestState.Ended)
                        await SettleDeadRequestAsync(j, now, $"对账得到确定结果 {Why(rid, st)}").ConfigureAwait(false);
                    // 内核没收到：同号重发（幂等），直到有回音，多久都不转人工；重启后手里没有原请求的，按没提交收尾
                    else if (_requests.TryGetValue(rid, out var req)) await _gateway.SubmitAsync(req).ConfigureAwait(false);
                    else await SettleDeadRequestAsync(j, now, "认领后没有提交").ConfigureAwait(false);
                    break;
                }
                case JobStatus.Dispatched or JobStatus.PickedUp:
                {
                    var st = states[rid];
                    // yzc: 【章节12-Shk-策略模块】E-12：事件确认的终态当拍收尾（原因带路线终态与原因）
                    if (RequestProgressRules.IsConfirmedEnd(st))
                    {
                        await SettleDeadRequestAsync(j, now, $"已下发请求在内核侧已结束（{Why(rid, st)}）").ConfigureAwait(false);
                        break;
                    }
                    bool lost = st is RequestState.Ended or RequestState.NotFound;
                    if (!lost)
                    {
                        if (j.LostSinceTick is not null) await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Status, now, x => x.LostSinceTick = null).ConfigureAwait(false);
                        break;
                    }
                    if (j.LostSinceTick is not int lostSince)
                    {
                        await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Status, now, x => x.LostSinceTick = now).ConfigureAwait(false);
                        break;
                    }
                    // 连着两次都查不到就收尾：请求在内核里没有着落，不会自己再动
                    if (now > lostSince)
                        await SettleDeadRequestAsync(j, now, $"已下发请求在内核侧{(st == RequestState.Ended ? "已结束未完成" : $"状态 {st}")}").ConfigureAwait(false);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 送货途中请求没了（多半是重启、掉线后车被重新登记）：上一条指令有完成记录、车停在它的终点、托板在上位 → 换新认领版本接着送（不看有货开关）；
    /// 有一样对不上就转人工，之后不再自动恢复。车还没报空闲（离线、指令还在走）时先等
    /// </summary>
    private async Task SettleLoadedAsync(JobRecord j, int now, string why)
    {
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        var v = ks.Vehicles.FirstOrDefault(x => x.RmsId == j.ClaimedBy);
        if (v is null || v.State is VehicleState.Fault or VehicleState.Maintenance)
        {
            await ToManualAsync(j, now, $"{why}；车{j.ClaimedBy} 故障或停用").ConfigureAwait(false);
            return;
        }
        if (!v.IdleConfirmed || !DispatchEligibility.IsIdle(v, ks.RunState)) return;
        if (await ReadyToMoveLoadedAsync(j, v, now, why).ConfigureAwait(false) != true) return;
        // 车能动了就马上再提交，不隔时间；认领还没关掉、又被拒的，下一拍再来
        if (await RestartSegmentAsync(j, now).ConfigureAwait(false) is null && !_refused.ContainsKey(j.JobId)) AddAlarm($"[{now}] {j.JobId} {why}；指令记录、位置、托板都对得上，车{v.RmsId} 自动接着送货");
    }

    /// <summary>载货停着的车能不能下发下一条：上一条指令有完成记录、车停在它的终点、托板在上位（不看有货开关）。true = 能；false = 对不上，已转人工；null = 指令还在走，先等</summary>
    private async Task<bool?> ReadyToMoveLoadedAsync(JobRecord j, VehicleView v, int now, string why)
    {
        var last = (await TasksOfJob(j.JobId).ConfigureAwait(false)).FirstOrDefault(t => t.Kind != DeviceTaskKind.Wait);
        if (last is { Status: DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted }) return null;
        string? bad = last is not { Status: DeviceTaskStatus.Completed } ? "上一条指令没有完成记录"
            : last.ToCell != v.LastConfirmed.CellIdx ? "车不在上一条指令的终点"
            : v.Carrying == false ? "车的托板不在上位"
            : null;
        if (bad is null) return true;
        await ToManualAsync(j, now, $"{why}；{bad}").ConfigureAwait(false);
        return false;
    }

    #region 出入库先后、小黑屋

    private const int HintTicks = 3;   // 车被挡住停了这么多拍，任务上提示
    private readonly Dictionary<string, (int Cell, int Since)> _halted = new(StringComparer.Ordinal);   // 作业 → 车被挡住停在哪、从哪一拍起
    private readonly LaneOrder _laneOrder;
    private sealed record Planned(IReadOnlyDictionary<int, PlannedCargo> In, IReadOnlyDictionary<int, PlannedCargo> Out);
    private Planned? _planned;                                                        // 还没做完的出入库单（含 WMS 已下发、还在输送线上的）；桥接第一次扫描前为空，不管先后
    private readonly HashSet<string> _gated = new(StringComparer.Ordinal);            // 现在不能派车的作业
    private readonly Dictionary<string, (int Priority, DateTime Order)> _lead = new(StringComparer.Ordinal);   // 别的单在等它先做完的作业 → 派车时按什么排：接过等它的那一单的先后；有车驮着货在等的排到最前
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _holding = new(StringComparer.Ordinal);  // 已取货、终点还不能放的作业 → 上次找小黑屋时本层的样子（LayerScene），没变不再找；0 = 还没找过
    private readonly Dictionary<string, TaskWait> _waits = new(StringComparer.Ordinal);
    private long _holdSeq;

    private string HoldRequestPrefix(JobRecord j) => $"{_siteId}:{j.JobId}:W";

    /// <summary>桥接每次扫描后更新还没做完的出入库单：格号 → 货（入库按终点，出库按起点）</summary>
    public void SetPlanned(IReadOnlyDictionary<int, PlannedCargo> incoming, IReadOnlyDictionary<int, PlannedCargo> outgoing) => Volatile.Write(ref _planned, new Planned(incoming, outgoing));

    /// <summary>各作业现在不能执行的原因（写进 rms_tasks.remark 给界面看）</summary>
    public IReadOnlyDictionary<string, TaskWait> WaitsSnapshot() { lock (_diagLock) return new Dictionary<string, TaskWait>(_waits, StringComparer.Ordinal); }

    /// <summary>作业是不是驮着货在等终点能放</summary>
    public bool IsHolding(string jobId) => _holding.ContainsKey(jobId) && _store.Get(jobId) is { Status: JobStatus.PickedUp };

    private TaskWait? DropoffWait(JobRecord j, IReadOnlySet<int> goods) => Volatile.Read(ref _planned) is not { } p ? null
        : _laneOrder.Dropoff(j.Dropoff.CellIdx, goods, p.In, p.Out);

    private TaskWait? PickupWait(JobRecord j, IReadOnlySet<int> goods) => Volatile.Read(ref _planned) is not { } p ? null
        : _laneOrder.Pickup(j.Pickup.CellIdx, goods, p.In, p.Out);

    // ---------- 站台口：检测结果由桥接现读后报来，放行规则见 PortGate；谁在口里、谁在排队都按作业状态和车位置现算，不另外记 ----------
    private IReadOnlyDictionary<(string JobId, bool Drop), StationState> _stations = new Dictionary<(string, bool), StationState>();
    private readonly Dictionary<int, long> _portUsed = new();   // 口 → 最近一次取放货的序号：在它之前读的结果不算数
    private long _portSeq;

    /// <summary>开始读站台之前先取这个序号，读完一起交回来</summary>
    public long StationStamp { get { lock (_diagLock) return _portSeq; } }

    /// <summary>各作业的站台现在能不能取（Drop = false）/ 放（Drop = true）。读的期间这个站台又取放过货的，结果作废，等下次</summary>
    public void SetStations(IReadOnlyDictionary<(string JobId, bool Drop), StationState> states, long stamp)
    {
        lock (_diagLock)
            _stations = states.Where(x => _store.Get(x.Key.JobId) is { } j && _portUsed.GetValueOrDefault(PortOf(x.Key.Drop ? j.Dropoff : j.Pickup)) <= stamp).ToDictionary(x => x.Key, x => x.Value);
    }

    private void PortUsed(PoseGoal at)
    {
        if (!CheckStations || !PortGate.IsPort(_map, at.CellIdx)) return;
        int port = PortOf(at);
        lock (_diagLock)
        {
            _portUsed[port] = ++_portSeq;
            _stations = _stations.Where(x => _store.Get(x.Key.JobId) is { } j && PortOf(x.Key.Drop ? j.Dropoff : j.Pickup) != port).ToDictionary(x => x.Key, x => x.Value);
        }
    }

    /// <summary>站台所在的口：层间线整条算一个口，用第一格代表</summary>
    private int PortOf(PoseGoal at) => LaneCells(at.CellIdx).Append(at.CellIdx).First();
    private bool DropsAtPort(JobRecord j) => CheckStations && PortGate.IsPort(_map, j.Dropoff.CellIdx);
    private StationState StationOf(JobRecord j, bool drop) { lock (_diagLock) return _stations.GetValueOrDefault((j.JobId, drop), StationState.Busy); }

    /// <summary>已取货的车现在能不能进出口放货</summary>
    private TaskWait? PortWait(JobRecord j, SiteSnapshot ks)
    {
        if (!DropsAtPort(j)) return null;
        var lane = LaneCells(j.Dropoff.CellIdx).Append(j.Dropoff.CellIdx).ToHashSet();
        // 已放行的车一直占着口，放完为止；其余看车在不在口里、剩下的路线过不过（换层车也走这条线）
        int? car = _store.All().FirstOrDefault(x => x.JobId != j.JobId && x.Status == JobStatus.PickedUp && !_holding.ContainsKey(x.JobId) && DropsAtPort(x) && PortOf(x.Dropoff) == PortOf(j.Dropoff))?.ClaimedBy
            ?? ks.Vehicles.FirstOrDefault(v => v.RmsId != j.ClaimedBy && v.LastConfirmed is not null && (lane.Contains(v.LastConfirmed.CellIdx) || lane.Overlaps(v.OccupiedCells) || lane.Overlaps(ks.CellsAhead(v))))?.RmsId;
        return PortGate.Drop(j.Dropoff.CellIdx, StationOf(j, true), car);
    }

    /// <summary>
    /// 现在能不能派车去取货。同一起点（货位、站台一样）有 2 张以上待派的单，分不清货是哪一单的，都不派，取消到只剩一张自动恢复（不检测站台时，站台不查）；
    /// 前一张已经派了车、还没取走：它照常做，后一张不派。站台上还会来下一托，等前面的车取走；货位上只有一托，提示重复
    /// </summary>
    private TaskWait? PickWait(JobRecord j, IReadOnlyList<JobRecord> jobs, IReadOnlySet<int> goods)
    {
        int cell = j.Pickup.CellIdx;
        bool port = PortGate.IsPort(_map, cell);
        var same = port && !CheckStations ? [] : jobs.Where(x => x.JobId != j.JobId && x.Pickup.CellIdx == cell && x.Segment == 1 && x.Status != JobStatus.PickedUp && !JobRules.IsFinished(x.Status)).ToList();
        if (same.Any(x => !port || x.Status == JobStatus.New)) return new TaskWait(TaskWait.Duplicate, cell);
        return PickupWait(j, goods) ?? StuckWait(cell, null, null) ?? (port && CheckStations ? PortGate.Pick(cell, StationOf(j, false), same.FirstOrDefault()?.ClaimedBy) : null);
    }

    /// <summary>去同一个出口、已经派了车的单</summary>
    private IEnumerable<JobRecord> OnWayTo(JobRecord j, IEnumerable<JobRecord> jobs) =>
        jobs.Where(x => x.JobId != j.JobId && x.ClaimedBy is not null && JobRules.IsActive(x.Status) && DropsAtPort(x) && PortOf(x.Dropoff) == PortOf(j.Dropoff));

    /// <summary>取了货也要在外面排队：出口现在不能放，或者前面还有车要去</summary>
    private bool MustQueue(JobRecord j, IEnumerable<JobRecord> jobs) => DropsAtPort(j) && (StationOf(j, true) != StationState.Ready
        || OnWayTo(j, jobs).Any(x => j.ClaimedBy is null || x.Segment > j.Segment || x.Segment == j.Segment && (x.OrderTimeUtc, x.JobId).CompareTo((j.OrderTimeUtc, j.JobId)) < 0));

    /// <summary>出口正对着的通道：车放完要从这里走，排队的车不停在里面</summary>
    private IEnumerable<int> FacingLane(int cell)
    {
        var lane = LaneCells(cell).ToList();
        return lane.Count == 0 ? [] : new[] { lane[0] - 2 * _map.Width, lane[^1] + 2 * _map.Width }.Where(c => c >= 0 && c < _map.Cells.Count && _map.LayerOf(c) == _map.LayerOf(cell)).SelectMany(LaneCells);
    }

    // 自己走不了的车（故障、离线、维护、待人工）→ 占着的格；RefreshWaitsAsync 每拍更新
    private readonly Dictionary<int, HashSet<int>> _stuck = new();
    private readonly HashSet<int> _stuckAlarmed = new();   // 已报过“挡住任务”的车

    private void RefreshStuck(SiteSnapshot ks)
    {
        var manual = _store.All().Where(j => j.Status == JobStatus.ManualRequired && j.ClaimedBy is not null).Select(j => j.ClaimedBy!.Value).ToHashSet();
        _stuck.Clear();
        foreach (var v in ks.Vehicles)
            if (v.State is VehicleState.Fault or VehicleState.Offline or VehicleState.Maintenance || v.ManualRequired || manual.Contains(v.RmsId)) _stuck[v.RmsId] = [.. v.OccupiedCells, v.LastConfirmed.CellIdx];
    }

    /// <summary>自己走不了的车挡住了去 cell 的通道；rms = 任务自己的车，不算。载货车另外过不去有货的格</summary>
    private TaskWait? StuckWait(int cell, int? rms, IReadOnlySet<int>? goods)
    {
        if (_stuck.Count == 0) return null;
        var lane = LaneCells(cell).Append(cell).ToHashSet();
        var cars = _stuck.Where(x => x.Key != rms && x.Value.Overlaps(lane)).ToList();
        if (cars.Count == 0) return null;
        var blocks = cars.SelectMany(x => x.Value).Where(lane.Contains).ToHashSet();
        if (goods is not null) blocks.UnionWith(goods.Where(c => c != cell && lane.Contains(c)));
        return _laneOrder.BlockedBy(cell, blocks) is null ? null : new TaskWait(TaskWait.Vehicle, RmsId: cars.Select(x => x.Key).Min());
    }

    /// <summary>送到终点现在能不能放：先后顺序、挡路的货，再看通道里有没有走不了的车</summary>
    private TaskWait? DropWait(JobRecord j, IReadOnlySet<int> goods) => DropoffWait(j, goods) ?? (_planned is null ? null : StuckWait(j.Dropoff.CellIdx, j.ClaimedBy, goods));

    // 送货请求被拒、或半路撤掉的作业 → 原因、当时的终点；Wait 非空 = 等这个原因没了再送，其余的下一拍就再提交
    private readonly Dictionary<string, (string Reason, int Goal, TaskWait? Wait)> _refused = new(StringComparer.Ordinal);

    /// <summary>上次送货被拒的原因还在不在：地图上没有路，等人改终点；会在提升机口互相堵死，等那台车离开</summary>
    private TaskWait? RefusedWait(JobRecord j, SiteSnapshot ks)
    {
        if (!_refused.TryGetValue(j.JobId, out var r) || r.Wait is not { } w || r.Goal != j.Dropoff.CellIdx) return null;
        return w.RmsId is not int by || ks.Vehicles.Any(v => v.RmsId == by && LaneCells(j.Dropoff.CellIdx).Contains(v.LastConfirmed.CellIdx)) ? w : null;
    }

    private TrafficPlan _traffic = TrafficPlan.Empty;

    /// <summary>
    /// 把任务占用的格告诉内核（有变化才发），内核选停点时避开：已派车的单按还没做的起终点算，待派的和 WMS 已下发的只是尽量不停；
    /// 起终点在通道里的，整条通道都算。再告诉它哪些停着的车不能叫来让路（ks 为空沿用上一次的）、哪些车是驮着货在等
    /// </summary>
    private async Task SendTrafficPlanAsync(SiteSnapshot? ks = null)
    {
        HashSet<int> Lanes(IEnumerable<int> cells) => cells.Distinct().SelectMany(c => LaneCells(c).Append(c)).ToHashSet();
        var jobs = _store.All().Where(j => j.Kind == IntentKind.Transport).ToList();
        var active = Lanes(jobs.Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).SelectMany(j => j.Segment == 2 ? new[] { j.Dropoff.CellIdx } : new[] { j.Pickup.CellIdx, j.Dropoff.CellIdx }));
        var planned = Volatile.Read(ref _planned);
        var pending = Lanes(jobs.Where(j => j.Status == JobStatus.New).SelectMany(j => new[] { j.Pickup.CellIdx, j.Dropoff.CellIdx }).Concat(planned?.In.Keys ?? []).Concat(planned?.Out.Keys ?? []));
        pending.ExceptWith(active);
        var pinned = ks is null ? _traffic.Pinned : PinnedCars(ks);
        var holding = jobs.Where(j => IsHolding(j.JobId) && j.ClaimedBy is not null).ToDictionary(j => j.ClaimedBy!.Value, j => new HeldJob(j.JobId, j.ClaimVersion));
        if (_traffic != TrafficPlan.Empty && active.SetEquals(_traffic.Active) && pending.SetEquals(_traffic.Pending) && pinned?.SetEquals(_traffic.Pinned ?? new HashSet<int>()) != false
            && holding.ToHashSet().SetEquals(_traffic.Holding ?? new Dictionary<int, HeldJob>())) return;
        _traffic = new TrafficPlan(active, pending, _cfg.Layer.FreeParkingCells?.Values.SelectMany(x => x).ToHashSet() ?? new HashSet<int>(), pinned, holding);
        await _gateway.SetTrafficPlanAsync(_traffic).ConfigureAwait(false);
    }

    /// <summary>停着、但不能叫它让路的车：等人处理的、正在人工取放货的、车上的货来历不明的、电量低于关机保护线的</summary>
    private HashSet<int> PinnedCars(SiteSnapshot ks)
    {
        var cars = _store.All().Where(j => j.Status == JobStatus.ManualRequired && j.ClaimedBy is not null).Select(j => j.ClaimedBy!.Value).ToHashSet();
        lock (_diagLock) { cars.UnionWith(_byHand.Keys); cars.UnionWith(_orphans); }
        cars.UnionWith(ks.Vehicles.Where(v => v.UnknownGoods || TooLowToMove(v.RmsId)).Select(v => v.RmsId));
        return cars;
    }

    /// <summary>
    /// 每拍重算哪些作业要等（同一通道的先后）：
    /// ① 待派车：取不出来、起点上还没有它的货、同一起点有 2 张以上单的不派；放不进去的，起点是货位的不派，起点是层间线（入库口）的照常派去取货，免得堵住入库口；
    ///    出库单去的出口要排队时也照常派，但每个出口在途车数不超过 MaxOutboundPerPort。驮着货等的车（入库、出库合计）每层最多到车数上限减一，留一台干活，已经取了货、又被货挡死去不了终点的除外；
    /// ② 已取货还不能放的（货位还不能放、出口在排队）：车驮着货去小黑屋（内核选的、离终点近的空货位）等，能放了就接着送；
    /// ③ 移库单派了车还没取货、终点又变成放不了：放回待派，车去做别的；已取货在送的路上、终点变得放不了（被放上了货，或又下了更里侧的单）：改去空货位等；别的单在等的那一单，接过等它的先后；要等的那单在走不了的车手上：立即提示，那单还没取货就换车做；
    /// ④ 路上被挡住停下的、被堵死放回后还派不了的，任务上提示在等哪台车；
    /// ⑤ 走不了的车挡住任务立即报警。其余的等待只在任务上提示，等多久都不报警（用户定）
    /// </summary>
    private async Task RefreshWaitsAsync(SiteSnapshot ks, int now)
    {
        if (_planned is null) return;
        RefreshStuck(ks);
        var goods = ks.LoadedCells ?? new HashSet<int>();
        var waits = new Dictionary<string, TaskWait>(StringComparer.Ordinal);
        var jobs = _store.All().Where(j => j.Kind == IntentKind.Transport).ToList();
        var loadedWaiting = jobs.Where(j => _holding.ContainsKey(j.JobId) || j.Segment == 1 && j.ClaimedBy is not null && JobRules.IsActive(j.Status) && (DropWait(j, goods) is not null || MustQueue(j, jobs)))
            .GroupBy(j => j.Dropoff.Layer).ToDictionary(g => g.Key, g => g.Count());
        // 本层还能不能再多一台车驮着货等：最多到车数上限减一，留一台干活
        bool Room(int layer) => loadedWaiting.GetValueOrDefault(layer) < Math.Max(1, (_cfg.Layer.MaxVehicles?.GetValueOrDefault(layer) ?? 0) - 1);
        (int Priority, DateTime Order) Rank(JobRecord j) => _holding.ContainsKey(j.JobId) ? (int.MaxValue, j.OrderTimeUtc) : _lead.TryGetValue(j.JobId, out var lead) ? lead : (j.Priority, j.OrderTimeUtc);
        var toPort = new Dictionary<int, int>();   // 出口 → 在途车数，含这一拍放行去派的
        _gated.Clear();
        foreach (var j in jobs.Where(j => j.Status == JobStatus.New).OrderByDescending(j => Rank(j).Priority).ThenBy(j => Rank(j).Order).ThenBy(j => j.JobId, StringComparer.Ordinal))
        {
            if (_putBack.Stopped(j.JobId)) { waits[j.JobId] = JamWait(_putBack.BlockedBy(j.JobId)); _gated.Add(j.JobId); continue; }
            bool slot = _map.Cells[j.Pickup.CellIdx].Type == CellType.Cell;
            var pick = PickWait(j, jobs, goods);
            var w = pick ?? DropWait(j, goods);
            int layer = j.Dropoff.Layer, held = loadedWaiting.GetValueOrDefault(layer);
            bool room = Room(layer);
            if (w is null && DropsAtPort(j))
            {
                int port = PortOf(j.Dropoff), onWay = toPort.TryGetValue(port, out int c) ? c : OnWayTo(j, jobs).Count(), max = _cfg.Dispatch.MaxOutboundPerPort;
                bool queue = onWay > 0 || MustQueue(j, jobs);
                if (max > 0 && onWay >= max || queue && !room) w = PortGate.Drop(j.Dropoff.CellIdx, StationOf(j, true), null) ?? new TaskWait(TaskWait.PortFull, j.Dropoff.CellIdx);
                else
                {
                    toPort[port] = onWay + 1;
                    if (queue) loadedWaiting[layer] = held + 1;
                }
            }
            if (w is null)
            {
                if (_lastSkip.TryGetValue(j.JobId, out var sk) && sk is { Reason: SkipReason.EndpointOccupied, Blockers: { Count: > 0 } by }) waits[j.JobId] = new TaskWait(TaskWait.Endpoint, RmsId: by[0]);
                else if (_putBack.Barred(j.JobId) is not null) waits[j.JobId] = JamWait(_putBack.BlockedBy(j.JobId));
                continue;
            }
            waits[j.JobId] = w;
            if (pick is null && !w.IsPort && !slot && room) loadedWaiting[layer] = held + 1;
            else _gated.Add(j.JobId);
        }
        foreach (var j in jobs.Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status) && !_holding.ContainsKey(j.JobId)))
        {
            // 路上被走不了的车挡着，或目标通道里停着走不了的车
            var car = ks.Vehicles.FirstOrDefault(v => v.RmsId == j.ClaimedBy);
            if (car?.Stalled == true) waits[j.JobId] = new TaskWait(TaskWait.Stalled, RmsId: j.ClaimedBy);
            var held = car?.HoldBlocker?.Blockers.FirstOrDefault(_stuck.ContainsKey) is int by and > 0 ? new TaskWait(TaskWait.Vehicle, RmsId: by) : null;
            if ((held ?? (j.Segment == 1 ? StuckWait(j.Pickup.CellIdx, j.ClaimedBy, null) : StuckWait(j.Dropoff.CellIdx, j.ClaimedBy, goods))) is { } stuck) waits[j.JobId] = stuck;
            if (j is { Segment: 2, Status: JobStatus.PickedUp } && car is { State: VehicleState.Idle or VehicleState.Working } and ({ InLift: false } or { RouteId: null }) && DropoffWait(j, goods) is { Code: TaskWait.Inner or TaskWait.Outbound or TaskWait.Blocked } drop
                && (_laneOrder.BlockedBy(j.Dropoff.CellIdx, goods) is not null || Room(j.Dropoff.Layer))   // 被货挡死的停在哪都放不了，不占着路等，不受台数限制
                && await HoldOffAsync(j, drop, now).ConfigureAwait(false)) loadedWaiting[j.Dropoff.Layer] = loadedWaiting.GetValueOrDefault(j.Dropoff.Layer) + 1;
            if (j.Segment != 1 || j.Status is not (JobStatus.Dispatched or JobStatus.Queued) || _map.Cells[j.Pickup.CellIdx].Type != CellType.Cell || DropWait(j, goods) is not { } full) continue;
            waits[j.JobId] = full;
            if (car?.InLift == true) continue;   // 在层间线、轿厢里：等它开出来再放回
            await PutBackAsync(j, now, "终点现在放不了：" + Describe(full)).ConfigureAwait(false);
        }
        HintHalted(jobs, ks, waits, now);
        foreach (var j in jobs.Where(j => j.Status == JobStatus.Closing && ks.Vehicles.Any(v => v.RmsId == j.ClaimedBy && v.InLift))) waits[j.JobId] = new TaskWait(TaskWait.LiftLeaving, RmsId: j.ClaimedBy);
        // 停在取货这一步、托板升着，开关报无货：提示人处理
        foreach (var j in jobs.Where(j => j is { Status: JobStatus.ManualRequired, Segment: 1, ClaimedBy: not null }))
            if (ks.Vehicles.Any(v => v.RmsId == j.ClaimedBy && v is { IdleConfirmed: true, Carrying: null })) waits[j.JobId] = new TaskWait(TaskWait.PickupNoGoods, j.Pickup.CellIdx, RmsId: j.ClaimedBy);
        foreach (var id in _stayUntil.Keys.Where(k => !_holding.ContainsKey(k)).ToList()) _stayUntil.Remove(id);
        foreach (var id in _holding.Keys.OrderByDescending(k => _store.Get(k)?.Priority).ThenBy(k => _store.Get(k)?.OrderTimeUtc).ThenBy(k => k, StringComparer.Ordinal).ToList())   // 同一个出口先下单的先放行
        {
            if (_store.Get(id) is not { Status: JobStatus.PickedUp, Segment: 2, ClaimedBy: int rms } j) { _holding.TryRemove(id, out _); continue; }
            var w = DropWait(j, goods) ?? PortWait(j, ks) ?? RefusedWait(j, ks);
            if (w is not null) waits[id] = w;
            await DriveHoldingAsync(j, ks.Vehicles.FirstOrDefault(v => v.RmsId == rms), w, ks, now).ConfigureAwait(false);
        }
        // 被等的单接过等它的那一单的先后，它自己也在等别的单就接着往下传；不然后来才下的里侧单排在后面，先下的外侧单跟着一直等，驮着货等的车还占着本层名额
        _lead.Clear();
        var waiting = jobs.Where(x => x.Status == JobStatus.New).ToList();
        var (byPickup, byDropoff) = (waiting.ToLookup(x => x.Pickup.CellIdx), waiting.ToLookup(x => x.Dropoff.CellIdx));
        var chain = new Queue<JobRecord>(jobs.Where(j => waits.ContainsKey(j.JobId)));
        while (chain.TryDequeue(out var j))
        {
            if (waits[j.JobId] is not { Cell: int cell, IsPort: false } w) continue;
            if ((w.Code == TaskWait.Outbound ? byPickup : byDropoff)[cell].Where(x => x.JobId != j.JobId).MinBy(x => x.OrderTimeUtc) is not { } next) continue;
            var (mine, its) = (Rank(j), Rank(next));
            var best = (Math.Max(mine.Priority, its.Priority), mine.Order < its.Order ? mine.Order : its.Order);
            if (best == its) continue;
            _lead[next.JobId] = best;
            if (waits.ContainsKey(next.JobId)) chain.Enqueue(next);
        }
        // 要等的那一单在走不了的车手上：立即提示；车故障、停用而且还没取货的，换一台车做
        var inStuck = jobs.Where(x => x.ClaimedBy is int r && _stuck.ContainsKey(r) && JobRules.IsActive(x.Status)).ToList();
        foreach (var (id, w) in inStuck.Count == 0 ? [] : waits.ToList())
        {
            if (w is not { Cell: int cell, Code: TaskWait.Inner or TaskWait.Outbound or TaskWait.Inbound }) continue;
            var owner = inStuck.FirstOrDefault(x => x.JobId != id && (w.Code == TaskWait.Outbound ? x.Pickup.CellIdx : x.Dropoff.CellIdx) == cell);
            if (owner is null) continue;
            waits[id] = new TaskWait(TaskWait.Vehicle, RmsId: owner.ClaimedBy);
            if (owner is { Segment: 1, Status: JobStatus.Dispatched or JobStatus.Queued } && ks.Vehicles.First(v => v.RmsId == owner.ClaimedBy).State is VehicleState.Fault or VehicleState.Maintenance)
                await PutBackAsync(owner, now, $"车{owner.ClaimedBy} 故障或停用，{id} 在等这一单，换车做").ConfigureAwait(false);
        }
        lock (_diagLock)
        {
            foreach (var id in _waits.Keys.Where(k => !waits.ContainsKey(k)).ToList()) _waits.Remove(id);
            foreach (var (id, w) in waits)
                _waits[id] = _waits.TryGetValue(id, out var old) && (old.Code == w.Code || !old.IsPort && !w.IsPort) ? w with { Since = old.Since }
                    : w with { Since = _nowUtc().ToLocalTime() };   // 站台口的原因变了重新计时：出口有货等人取和设备异常不是一回事
        }
        var blocking = waits.Where(x => x.Value is { Code: TaskWait.Vehicle, RmsId: not null }).GroupBy(x => x.Value.RmsId!.Value).ToDictionary(g => g.Key, g => g.Select(x => x.Key).Order(StringComparer.Ordinal).ToList());
        _stuckAlarmed.RemoveWhere(r => !blocking.ContainsKey(r));
        foreach (var (rms, ids) in blocking.Where(x => _stuckAlarmed.Add(x.Key)))
        {
            string state = ks.Vehicles.First(v => v.RmsId == rms).State switch { VehicleState.Fault => "故障", VehicleState.Offline => "离线", VehicleState.Maintenance => "维护", _ => "待人工" };
            string text = $"车 {rms}（{state}）挡住任务 {string.Join("、", ids.Take(3))}{(ids.Count > 3 ? $" 等 {ids.Count} 单" : "")}，它自己走不了，请人工处理";
            AddAlarm($"[{now}] {text}");
            await ManualCheckAsync(rms, text).ConfigureAwait(false);
        }
    }

    /// <summary>正在送货的路上，终点变得放不了：撤掉送货请求，车走完手上这一段就停，之后和别的驮货等待一样去空货位，能放了再送。已经到了、开始放货的不撤，返回 false</summary>
    private async Task<bool> HoldOffAsync(JobRecord j, TaskWait w, int now)
    {
        await _gateway.CancelRequestAsync(j.RequestId!).ConfigureAwait(false);
        if (await _gateway.QueryRequestAsync(j.RequestId!).ConfigureAwait(false) == RequestState.Completed) return false;
        _refused[j.JobId] = (Describe(w), j.Dropoff.CellIdx, null);   // 这个请求号作废了，能放时换新的再送
        _holding[j.JobId] = 0;
        AddAlarm($"[{now}] {j.JobId} 送货途中终点变得放不了：{Describe(w)}，车{j.ClaimedBy} 先去空货位等");
        return true;
    }

    private static TaskWait JamWait(int? by) => by is null ? new TaskWait(TaskWait.TrafficQueue) : new TaskWait(TaskWait.Traffic, RmsId: by);

    /// <summary>路上被挡住停下、或没有路走在排队的车：停够 HintTicks 拍，任务上提示在等哪台车</summary>
    private void HintHalted(IReadOnlyList<JobRecord> jobs, SiteSnapshot ks, Dictionary<string, TaskWait> waits, int now)
    {
        var cars = ks.Vehicles.ToDictionary(v => v.RmsId);
        static bool Halted(VehicleView v) => v.RouteId is null ? (v.PendingGoal ?? v.ContinuationGoal) is not null : v.ConfirmedStep >= v.GrantedStep && v.HoldBlocker is { Blockers.Count: > 0 };
        var halted = jobs.Where(j => j.ClaimedBy is int r && JobRules.IsActive(j.Status) && j.Status != JobStatus.ManualRequired && !_holding.ContainsKey(j.JobId) && cars.TryGetValue(r, out var v) && Halted(v)).ToList();
        foreach (var id in _halted.Keys.Except(halted.Select(j => j.JobId)).ToList()) _halted.Remove(id);
        foreach (var j in halted)
        {
            var v = cars[j.ClaimedBy!.Value];
            int cell = v.LastConfirmed.CellIdx;
            if (!_halted.TryGetValue(j.JobId, out var h) || h.Cell != cell) _halted[j.JobId] = h = (cell, now);
            if (now - h.Since >= HintTicks) waits.TryAdd(j.JobId, JamWait(v.RouteId is null ? null : v.HoldBlocker!.Blockers[0]));
        }
    }

    // 去充电、离桩、调层的移动每次都是新建的，兜底按车记
    private const string CarKeyPrefix = "车";
    /// <summary>这台空闲车刚被堵死放回，挡路的车还挡着：先不去充电、离桩、调层</summary>
    private bool JammedIdle(int rms) => _putBack.Barred(CarKeyPrefix + rms) is not null;
    private static string BarKey(JobRecord j) => j.Kind == IntentKind.Transport ? j.JobId : CarKeyPrefix + j.ClaimedBy;

    /// <summary>
    /// 内核让不开的堵车：没取货的单当场放回待派，换一台车或换条路，兜底见 PutBackGuard。
    /// 车在层间线、轿厢里的不放回，等堵它的车走完。两台都没取货、换过来更快的两张都放回重新配车（暂停派车时不换）；其余只放回堵着的车里优先级最低、下单最晚的一张
    /// </summary>
    private async Task ReleaseJamsAsync(SiteSnapshot ks, int now)
    {
        _putBack.Refresh(ks, id => !id.StartsWith(CarKeyPrefix, StringComparison.Ordinal) && _store.Get(id) is not { Segment: 1, Status: not (JobStatus.Completed or JobStatus.Cancelled or JobStatus.ManualRequired) });
        var inLift = ks.Vehicles.Where(v => v.InLift).Select(v => v.RmsId).ToHashSet();
        foreach (var jam in await _gateway.TakeJamsAsync().ConfigureAwait(false))
        {
            var jobs = new List<JobRecord>();
            foreach (var j in _store.All().Where(j => j is { Segment: 1, Status: JobStatus.Dispatched or JobStatus.Queued, ClaimedBy: int r } && jam.Cars.Contains(r) && !inLift.Contains(r)))
                if (!await PickupSentAsync(j).ConfigureAwait(false)) jobs.Add(j);
            if (!jam.Swap) jobs = jobs.OrderBy(j => j.Priority).ThenByDescending(j => j.OrderTimeUtc).ThenByDescending(j => j.JobId, StringComparer.Ordinal).Take(1).ToList();
            else if (DispatchPaused || jobs.Count < jam.Cars.Count) continue;
            foreach (var j in jobs)
            {
                var by = jam.Blockers.Where(r => r != j.ClaimedBy).ToList();
                _putBack.Add(BarKey(j), j.ClaimedBy!.Value, by, ks, jam.Way?.GetValueOrDefault(j.ClaimedBy.Value) ?? new HashSet<int>(), _laneOrder);
                await PutBackAsync(j, now, jam.Swap ? $"和车 {by[0]} 都还没取货，换过来做更快，重新配车" : by.Count > 0 ? $"去取货的路被车 {string.Join("、", by)} 堵死，让不开" : "没有路能到起点").ConfigureAwait(false);
            }
        }
    }

    /// <summary>还没取货的单放回待派（取货指令已下发的不动）。车走不了、路线收不了尾时先放单，旧认领以后再关</summary>
    private async Task PutBackAsync(JobRecord j, int now, string why)
    {
        if (await PickupSentAsync(j).ConfigureAwait(false)) return;
        if ((await CancelJobCoreAsync(j.JobId, now, true, why).ConfigureAwait(false)).State == CancelJobState.Closing && _stuck.ContainsKey(j.ClaimedBy!.Value)
            && await _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, why).ConfigureAwait(false)) { _closeLater.Add((j.JobId, j.ClaimVersion, j.RequestId!)); IsDirty = true; }
        AddAlarm($"[{now}] {j.JobId} 放回待派（车{j.ClaimedBy}）：{why}");
    }

    /// <summary>等待原因的中文说明（报警用；界面按 Code 翻译）</summary>
    private string Describe(TaskWait w)
    {
        string cell = w.Cell is int c ? CodeOf(c) ?? $"Cell{c}" : "";
        return w.Code switch
        {
            TaskWait.Inner => $"等待里侧货位 {cell} 先入库（{w.Barcode}）",
            TaskWait.Hole => $"里侧货位 {cell} 空着、没有任务，请在界面处理（改成有货后外侧自动接着放）",
            TaskWait.Blocked => $"路径不通，被货位 {cell} 的货挡住，请先移走，或改终点",
            TaskWait.Outbound => $"等待货位 {cell} 先出库（{w.Barcode}）",
            TaskWait.Inbound => $"等待货位 {cell} 先入库（{w.Barcode}）",
            TaskWait.NoGoods => $"起点货位 {cell} 没有货，先不派车",
            TaskWait.Duplicate => $"相同起点 {cell} 有 2 条以上任务，不能执行，请取消多余的",
            TaskWait.Vehicle => $"车 {w.RmsId} 挡住了任务，它自己走不了",
            TaskWait.Traffic => $"路上被车 {w.RmsId} 挡住，等它让开",
            TaskWait.TrafficQueue => "路上堵车，等路空出来",
            TaskWait.Stalled => $"车 {w.RmsId} 有路可走却没往前走",
            TaskWait.LiftLeaving => $"等车 {w.RmsId} 开出提升机后取消",
            TaskWait.NoRoute => $"地图上没有路到 {cell}，请改终点",
            TaskWait.PickupNoGoods => $"车 {w.RmsId} 在 {cell} 取完货，有货开关报无货",
            TaskWait.PortGoods => $"出口 {cell} 有货，等待取走",
            TaskWait.PortLogic => $"出口 {cell} 没货，但逻辑有货没清，请核对后清除逻辑有货",
            TaskWait.PortEmpty => $"入口 {cell} 还没有货",
            TaskWait.PortBusy => $"站台 {cell} 的设备还没准备好",
            TaskWait.PortError => $"站台 {cell} 读不到，请检查设备通信和检测配置",
            TaskWait.PortCar => $"等待车 {w.RmsId} 离开站台 {cell}",
            TaskWait.PortFull => $"去出口 {cell} 的车已经够多，先不派",
            _ => $"起点或终点停着车 {w.RmsId}",
        };
    }

    /// <summary>驮着货等的车：能放了 → 提交送货；还不能放 → 停在货位、又不挡正在做的任务就原地等，否则请内核选一个空货位去等；都去不了就按别的车让开了选，交给内核排队，由堵车处理叫它们让（挡着但很快就能走的不撵，见 WorthLeavingAsync）。w = 还不能放的原因，null = 能放了。车没停稳、离线时不动，指令结果对不上转人工</summary>
    private async Task DriveHoldingAsync(JobRecord j, VehicleView? v, TaskWait? w, SiteSnapshot ks, int now)
    {
        bool ready = w is null;
        if (v is null || v.State is VehicleState.Fault or VehicleState.Maintenance)
        {
            await ToManualAsync(j, now, $"等待送货；车{j.ClaimedBy} 故障或停用").ConfigureAwait(false);
            return;
        }
        // 去小黑屋的请求还在排队，等别的车让
        if (v.RouteId is null && v.PendingGoal is int queued && v.RequestId is string rid && rid.StartsWith(HoldRequestPrefix(j), StringComparison.Ordinal))
        {
            if (!ready)
            {
                int look = LayerScene(ks, v.RmsId);
                if (look == _holding[j.JobId]) return;
                _holding[j.JobId] = look;
                // 场上变了：选好的那格还空着、又没有别的格马上能去，就接着等
                if (ks.LoadedCells?.Contains(queued) != true && (await ParkingGoalAsync(v.RmsId, j.Dropoff.CellIdx, HoldAvoid(j, v, w!)).ConfigureAwait(false) is not { } better || better.CellIdx == queued)) return;
                _holding[j.JobId] = 0;
            }
            await _gateway.CancelRequestAsync(rid).ConfigureAwait(false);   // 终点能放了就直接去送，不然下一拍重选
            return;
        }
        if (!v.IdleConfirmed || !DispatchEligibility.IsIdle(v, ks.RunState)) return;
        if (ready)
        {
            if (await ReadyToMoveLoadedAsync(j, v, now, "等待结束，准备送货").ConfigureAwait(false) != true) return;
            _holding.TryRemove(j.JobId, out _);
            AddAlarm($"[{now}] {j.JobId} 终点可以放货了，车{v.RmsId} 接着送");
            // 送货请求被拒过的，那个请求号已经作废，换新的再送
            if (_refused.ContainsKey(j.JobId)) await RestartSegmentAsync(j, now).ConfigureAwait(false);
            else await SubmitLoadedAsync(j, now).ConfigureAwait(false);
            return;
        }
        int at = v.LastConfirmed.CellIdx;
        bool parked = _map.Cells[at].Type == CellType.Cell || _traffic.Reserved.Contains(at);
        // 有任务要用它停的通道：已派车的，或者就因为它停在这里派不出去的
        var lane = LaneCells(at).Append(at).ToHashSet();
        var blocked = !parked ? [] : WaitingJobs().Where(x => x.Skip.Reason is SkipReason.Infeasible or SkipReason.EndpointOccupied && (lane.Contains(x.Job.Pickup.CellIdx) || lane.Contains(x.Job.Dropoff.CellIdx))).Select(x => x.Job.JobId).ToList();
        bool quiet = parked && !_traffic.Active.Contains(at) && blocked.Count == 0;
        if (quiet) _stayUntil.Remove(j.JobId);
        if (quiet && !w!.IsPort) return;
        int scene = LayerScene(ks, v.RmsId);
        if (scene == _holding[j.JobId] || parked && _stayUntil.TryGetValue(j.JobId, out int until) && now < until) return;
        _holding[j.JobId] = scene;
        if (await ParkingGoalAsync(v.RmsId, j.Dropoff.CellIdx, HoldAvoid(j, v, w!), clearWay: !quiet).ConfigureAwait(false) is not { } goal) return;   // 别的车都让开也没有能去的空货位：原地等，场上变了再找
        var snap = await BuildAsync().ConfigureAwait(false);
        var sv = snap.Vehicles.First(x => x.RmsId == v.RmsId);
        // 没挡着谁、只是在等出口：能近不少才挪过去等
        if (quiet && !(LoadedTrip(snap, sv, sv.Pose, j.Dropoff) - LoadedTrip(snap, sv, new Pose(goal.Layer, goal.CellIdx, TravelAxis.Cross), j.Dropoff) > _cfg.Dispatch.YieldGainSeconds)) return;
        if (!quiet && parked && !_stayUntil.ContainsKey(j.JobId) && StaySeconds(j, sv, w!, goal, snap, blocked) is double stay)
        {
            _stayUntil[j.JobId] = now + (int)Math.Ceiling(stay * 1000 / _map.TickMs);
            AddAlarm($"[{now}] {j.JobId} 车{v.RmsId} 停在别的任务要用的通道里，约 {stay:F0} 秒后就能送货，不让它来回跑");
            return;
        }
        if (await ReadyToMoveLoadedAsync(j, v, now, "准备去小黑屋等待").ConfigureAwait(false) != true) return;
        var req = new MoveRequest(_siteId, $"{HoldRequestPrefix(j)}{JobStamp}-{++_holdSeq}:C{j.ClaimVersion}", v.RmsId, j.JobId, 2, goal, j.Priority, j.OrderTimeUtc, DispatchPurpose.Relocation, false,
            j.ClaimVersion, snap.BuildId, snap.ConfigVersion, sv.Generation, new RemainingIntentSpec(j.Dropoff, MoveKind.DropOff, "小黑屋等待后送货"));
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        AddAlarm($"[{now}] {j.JobId} 终点还不能放货，车{v.RmsId} 去 {CodeOf(goal.CellIdx)} 等待：{o.Status}");
    }

    /// <summary>驮着货去等的时候不能停的格：现在这条通道；等出口的，还有出口正对着的通道</summary>
    private IReadOnlySet<int> HoldAvoid(JobRecord j, VehicleView v, TaskWait w) =>
        LaneCells(v.LastConfirmed.CellIdx).Append(v.LastConfirmed.CellIdx).Concat(w.IsPort ? FacingLane(j.Dropoff.CellIdx) : []).ToHashSet();

    /// <summary>静态估算一段路要多少秒；算不出为 null</summary>
    private double? TripSeconds(StrategySnapshot snap, StrategyVehicle car, Pose from, PoseGoal to, LoadState load) =>
        PlannerFor(snap).StaticDuration(car.ModelId, car.TimingMultiplier, from, to, car.Context with { Load = load }, new SearchLimit(snap.Budget.SearchNodeLimit)) is { Status: TrialStatus.Ok } t ? t.DurationTicks * _map.TickMs / 1000.0 : null;
    private double? LoadedTrip(StrategySnapshot snap, StrategyVehicle car, Pose from, PoseGoal to) => TripSeconds(snap, car, from, to, LoadState.Loaded);

    private readonly Dictionary<string, int> _stayUntil = new(StringComparer.Ordinal);   // 挡着别的任务、但算下来不值得撵的驮货车 → 最多等到哪一拍，过了还没走就让开

    /// <summary>
    /// 驮着货等的车挡住了别的任务的通道，要不要撵：来车要多等的秒数 − 撵走再回来多花的秒数 &gt; YieldGainSeconds 才撵。
    /// blocked = 因为它停在这里派不出去的单，来车按马上能到算。返回 null = 撵；有值 = 不撵，它大约这么多秒后就能去送货。说不准要等多久、等的就是来车那一单的，都撵
    /// </summary>
    private double? StaySeconds(JobRecord j, StrategyVehicle v, TaskWait w, PoseGoal goal, StrategySnapshot snap, IReadOnlyList<string> blocked)
    {
        var lane = LaneCells(v.Pose.CellIdx).Append(v.Pose.CellIdx).ToHashSet();
        var jobs = _store.All().Where(x => x.JobId != j.JobId && x.Kind == IntentKind.Transport && x.ClaimedBy is int r && !_stuck.ContainsKey(r) && !_holding.ContainsKey(x.JobId) && JobRules.IsActive(x.Status)).ToList();
        var comers = jobs.Where(x => lane.Contains(x.Segment == 2 ? x.Dropoff.CellIdx : x.Pickup.CellIdx)).ToList();
        var awaited = w.Code == TaskWait.Outbound ? jobs.FirstOrDefault(x => x.Segment == 1 && x.Pickup.CellIdx == w.Cell)
            : w.Code is TaskWait.Inner or TaskWait.Inbound ? jobs.FirstOrDefault(x => x.Dropoff.CellIdx == w.Cell) : null;
        if (awaited is null || comers.Count + blocked.Count == 0 || comers.Contains(awaited)) return null;
        double? Trip(StrategyVehicle car, Pose from, PoseGoal to, LoadState load) => TripSeconds(snap, car, from, to, load);
        StrategyVehicle Car(JobRecord x) => snap.Vehicles.First(c => c.RmsId == x.ClaimedBy);
        double Service(MoveKind kind) => _models[v.ModelId].GetDuration(new MoveAction(kind), v.Context).TotalSeconds;
        Pose At(PoseGoal g) => new(g.Layer, g.CellIdx, TravelAxis.Cross);
        // 等的那一单还要多久：等出库 = 把货取走；等入库 = 送到放下
        double? toPick = awaited.Segment == 1 ? Trip(Car(awaited), Car(awaited).Pose, awaited.Pickup, LoadState.Empty) + Service(MoveKind.PickUp) : 0;
        double? left = w.Code == TaskWait.Outbound ? toPick
            : toPick + Trip(Car(awaited), awaited.Segment == 1 ? At(awaited.Pickup) : Car(awaited).Pose, awaited.Dropoff, LoadState.Loaded) + Service(MoveKind.DropOff);
        double? arrive = blocked.Count > 0 ? 0 : comers.Select(x => Trip(Car(x), Car(x).Pose, x.Segment == 2 ? x.Dropoff : x.Pickup, x.Segment == 2 ? LoadState.Loaded : LoadState.Empty)).Min();
        double? detour = Trip(v, v.Pose, goal, LoadState.Loaded) + Trip(v, At(goal), j.Dropoff, LoadState.Loaded) - Trip(v, v.Pose, j.Dropoff, LoadState.Loaded);
        if (left is not double stay || arrive is null || detour is null) return null;
        return stay - arrive - detour > _cfg.Dispatch.YieldGainSeconds ? null : stay;
    }

    /// <summary>人工改终点：只改还没开始送的（待派车、驮着货等待、待人工）。返回不能改的原因，null = 已改</summary>
    public Task<string?> ChangeDropoffAsync(string jobId, PoseGoal goal, int now) => LockedAsync<string?>(async () =>
    {
        if (_store.Get(jobId) is not { Kind: IntentKind.Transport } j) return "作业不存在";
        if (j.Status is not (JobStatus.New or JobStatus.ManualRequired) && !(j.Status == JobStatus.PickedUp && _holding.ContainsKey(jobId))) return "作业正在执行，不能改终点";
        if (j.Dropoff.CellIdx == goal.CellIdx) return null;
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, j.Status, j.Status, now, x => x.Dropoff = goal).ConfigureAwait(false)) return "作业状态刚变化，请重试";
        IsDirty = true;
        AddAlarm($"[{now}] {jobId} 终点改为 {CodeOf(goal.CellIdx)}");
        return null;
    });

    /// <summary>这一格能不能当新终点：返回不能的原因，null = 能</summary>
    public async Task<string?> RejectNewDropoffAsync(JobRecord j, int cell)
    {
        if (_map.Cells[cell].Type != CellType.Cell) return "不是货位";
        if (_cfg.Layer.FreeParkingCells?.Values.Any(x => x.Contains(cell)) == true) return "是自由避让点，不能放货";
        if (j.Segment == 2 && _map.LayerOf(cell) != j.Dropoff.Layer) return "货已在车上，载货车不能换层，请选同一层的货位";
        if (cell == j.Dropoff.CellIdx) return "和现在的终点相同";
        if ((await _builder.CaptureAsync().ConfigureAwait(false)).LoadedCells?.Contains(cell) == true) return "已经有货";
        if (Volatile.Read(ref _planned)?.In.ContainsKey(cell) == true || _store.All().Any(x => x.JobId != j.JobId && x.Status is not (JobStatus.Completed or JobStatus.Cancelled) && x.Dropoff.CellIdx == cell)) return "已分配给别的入库任务";
        return null;
    }

    #endregion

    /// <summary>换新认领版本，同一台车重新提交当前段（段 1 = 到起点取货，段 2 = 送货）；旧请求、旧指令的结果从此不再作数。返回不能提交的原因，null = 已提交</summary>
    private async Task<string?> RestartSegmentAsync(JobRecord j, int now)
    {
        if (await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false) != ClaimCloseState.Closed) return "车的上一条路线还没收尾，请稍后再试";
        long cv = j.ClaimVersion + 1;
        string rid = JobRules.RequestIdOf(_siteId, j.JobId, j.Segment, cv);
        if (!await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Segment == 2 ? JobStatus.PickedUp : JobStatus.Claimed, now, x =>
            { x.ClaimVersion = cv; x.RequestId = rid; x.QueuedSinceTick = null; x.UnknownSinceTick = null; x.LostSinceTick = null; }).ConfigureAwait(false))
            return "作业状态刚变化，请重试";
        var cur = _store.Get(j.JobId)!;
        if (cur.Segment == 2) { await SubmitLoadedAsync(cur, now).ConfigureAwait(false); return null; }
        var snap = await BuildAsync().ConfigureAwait(false);
        var o = await SubmitAsync(new MoveRequest(_siteId, rid, cur.ClaimedBy!.Value, cur.JobId, 1, cur.Pickup, cur.Priority, cur.OrderTimeUtc,
            DispatchPurpose.JobEmpty, cur.Abortable, cv, snap.BuildId, snap.ConfigVersion, snap.Vehicles.First(x => x.RmsId == cur.ClaimedBy).Generation,
            new RemainingIntentSpec(cur.Dropoff, MoveKind.DropOff, "段1取货后段2卸货")), now).ConfigureAwait(false);
        if (o.Status != SubmitStatus.Rejected) return null;
        await ToManualAsync(_store.Get(j.JobId)!, now, "重做取货被内核拒绝：" + o.Reason).ConfigureAwait(false);
        return "内核拒绝：" + o.Reason;
    }

    #region 【章节12-Shk-策略模块】重启对账 / 孤儿 / 准入等待（ST-23 / §3.2）

    private readonly Dictionary<int, InOutTurn> _turns = new();   // 各层出入库轮到谁；只在内存，重启从头轮

    /// <summary>yzc: 【章节12-Shk-策略模块】快照 = 构造方快照 + 孤儿车冻结（孤儿请求车不派新单，等人工）。</summary>
    private async Task<StrategySnapshot> BuildAsync()
    {
        var s = await _builder.BuildAsync().ConfigureAwait(false) with { InOut = new SortedDictionary<int, InOutTurn>(_turns) };
        s = s with { Jobs = s.Jobs.Select(j => _gated.Contains(j.JobId) ? j with { PreconditionsMet = false } : _lead.TryGetValue(j.JobId, out var lead) ? j with { Priority = lead.Priority, OrderTimeUtc = lead.Order } : j)
            .Select(j => _putBack.Barred(j.JobId) is { } cars ? j with { Barred = cars } : j).ToList() };
        HashSet<int> held;
        lock (_diagLock) held = [.. _orphans, .. _byHand.Keys];
        if (held.Count == 0) return s;
        return s with { Vehicles = s.Vehicles.Select(v => held.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.ManualRequired } : v).ToList() };
    }

    // 正在做人工原地取放货的车 → 做完的拍（没做完为 int.MaxValue）。内核看它一直是空闲的，要等做完后重新报了空闲、带没带货说清楚了才派，见 ReleaseIdleVehiclesAsync
    private readonly Dictionary<int, int> _byHand = new();

    /// <summary>人工原地取货 / 放货：和派车互斥，有作业的车不做，做的期间不派它</summary>
    public async Task<VehicleServiceResult> ServiceByHandAsync(int rms, Func<Task<VehicleServiceResult>> service)
    {
        string? busy = await LockedAsync(() =>
        {
            string? why = _store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status)) is { } job ? $"车刚接了作业 {job.JobId}" : null;
            lock (_diagLock)
                if (_byHand.GetValueOrDefault(rms) == int.MaxValue) why = "车正在做上一次的原地取放货";
                else if (why is null) _byHand[rms] = int.MaxValue;
            return Task.FromResult(why);
        }).ConfigureAwait(false);
        if (busy is not null) return new VehicleServiceResult(false, busy);
        try { return await service().ConfigureAwait(false); }
        finally { lock (_diagLock) _byHand[rms] = _tick; }
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】重启对账（规格 §3.6 重启对账 / ST-23）。前提：网关已用同一持久日志构造（fence 先于入口恢复），内核恢复完成。
    ///      逐条活动认领按"作业存储 × 内核请求"两源对账，全部条件迁移、可重放：
    ///      Claimed+Accepted/Completed → 补标 Dispatched；Claimed+Queued → Queued；Claimed+NotFound（认领未提交）→ CloseClaim 后回池
    ///      （原 payload 依据已失效，不凭猜测重发）；Rejected/Cancelled/Ended → 按确定结果收尾；Closing → 继续关闭，不重发未登记段；
    ///      Dispatched/PickedUp+Completed → 不推进（路线完成≠作业完成，等业务取放证据）。
    ///      内核里有活跃请求却无对应活动认领（或车/段/版本不一致）→ 孤儿：冻结该车新派车并告警人工，不自动取消路线。
    /// </summary>
    private async Task<IReadOnlyList<string>> RecoverCoreAsync(int now)
    {
        var notes = new List<string>();
        var jobs = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null).ToList();
        foreach (var j in jobs)
        {
            var st = await _gateway.QueryRequestAsync(j.RequestId!).ConfigureAwait(false);
            switch (j.Status)
            {
                case JobStatus.Closing:
                    notes.Add($"恢复：{j.JobId} 关闭中，继续 CloseClaim（不重发未登记段）");
                    break;   // yzc: 交给 Reconcile 的 Closing 分支（同一路径，可重放）
                case JobStatus.Claimed:
                    if (st is RequestState.Accepted or RequestState.Completed or RequestState.Closing)   // yzc: 【章节12-Shk-策略模块】E-12：收尾中也说明内核已接收
                    { await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Claimed, JobStatus.Dispatched, now).ConfigureAwait(false); notes.Add($"恢复：{j.JobId} 补标 Dispatched"); }
                    else if (st == RequestState.Queued)
                    { await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Claimed, JobStatus.Queued, now, x => x.QueuedSinceTick = now).ConfigureAwait(false); notes.Add($"恢复：{j.JobId} 保留认领（Queued）"); }
                    else if (RequestProgressRules.IsConfirmedEnd(st) || st == RequestState.Ended)   // yzc: 【章节12-Shk-策略模块】E-12：含事件确认的 Failed
                    { await SettleDeadRequestAsync(j, now, $"恢复对账确定结果 {st}").ConfigureAwait(false); notes.Add($"恢复：{j.JobId} 按 {st} 收尾"); }
                    else
                    {
                        await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, "恢复：认领未提交（NotFound），关闭认领后回池").ConfigureAwait(false);
                        notes.Add($"恢复：{j.JobId} 认领未提交 → CloseClaim");
                    }
                    break;
                case JobStatus.Dispatched or JobStatus.PickedUp when st == RequestState.Completed:
                    notes.Add($"恢复：{j.JobId} 路线已完成，等业务取放证据推进阶段");
                    break;
            }
        }
        // ---- 孤儿：内核活跃请求无对应活动认领 ----
        var activeReq = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null)
            .ToDictionary(j => j.RequestId!, j => j.ClaimedBy, StringComparer.Ordinal);
        foreach (var v in (await _builder.BuildAsync().ConfigureAwait(false)).Vehicles)
        {
            bool live = v.RouteId is not null || (v.Blocks & (VehicleBlock.Pending | VehicleBlock.Continuation)) != 0;
            if (v.RequestId is null || !live) continue;
            if (activeReq.TryGetValue(v.RequestId, out var owner) && owner == v.RmsId) continue;
            if (_store.All().Any(j => j.ClaimedBy == v.RmsId && JobRules.IsActive(j.Status) && v.RequestId.StartsWith(HoldRequestPrefix(j), StringComparison.Ordinal))) continue;   // 正去小黑屋
            bool added;
            lock (_diagLock) added = _orphans.Add(v.RmsId);
            if (added)
            {
                AddAlarm($"[{now}] 车{v.RmsId} 孤儿请求 {v.RequestId}（无对应活动认领），冻结新派车，转人工（不自动取消路线）");
                notes.Add($"恢复：车{v.RmsId} 孤儿请求");
            }
        }
        _recovered = true;
        IsDirty = true;
        return notes;
    }

    /// <summary>
    /// 车已证明空闲却还被作业侧锁着的，每拍放开：① 孤儿车身上已没有任何请求 → 解除孤儿冻结；
    /// ② 没下发过取货指令的待人工作业（段 1、充电 / 移位）→ 关闭认领回池（充电 / 移位作废）。取货以后的不自动解绑，等人工；
    /// 顺带给车上有货却没有作业、托板没放下、货来历不明的车报警（这些车不派新任务，见 StrategySnapshotBuilder）
    /// </summary>
    private async Task ReleaseIdleVehiclesAsync(SiteSnapshot ks, int now)
    {
        int[] orphans;
        lock (_diagLock) orphans = _orphans.ToArray();
        var active = _store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).ToList();
        var manual = active.Where(j => j.Status == JobStatus.ManualRequired && j.Segment != 2).ToList();
        foreach (var v in ks.Vehicles.Where(v => v.IdleConfirmed && DispatchEligibility.IsIdle(v, ks.RunState)))
        {
            lock (_diagLock) if (_byHand.TryGetValue(v.RmsId, out int end) && now > end && now - end > 3) { _byHand.Remove(v.RmsId); _dirty = true; }   // 空闲证据 3 拍内有效，过了 3 拍还有就是做完后报的
            if (orphans.Contains(v.RmsId)) { ClearOrphan(v.RmsId); AddAlarm($"[{now}] 车{v.RmsId} 已空闲且没有未结束的请求，解除孤儿冻结"); }
            string? stray = active.Any(j => j.ClaimedBy == v.RmsId) ? null
                : v.Carrying == true ? "车上有货、没有对应作业"
                : v.Carrying is null ? "托板在上位，没有检测到货"
                : v.UnknownGoods ? "托板在低位、上方有货，但所在货位账上没有货" : null;
            if (stray is null) { if (_strayGoods.Remove(v.RmsId)) IsDirty = true; }   // 核对完了：车又能派
            else if (_strayGoods.Add(v.RmsId))
            {
                AddAlarm($"[{now}] 车{v.RmsId} 空闲，{stray}，不派新任务，请人工核对货物");
                await ManualCheckAsync(v.RmsId, $"车 {v.RmsId} 空闲，{stray}，不派新任务，请人工核对货物").ConfigureAwait(false);
            }
            foreach (var j in manual.Where(j => j.ClaimedBy == v.RmsId && (v.Carrying != true || j.Kind != IntentKind.Transport)))
                if (!await PickupSentAsync(j).ConfigureAwait(false) && await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, "待人工作业未取货、车已空闲").ConfigureAwait(false))
                {
                    IsDirty = true;
                    AddAlarm($"[{now}] {j.JobId} 待人工但未取货，车{v.RmsId} 已空闲：已与车解绑" + (j.Kind == IntentKind.Transport ? "并回池" : "并作废"));
                }
        }
    }

    /// <summary>当前步骤没法自动往下走（指令没做完、结果对不上）：转人工并报警（alarm = false 只在任务上提示），保留车和作业的绑定</summary>
    public Task HoldForManualAsync(string jobId, int now, string why, bool alarm = true) => LockedAsync(async () =>
    {
        if (_store.Get(jobId) is { } j && JobRules.IsActive(j.Status)) await ToManualAsync(j, now, why, alarm).ConfigureAwait(false);
        return true;
    });

    /// <summary>人工：重做当前步骤（车况由业务桥接先核对）。返回不能做的原因，null = 已重新提交</summary>
    public Task<string?> RedoStepAsync(string jobId, int now) => LockedAsync(async () =>
        _stop.IsCancellationRequested || _store.Get(jobId) is not { Status: JobStatus.ManualRequired, ClaimedBy: not null } j
            ? "作业不在待人工状态，或没有绑定车" : await RestartSegmentAsync(j, now).ConfigureAwait(false));

    /// <summary>人工：确认解绑。车可以接别的任务，作业仍待人工，之后由人取消或完成。返回不能做的原因，null = 已解绑</summary>
    public Task<string?> UnbindAsync(string jobId, int now) => LockedAsync<string?>(async () =>
    {
        if (_stop.IsCancellationRequested || _store.Get(jobId) is not { Status: JobStatus.ManualRequired, ClaimedBy: int rms } j) return "作业不在待人工状态，或没有绑定车";
        if (await _gateway.CloseClaimAsync(_siteId, jobId, j.ClaimVersion).ConfigureAwait(false) != ClaimCloseState.Closed) return "车的上一条路线还没收尾，请等车停稳，或先登记车的位置";
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.ManualRequired, JobStatus.ManualRequired, now, x => { x.ClaimedBy = null; x.RequestId = null; }).ConfigureAwait(false)) return "作业状态刚变化，请重试";
        _refused.Remove(jobId);
        IsDirty = true;
        AddAlarm($"[{now}] {jobId} 人工确认与车{rms} 解绑");
        return null;
    });

    /// <summary>人工：把已解绑的待人工作业重新绑到车上（车况由业务桥接先核对），绑定后还要人点重发。返回不能做的原因，null = 已绑定</summary>
    public Task<string?> RebindAsync(string jobId, int rms, int now) => LockedAsync<string?>(async () =>
    {
        if (_stop.IsCancellationRequested || _store.Get(jobId) is not { Status: JobStatus.ManualRequired, ClaimedBy: null } j) return "作业不在待人工状态，或已经绑定了车";
        if (_store.All().FirstOrDefault(x => x.ClaimedBy == rms && JobRules.IsActive(x.Status)) is { } other) return $"车 {rms} 正在做 {other.JobId}";
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.ManualRequired, JobStatus.ManualRequired, now, x => { x.ClaimVersion = j.ClaimVersion + 1; x.ClaimedBy = rms; }).ConfigureAwait(false)) return "作业状态刚变化，请重试";
        IsDirty = true;
        AddAlarm($"[{now}] {jobId} 人工重新绑定车{rms}");
        return null;
    });

    private readonly HashSet<int> _strayGoods = new();   // 车上有货却没有作业、已告警的车

    /// <summary>yzc: 【章节12-Shk-策略模块】人工处置孤儿车后解除冻结。</summary>
    public void ClearOrphan(int rmsId) { lock (_diagLock) { if (_orphans.Remove(rmsId)) _dirty = true; } }   // shk：人工清孤儿走轻量诊断锁【迁移方案§5-C-3】

    /// <summary>yzc: 【章节12-Shk-策略模块】准入长期等待告警（§3.2 AdmissionWaitExceeded）：只报警，不靠 aging 偷改优先级；同一作业离开 New 前只报一次。</summary>
    private void CheckAdmissionWait(StrategySnapshot snap, AssignmentResult result)
    {
        var newIds = snap.Jobs.Where(j => j.Status == JobStatus.New && j.Segment == 1).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _newSince.Keys.Where(k => !newIds.Contains(k)).ToList()) { _newSince.Remove(id); _admissionAlarmed.Remove(id); _lastSkip.Remove(id); }
        foreach (var id in newIds) _newSince.TryAdd(id, snap.NowTick);
        // 本轮没看到的单只是在排队等车：不留旧原因，也不逐单告警（几百上千单排队时会刷屏）
        _lastSkip.Clear();
        foreach (var sk in result.Skipped) _lastSkip[sk.JobId] = sk;
        AlarmAdmissionWait(snap.NowTick);
    }

    // yzc: 【章节12-Shk-策略模块】作业最近一次跳过原因（告警文案用）
    private readonly Dictionary<string, SkippedJob> _lastSkip = new(StringComparer.Ordinal);

    /// <summary>yzc: 【章节12-Shk-策略模块】每拍检查（不依赖派车轮：任务池"已确定不可行"时不会再置脏开轮，告警仍须按时发出）。</summary>
    private void AlarmAdmissionWait(int now)
    {
        var late = new List<(string Id, int Waited, SkippedJob Skip)>();
        foreach (var (id, since) in _newSince)
        {
            if (now - since < _cfg.Dispatch.AdmissionWaitLimitTicks || !_lastSkip.TryGetValue(id, out var sk) || sk.Reason is SkipReason.NotSelected or SkipReason.NoCandidateVehicle or SkipReason.LayerFull or SkipReason.PreconditionNotMet) continue;
            var cur = _store.Get(id);
            if (cur is null || cur.Status != JobStatus.New) continue;
            if (_admissionAlarmed.Add(id)) late.Add((id, now - since, sk));
        }
        // 任务多时一台车被挡住就会让几百单同时派不出：同一原因只报一条
        foreach (var g in late.GroupBy(x => x.Skip.Reason))
        {
            var x = g.First();
            AddAlarm($"[{now}] AdmissionWaitExceeded {x.Id}{(g.Count() > 1 ? $" 等 {g.Count()} 单" : "")} 已等待 {x.Waited} 拍（{g.Key}{(x.Skip.Detail is null ? "" : " " + x.Skip.Detail)}），优先级不变");
        }
    }

    #endregion

    #region 业务阶段推进（由业务层调用）

    /// <summary>yzc: 业务确认取货完成 → 对同一认领车提交段2（Purpose=JobLoaded，RequestId 换段号，OrderTimeUtc 不变；不重新匹配）。待人工的作业由人确认取货完成后也走这里</summary>
    private async Task<SubmitOutcome> ConfirmPickupCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId) ?? throw new ArgumentException(jobId);
        string rid = JobRules.RequestIdOf(_siteId, jobId, 2, j.ClaimVersion);
        if (j.Segment != 1 || j.Status is not (JobStatus.Dispatched or JobStatus.ManualRequired)
            || !await _store.TransitionAsync(jobId, j.ClaimVersion, j.Status, JobStatus.PickedUp, now, x => { x.Segment = 2; x.RequestId = rid; }).ConfigureAwait(false))
            return new SubmitOutcome(SubmitStatus.Rejected, $"状态不符：{j.Status}");
        PortUsed(j.Pickup);
        return await SubmitLoadedAsync(_store.Get(jobId)!, now).ConfigureAwait(false);
    }

    /// <summary>提交送货段（作业已是 PickedUp、段 2，请求号已定）</summary>
    private async Task<SubmitOutcome> SubmitLoadedAsync(JobRecord j, int now)
    {
        string jobId = j.JobId, rid = j.RequestId!;
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        if ((DropWait(j, ks.LoadedCells ?? new HashSet<int>()) ?? PortWait(j, ks) ?? RefusedWait(j, ks)) is { } wait)
        {
            _holding[jobId] = 0;   // 请求先不提交，下一拍起由 RefreshWaitsAsync 送去小黑屋、等能放了再送
            return new SubmitOutcome(SubmitStatus.Queued, Describe(wait));
        }
        await ClearLaneAsync(jobId, j.Dropoff.CellIdx, new HashSet<int> { j.ClaimedBy!.Value }, now).ConfigureAwait(false);
        var snap = await BuildAsync().ConfigureAwait(false);
        var v = snap.Vehicles.First(x => x.RmsId == j.ClaimedBy);
        // yzc: 段2 是新 RequestId，携带本车最新代次
        var req = new MoveRequest(_siteId, rid, v.RmsId, jobId, 2, j.Dropoff, j.Priority, j.OrderTimeUtc, DispatchPurpose.JobLoaded, false,
            j.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, MoveKind.DropOff, "卸货"));
        _requests[rid] = req;
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        if (o.Status == SubmitStatus.Rejected)
        {
            // yzc: 段1已取货的作业不因段2拒绝自动回 New，也不转人工。没有路、会互相堵死的，去空货位等原因没了再送；其余的（车故障、正在取消上一条路线、写库出错）
            // 下一拍对账按“请求已终止”处理：车一空闲、车况核对得上就再提交，对不上才转人工
            TaskWait? w = o.NoPath ? new TaskWait(TaskWait.NoRoute, j.Dropoff.CellIdx) : o.BlockedBy is int by ? new TaskWait(TaskWait.PortCar, j.Dropoff.CellIdx, RmsId: by) : null;
            if (_refused.GetValueOrDefault(jobId).Reason != o.Reason) AddAlarm($"[{now}] {jobId} 段2被拒（{o.Reason}），{(w is null ? "车能动了就再提交" : Describe(w))}");   // 同一个原因只记一次
            _refused[jobId] = (o.Reason, j.Dropoff.CellIdx, w);
            if (w is not null) _holding[jobId] = 0;
        }
        else _refused.Remove(jobId);
        if (o.Status == SubmitStatus.Unknown)
            await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.PickedUp, JobStatus.PickedUp, now, x => x.UnknownSinceTick = now).ConfigureAwait(false);
        return o;
    }

    /// <summary>yzc: 业务确认卸货完成 → 作业完成 + 关闭认领（fence 防迟到段）。</summary>
    private async Task ConfirmDropoffCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId) ?? throw new ArgumentException(jobId);
        _refused.Remove(jobId);
        PortUsed(j.Dropoff);   // 先作废这个站台以前的检测结果，再结束作业，排在后面的车不会凭旧结果进去
        if (await _store.CompleteAsync(jobId, j.ClaimVersion, now).ConfigureAwait(false)) await _gateway.CloseClaimAsync(_siteId, jobId, j.ClaimVersion).ConfigureAwait(false);
        IsDirty = true;
    }

    /// <summary>yzc: 车到达充电位（业务/适配层确认 ChargingStart）。</summary>
    private async Task ConfirmChargingStartedCoreAsync(string jobId, int now)
    {
        if (_store.Get(jobId) is { ClaimedBy: int rms } j
            && await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.Dispatched, JobStatus.InService, now).ConfigureAwait(false))
            await RecordChargeAsync(_store.ChargeStartedAsync(j, _builder.SocOf(rms)), jobId, now).ConfigureAwait(false);
    }

    /// <summary>充电记录只供统计：写失败只告警，不影响充电与调度</summary>
    private async Task RecordChargeAsync(Task write, string jobId, int now)
    {
        try { await write.ConfigureAwait(false); }
        catch (Exception ex) { AddAlarm($"[{now}] 充电记录没写上（{jobId}）：{ex.GetBaseException().Message}"); }
    }

    /// <summary>记录每辆车从何时起空闲：内核侧空闲可派且无活动认领；一旦有认领 / 路线就清掉重新计时</summary>
    private void TrackIdle(SiteSnapshot ks)
    {
        var claimed = _store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).Select(j => j.ClaimedBy!.Value).ToHashSet();
        var idle = StrategySnapshotBuilder.IdleVehicleIds(ks).Where(r => !claimed.Contains(r)).ToHashSet();
        foreach (var r in _idleSince.Keys.Where(r => !idle.Contains(r)).ToList()) _idleSince.Remove(r);
        var now = _nowUtc();
        foreach (var r in idle) _idleSince.TryAdd(r, now);
    }

    /// <summary>可让出的充电作业：已到桩充电中、不是强制充满、电量已达工作电量</summary>
    private IEnumerable<JobRecord> InterruptibleCharging() => _store.All().Where(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService
        && j.ClaimedBy is int r && !JobRules.IsFullChargeJob(j.JobId) && _builder.SocOf(r) >= _cfg.Charging.WorkSoc);

    /// <summary>可让出的移位：空闲车让位、离桩途中接到新单就直接去做，不必先到停点</summary>
    private IEnumerable<JobRecord> InterruptibleMoves() => _store.All().Where(j => (IsYieldJob(j) || IsParkJob(j)) && j.Status == JobStatus.Dispatched && j.ClaimedBy is not null);

    /// <summary>派车用快照：可让出的充电车、移位车按空闲呈现；停在待派任务通道里、能让开的空闲车不算挡路（派出后先让它走，见 ClearLaneAsync）</summary>
    private StrategySnapshot ForDispatch(StrategySnapshot snap)
    {
        snap = WithInterruptibleCharging(snap);
        var moving = InterruptibleMoves().Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        if (moving.Count > 0) snap = snap with { Vehicles = snap.Vehicles.Select(v => v.ActiveClaimJobId is { } id && moving.Contains(id) && v is { State: VehicleState.Working, Blocks: VehicleBlock.None }
            ? v with { State = VehicleState.Idle, RouteId = null, ActiveClaimJobId = null, ActivePurpose = null } : v).ToList() };
        if (!_cfg.Dispatch.YieldIdleBlockers) return snap;
        var lanes = snap.Jobs.Where(j => j.Status == JobStatus.New && j.PreconditionsMet).SelectMany(j => LaneCells(j.Pickup.CellIdx).Concat(LaneCells(j.Dropoff.CellIdx))).ToHashSet();
        var aside = snap.Vehicles.Where(v => lanes.Contains(v.Pose.CellIdx) && CanMoveAside(v)).Select(v => v.RmsId).ToHashSet();
        return aside.Count == 0 ? snap : snap with { Occupancy = snap.Occupancy.Where(o => !aside.Contains(o.RmsId) || o.To != Tick.Forever).ToList() };
    }

    // 移位途中被新单叫走的旧认领：等内核不再走它的路线了再关闭（先关会把车叫停，新单反而提交不上）
    private readonly List<(string JobId, long ClaimVersion, string RequestId)> _closeLater = new();

    private async Task CloseReplacedClaimsAsync()
    {
        if (_closeLater.Count == 0) return;
        var states = await _gateway.QueryRequestsAsync(_closeLater.Select(x => x.RequestId)).ConfigureAwait(false);
        foreach (var x in _closeLater.Where(x => states[x.RequestId] is not (RequestState.Accepted or RequestState.Queued or RequestState.Closing)).ToList())
            if (await _gateway.CloseClaimAsync(_siteId, x.JobId, x.ClaimVersion).ConfigureAwait(false) == ClaimCloseState.Closed) _closeLater.Remove(x);
    }

    /// <summary>选车用快照：可让出的充电车按"无活动认领"呈现（只影响选车；真正认领前由 YieldChargingAsync 结束充电）</summary>
    private StrategySnapshot WithInterruptibleCharging(StrategySnapshot snap)
    {
        var ids = InterruptibleCharging().Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        return ids.Count == 0 ? snap : snap with { Vehicles = snap.Vehicles.Select(v => v.ActiveClaimJobId is { } id && ids.Contains(id)
            ? v with { ActiveClaimJobId = null, ActivePurpose = null } : v).ToList() };
    }

    /// <summary>车被作业叫走：结束它的闲时充电（作废、不计充电次数）或让位移动。手上没有这类作业直接返回 true；不可让出返回 false</summary>
    private async Task<bool> YieldChargingAsync(int rms, int now, string forJob, List<string> notes)
    {
        if (InterruptibleMoves().FirstOrDefault(x => x.ClaimedBy == rms) is { } move)
        {
            if (!await _store.ReleaseToPoolAsync(move.JobId, move.ClaimVersion, now, $"被 {forJob} 叫走").ConfigureAwait(false)) return false;
            _closeLater.Add((move.JobId, move.ClaimVersion, move.RequestId!));
            notes.Add($"车{rms} 不再去停点（{move.JobId}），直接去做 {forJob}");
            return true;
        }
        var j = _store.All().FirstOrDefault(x => x.ClaimedBy == rms && x.Kind == IntentKind.Charging && JobRules.IsActive(x.Status));
        if (j is null) return true;
        if (!InterruptibleCharging().Any(x => x.JobId == j.JobId)
            || !await _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, $"被 {forJob} 叫走").ConfigureAwait(false))
        {
            notes.Add($"{forJob}→车{rms} 充电作业 {j.JobId} 不能让出，本行作废");
            return false;
        }
        await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
        notes.Add($"车{rms} 结束闲时充电（{j.JobId}），去做 {forJob}");
        return true;
    }

    /// <summary>
    /// 充电评估（独立周期 EvalPeriodSeconds，不在派车轮里）：结束充电 → 告警 → 按档位派车去充 → 满电空闲车离桩。
    /// 场地非运行、重启对账未完成时不评估。
    /// </summary>
    private async Task ChargingRoundAsync()
    {
        var c = _cfg.Charging;
        if (!c.Enabled || !_recovered) return;
        var nowUtc = _nowUtc();
        if (nowUtc < _chargeNextEvalUtc) return;
        _chargeNextEvalUtc = nowUtc.AddSeconds(c.EvalPeriodSeconds);
        var snap = await BuildAsync().ConfigureAwait(false);
        if (snap.RunState != SiteRunState.Running) return;

        var notes = new List<string>();
        var submits = new List<(string, int, SubmitStatus, string)>();
        var planner = PlannerFor(snap);
        var forceFull = _chargeCounts.Where(x => c.ForceFullEvery > 0 && x.Value >= c.ForceFullEvery).Select(x => x.Key).ToHashSet();
        var charging = _store.All().Where(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService && j.ClaimedBy is not null).ToList();
        foreach (var id in _chargeSince.Keys.Except(charging.Select(j => j.JobId)).ToList()) _chargeSince.Remove(id);
        foreach (var j in charging) _chargeSince.TryAdd(j.JobId, nowUtc);
        // 充电中的车被遥控开走：车停稳、位置已确认，却不在桩上，电量充不满就永远不会结束，这里作废；下一次评估再按电量决定去不去充
        foreach (var j in charging)
        {
            if (snap.Vehicles.FirstOrDefault(x => x.RmsId == j.ClaimedBy) is not { RouteId: null, State: VehicleState.Idle or VehicleState.Working } v
                || (v.Pose.Layer, v.Pose.CellIdx) == (j.Pickup.Layer, j.Pickup.CellIdx)) continue;
            string why = $"车{v.RmsId} 没充完就离开了充电位 {j.ChargerCode}";
            await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, snap.NowTick, why).ConfigureAwait(false);
            AddAlarm($"[{snap.NowTick}] {why}，充电作业 {j.JobId} 已自动作废");
        }
        // 人工结束充电的车一直按"刚建议过"算：只压闲时充电，低电量照样去充。没能离桩、还停在桩上的不算，接着充
        var chargers = snap.Chargers.Select(ch => ch.CellIdx).ToHashSet();
        var lastAdvice = new Dictionary<int, int>(_lastAdvice);
        foreach (var v in snap.Vehicles.Where(v => _noIdleCharge.Contains(v.RmsId) && !chargers.Contains(v.Pose.CellIdx))) lastAdvice[v.RmsId] = snap.NowTick;
        var advices = _charging.Advise(snap, planner, new ChargingMemory(lastAdvice, _lastUnreachable, _idleSince, forceFull,
            charging.GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => _chargeSince[g.First().JobId])));
        CheckChargeStall(nowUtc, snap.NowTick);
        foreach (var a in advices)
        {
            switch (a.Level)
            {
                case ChargingLevel.EndCharging:
                    await EndChargingAsync(a.RmsId, snap.NowTick, notes).ConfigureAwait(false);
                    break;
                case ChargingLevel.EnergyRisk:
                case ChargingLevel.Unreachable:
                case ChargingLevel.EnergyUnknown:
                    _lastUnreachable[a.RmsId] = snap.NowTick;
                    AddAlarm($"[{snap.NowTick}] 车{a.RmsId} {a.Level}：{a.Reason}");
                    break;
            }
        }
        var locked = snap.Vehicles.Where(v => v.ActiveClaimJobId is not null || v.RouteId is not null || v.Blocks != VehicleBlock.None || JammedIdle(v.RmsId))
            .Select(v => v.RmsId).ToHashSet();
        var go = advices.Where(a => a.Level is ChargingLevel.MustCharge or ChargingLevel.ShouldCharge && a.ChargerCode is not null).ToDictionary(a => a.RmsId);
        foreach (var m in IntentArbiter.Arbitrate(go.Values.Select(a => new IntentCandidate(a.RmsId,
                     a.Level == ChargingLevel.MustCharge ? IntentSource.MustCharge : IntentSource.ShouldCharge, a.ChargerCode!, $"CHG@{snap.NowTick}")), locked))
            await StartChargingAsync(snap, m.RmsId, m.Key, m.Source == IntentSource.MustCharge, go[m.RmsId].FullCharge, submits, notes).ConfigureAwait(false);

        foreach (var a in advices.Where(a => a.Level == ChargingLevel.SwapOut && !JammedIdle(a.RmsId) || a.Level == ChargingLevel.LeaveCharger && !locked.Contains(a.RmsId)))
            await LeaveChargerAsync(snap, a.RmsId, a.Level == ChargingLevel.SwapOut ? "换桩让位" : "满电离桩", a.Reason, submits, notes).ConfigureAwait(false);
        if (submits.Count > 0 || notes.Count > 0)
            AddReport(new RoundReport(snap.NowTick, null, null, advices, submits, notes));
    }

    /// <summary>充电中电量长时间没变化：告警一次（电量变化后重新计时）</summary>
    private void CheckChargeStall(DateTime nowUtc, int nowTick)
    {
        double limit = _cfg.Charging.StallAlarmMinutes;
        if (limit <= 0) return;
        var active = _store.All().Where(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService && j.ClaimedBy is not null)
            .GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => g.First().JobId);
        foreach (var r in _chargeProgress.Keys.Where(r => !active.ContainsKey(r)).ToList()) _chargeProgress.Remove(r);
        foreach (var (rms, jobId) in active)
        {
            if (_builder.SocOf(rms) is not double soc) continue;
            if (!_chargeProgress.TryGetValue(rms, out var p) || p.JobId != jobId || p.Soc != soc) { _chargeProgress[rms] = (jobId, soc, nowUtc, false); continue; }
            if (p.Alarmed || (nowUtc - p.SinceUtc).TotalMinutes < limit) continue;
            _chargeProgress[rms] = p with { Alarmed = true };
            AddAlarm($"[{nowTick}] 车{rms} 充电异常：电量停在 {soc:F0}% 已 {(nowUtc - p.SinceUtc).TotalMinutes:F0} 分钟（{jobId}），请检查充电桩与车辆");
        }
    }

    /// <summary>最近一轮没派出、现在仍在池中的单</summary>
    private IEnumerable<(JobRecord Job, SkippedJob Skip)> WaitingJobs()
    {
        foreach (var (id, skip) in _lastSkip)
            if (_store.Get(id) is { Status: JobStatus.New } j) yield return (j, skip);
    }

    /// <summary>
    /// 空闲占位车让位（每拍，派车轮之后）。挡住别的车时由内核当场叫它让（JamResolver），这里只管派车才知道的两种：
    /// ① 待派任务的起终点被空闲车占住、占位车自己又没接这单；任务所有车都到不了，而起终点所在巷道里停着空闲车；
    /// ② 主动离开：空闲车停在层间线、站台、轨道或禁停格上（放完货没有新单也不去充电），不等别人来撵。选不出点不告警。
    /// 同一台车为同一单只让一次；没让成的，场上变了再试。
    /// 只移动确认空闲、无认领、不在充电桩上的车，停点由内核按代价选（EvasionService.RankSpots）；故障 / 收尾中 / 待人工的占位车只告警，不自动移动。
    /// </summary>
    private async Task YieldIdleBlockersAsync(SiteSnapshot ks, int now, StrategySnapshot? round)
    {
        var d = _cfg.Dispatch;
        if (!d.YieldIdleBlockers || !_recovered || ks.RunState != SiteRunState.Running) return;
        var claimed = _store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).Select(j => j.ClaimedBy!.Value).ToHashSet();
        var idle = StrategySnapshotBuilder.IdleVehicleIds(ks).Where(r => !claimed.Contains(r)).ToHashSet();
        var want = new Dictionary<int, string>();   // 车号 → 原因（先到先得）
        var leaving = new HashSet<int>();           // 主动离开的车

        var waiting = WaitingJobs().OrderByDescending(w => w.Job.Priority).ThenBy(w => w.Job.OrderTimeUtc).ThenBy(w => w.Job.JobId, StringComparer.Ordinal).ToList();
        // 还有一轮没算：先让占位车有机会自己接单；刚提交完一轮而计算期间又有变化时，只移那轮里已经参与过选车的车
        var had = IsDirty ? round?.Vehicles.Where(DispatchEligibility.IsCandidate).Select(v => v.RmsId).ToHashSet() : null;
        if (!IsDirty || had is not null)
            foreach (var (job, skip) in waiting)
            {
                foreach (int cell in new[] { job.Pickup.CellIdx, job.Dropoff.CellIdx })
                    foreach (int r in StrategySnapshotBuilder.HoldersOf(ks, cell))
                    {
                        if (idle.Contains(r) && had?.Contains(r) != false) want.TryAdd(r, $"{job.JobId} 的{(cell == job.Pickup.CellIdx ? "起点" : "终点")}被它占住");
                    }
                if (skip.Reason is not (SkipReason.Infeasible or SkipReason.EndpointOccupied)) continue;
                var lane = LaneCells(job.Pickup.CellIdx).Union(LaneCells(job.Dropoff.CellIdx)).ToHashSet();
                foreach (var v in ks.Vehicles.Where(v => idle.Contains(v.RmsId) && had?.Contains(v.RmsId) != false && lane.Contains(v.LastConfirmed.CellIdx)))
                    want.TryAdd(v.RmsId, $"{job.JobId} 的巷道里停着它");
            }
        // 堵死过别的单的空闲车：当时让不开的，场上变了再叫它让
        foreach (var job in _store.All().Where(j => j.Status == JobStatus.New))
            if (_putBack.BlockedBy(job.JobId) is int r && idle.Contains(r)) want.TryAdd(r, $"{job.JobId} 去取货的路被它堵住");
        if (!IsDirty || had is not null)
            foreach (var v in ks.Vehicles.Where(v => idle.Contains(v.RmsId) && had?.Contains(v.RmsId) != false && !_traffic.Reserved.Contains(v.LastConfirmed.CellIdx)
                && (_map.Cells[v.LastConfirmed.CellIdx].Type is not (CellType.Cell or CellType.Charger) || _map.Cells[v.LastConfirmed.CellIdx].NoStop)))
                if (want.TryAdd(v.RmsId, OnTrack)) leaving.Add(v.RmsId);

        foreach (var k in _yielded.Keys.Where(k => k.Why != OnTrack && _store.Get(k.Why.Split(' ')[0]) is not { Status: JobStatus.New }).ToList()) _yielded.Remove(k);
        foreach (var (r, why) in want.ToList())
            if (_yielded.TryGetValue((r, why), out var at) && (at is null || at == LayerScene(ks, r))) want.Remove(r);
        if (want.Count == 0) return;

        var snap = await BuildAsync().ConfigureAwait(false);
        foreach (var (r, why) in want.OrderBy(x => x.Key))
        {
            var v = snap.Vehicles.FirstOrDefault(x => x.RmsId == r);
            if (v is null || !DispatchEligibility.IsCandidate(v) || _map.Cells[v.Pose.CellIdx].Type == CellType.Charger) continue;   // 已有任务 / 去充电的车自己会离开；桩上的车归充电管
            if (!CanMoveAside(v)) { AlarmCannotYield(v, why, "电量太低不能动", now); continue; }
            // 低电量又挡路：先去充电；充电评估说现在没有桩，才短距离挪开
            if (_cfg.Charging.Enabled && _builder.SocOf(r) < _cfg.Charging.ProtectSoc && !(_lastUnreachable.TryGetValue(r, out int t) && now - t < _cfg.Charging.CooldownTicks)) continue;
            // 停在通道里的要让出整条通道
            bool gone = await MoveAsideAsync(snap, v, why, leaving.Contains(r) ? null : LaneCells(v.Pose.CellIdx).ToHashSet(), now).ConfigureAwait(false);
            _yielded[(r, why)] = gone && why != OnTrack ? null : LayerScene(ks, r);
        }
    }

    private const string OnTrack = "停在轨道 / 站台上";

    /// <summary>这台车所在层的样子：各车的位置和状态、货、任务占用。没变就不用再找一次停点</summary>
    private int LayerScene(SiteSnapshot ks, int rms)
    {
        var h = new HashCode();
        int layer = ks.Vehicles.First(v => v.RmsId == rms).LastConfirmed.Layer;
        foreach (var v in ks.Vehicles.Where(v => v.LastConfirmed.Layer == layer)) h.Add((v.RmsId, v.LastConfirmed.CellIdx, v.State));
        h.Add((ks.LoadedCells, _traffic));
        return h.ToHashCode();
    }

    /// <summary>电量低于关机保护线，不能再叫它动</summary>
    private bool TooLowToMove(int rms) => _cfg.Charging.Enabled && _builder.SocOf(rms) < _cfg.Charging.ShutdownSoc;

    /// <summary>能自己让开的空闲车：没有任务、不在桩上、电量够动</summary>
    private bool CanMoveAside(StrategyVehicle v) => DispatchEligibility.IsCandidate(v) && _map.Cells[v.Pose.CellIdx].Type != CellType.Charger && !TooLowToMove(v.RmsId);

    /// <summary>提前清通道：来车提交路线之前，先让它要去的通道里没有任务的空闲车离开，两台车同时走。选不出点不拦派车，之后照常排队、让位、报警</summary>
    private async Task ClearLaneAsync(string jobId, int cell, IReadOnlySet<int> chosen, int now)
    {
        var lane = LaneCells(cell).ToList();
        if (!_cfg.Dispatch.YieldIdleBlockers || lane.Count == 0) return;
        var snap = await BuildAsync().ConfigureAwait(false);
        var cars = snap.Vehicles.Where(v => !chosen.Contains(v.RmsId) && lane.Contains(v.Pose.CellIdx) && CanMoveAside(v)).OrderBy(v => Math.Min(lane.IndexOf(v.Pose.CellIdx), lane.Count - 1 - lane.IndexOf(v.Pose.CellIdx))).ToList();
        if (cars.Count == 0) return;
        await SendTrafficPlanAsync().ConfigureAwait(false);   // 刚认领的单也算进去，停点不会又选到它的通道里
        foreach (var v in cars) await MoveAsideAsync(snap, v, $"停在 {jobId} 的通道里", lane.ToHashSet(), now).ConfigureAwait(false);
    }

    /// <summary>让空闲车离开：请内核选停点并提交，返回走没走成。avoid = 要让出来的格，null = 主动离开（选不出点不告警）</summary>
    private async Task<bool> MoveAsideAsync(StrategySnapshot snap, StrategyVehicle v, string why, IReadOnlySet<int>? avoid, int now)
    {
        if (await ParkingGoalAsync(v.RmsId, avoid: avoid).ConfigureAwait(false) is not { } goal)
        {
            if (avoid is not null) AlarmCannotYield(v, why, "没有能停的点", now);
            return false;
        }
        string id = $"{YieldJobPrefix}{v.RmsId}-{JobStamp}-{++_parkSeq}";
        if (await StartIdleMoveAsync(snap, v, id, goal, DispatchPurpose.Relocation, "让位").ConfigureAwait(false) is not { } o) return false;
        if (o.Status == SubmitStatus.Queued && _store.Get(id) is { Status: JobStatus.Queued } q)
        {
            // 内核暂时规划不出来（还有别的车挡着）：立即撤回，不占着认领
            await _gateway.CancelRequestAsync(q.RequestId!).ConfigureAwait(false);
            await CloseAndReleaseAsync(q.JobId, q.ClaimVersion, now, "让位路线暂不可行，撤回").ConfigureAwait(false);
            if (avoid is not null) AlarmCannotYield(v, why, "当前规划不出让位路线", now);
            return false;
        }
        AddAlarm($"[{now}] 让位：车{v.RmsId} {why}，移到格 {goal.CellIdx}：{o.Status}{(o.Status == SubmitStatus.Rejected ? " " + o.Reason : "")}");
        return o.Status != SubmitStatus.Rejected;
    }

    private const int StatsSeconds = 60, StatsDays = 14, JudgeHours = 1;
    // 统计在后台写库、分析，不占执行器锁；同一时间只有一个，下面这些字段只有它用
    private Task _statsTask = Task.CompletedTask;
    private RoadSegments? _segments;
    private Dictionary<int, bool> _oneWay = new();                       // 启用着的单向路段 → 是不是格号变大的方向
    private readonly Dictionary<int, string> _stopped = new();           // 本次运行里自动停用的单向路段 → 起点>终点
    private DateTime _statsNextUtc = DateTime.MinValue, _judgeNextUtc = DateTime.MinValue;
    private readonly HashSet<(DateTime, int)> _suggested = new();        // 今天已经建议过的路段

    private void StartEvasionStats()
    {
        var now = _nowUtc();
        if (!_recovered || now < _statsNextUtc || !_statsTask.IsCompleted) return;
        _statsNextUtc = now.AddSeconds(StatsSeconds);
        _statsTask = Task.Run(() => EvasionStatsAsync(now));
    }

    /// <summary>避让统计每分钟落库；每小时看一次近两周的数据：给出软单向、预留货位建议，已启用的单向效果变差就停用</summary>
    private async Task EvasionStatsAsync(DateTime now)
    {
        var day = now.ToLocalTime().Date;
        try
        {
            if (_segments is null)
            {
                _segments = new RoadSegments(_map, new SpotMap(_map));
                foreach (var (from, to) in OneWay)
                    if (from != to && _segments.Of(from) == _segments.Of(to) && _segments.CanBeOneWay(_segments.Of(from))) _oneWay[_segments.Of(from)] = to > from;
                    else AddAlarm($"软单向 {CodeOf(from)}>{CodeOf(to)} 不能启用：两格要在同一段直轨道里，两头都通");
                await _gateway.SetOneWayAsync(_oneWay).ConfigureAwait(false);
            }
            var stats = await _gateway.DrainEvasionStatsAsync().ConfigureAwait(false);
            if (stats.Count > 0) await _store.AddEvasionStatsAsync(day, stats.Select(s => DayRow(day, s)).ToList()).ConfigureAwait(false);
            if (now < _judgeNextUtc) return;
            _judgeNextUtc = now.AddHours(JudgeHours);
            await AdviseAsync(day).ConfigureAwait(false);
        }
        catch (Exception ex) { AddAlarm($"避让统计没写上或没读出来：{ex.GetBaseException().Message}"); }   // 只供分析，不影响调度
    }

    /// <summary>看近两周的数据给建议：写进当天的统计行（避让热点页面显示），每个路段每天最多报一次警</summary>
    private async Task AdviseAsync(DateTime day)
    {
        var rows = await _store.LoadEvasionStatsAsync(day.AddDays(-StatsDays)).ConfigureAwait(false);
        double cell = _models.Values.First().GetDuration(new MoveAction(MoveKind.MoveStraight), new MotionContext(TravelAxis.Main, HeightState.Low, LoadState.Empty, false, 1)).TotalSeconds;
        var (suggest, stop) = SegmentAdvisor.OneWay(rows, s => _segments!.DetourCells(s) * cell, _oneWay);
        string Way(SegmentAdvisor.Verdict v) { var c = _segments!.CellsOf(v.Segment); return v.Forward ? $"{CodeOf(c[0])}>{CodeOf(c[^1])}" : $"{CodeOf(c[^1])}>{CodeOf(c[0])}"; }
        var texts = new List<(int Segment, string Text)>();
        foreach (var v in stop)
        {
            _oneWay.Remove(v.Segment);
            _stopped[v.Segment] = Way(v);
            texts.Add((v.Segment, $"软单向 {Way(v)} 启用后更差（每天耽误 {v.Before:F0} → {v.After:F0} 秒），已自动停用，请从配置 Kernel:Evasion:OneWay 里删掉"));
        }
        if (stop.Count > 0) await _gateway.SetOneWayAsync(_oneWay).ConfigureAwait(false);
        var advice = _stopped.ToDictionary(x => x.Key, x => new List<string> { "stopped:" + x.Value });
        foreach (var v in suggest.Where(v => !_stopped.ContainsKey(v.Segment)))
        {
            advice[v.Segment] = ["oneWay:" + Way(v)];
            texts.Add((v.Segment, $"建议把路段设成单向 {Way(v)}：每天因相向退让耽误 {v.Before:F0} 秒，绕行只多走 {v.After:F0} 秒。确认后写进配置 Kernel:Evasion:OneWay，重启内核生效"));
        }
        // 相邻的几个路段会指向同一个通道口，后面的换下一个
        var taken = _cfg.Layer.FreeParkingCells?.Values.SelectMany(x => x).ToHashSet() ?? new HashSet<int>();
        foreach (var (segment, delay) in SegmentAdvisor.Reserve(rows, (_map.Evasion ?? new EvasionConfig()).ReserveDelaySeconds).OrderByDescending(x => x.Value))
        {
            if (_segments!.ReserveCell(segment, taken) is not { } spot) continue;
            taken.Add(spot);
            if (!advice.TryGetValue(segment, out var list)) advice[segment] = list = [];
            list.Add("reserve:" + CodeOf(spot));
            texts.Add((segment, $"建议把通道口 {CodeOf(spot)} 加为预留货位：路段 {CodeOf(_segments.CellsOf(segment)[0])} 每天退让耽误 {delay:F0} 秒，附近没有空位可退。确认后加进字典“自由避让点”，重启内核生效"));
        }
        await _store.SetEvasionAdviceAsync(day, advice.Select(x => DayRow(day, new SegmentStat(x.Key)) with { Advice = string.Join(";", x.Value) }).ToList()).ConfigureAwait(false);
        foreach (var (_, text) in texts.Where(x => _suggested.Add((day, x.Segment))))
        {
            AddAlarm(text);
            await ManualCheckAsync(null, text).ConfigureAwait(false);
        }
        _suggested.RemoveWhere(x => x.Item1 != day);
    }

    private SegmentDay DayRow(DateTime day, SegmentStat s)
    {
        var c = _segments!.CellsOf(s.Segment);
        return new SegmentDay(day, s, _oneWay.ContainsKey(s.Segment), CodeOf(c[0]), CodeOf(c[^1]));
    }

    /// <summary>空闲车该让位却让不了：同一辆车停在同一格只告警一次（换了位置再算新的）</summary>
    private void AlarmCannotYield(StrategyVehicle v, string why, string reason, int now)
    {
        if (_yieldAlarmedAt.TryGetValue(v.RmsId, out int cell) && cell == v.Pose.CellIdx) return;
        _yieldAlarmedAt[v.RmsId] = v.Pose.CellIdx;
        AddAlarm($"[{now}] 车{v.RmsId} {why}，但{reason}（第 {v.Pose.Layer} 层），无法自动让位，请人工移车");
    }

    /// <summary>该格所在巷道的全部格；不在巷道里返回空</summary>
    private IEnumerable<int> LaneCells(int cell) => _laneOf.TryGetValue(cell, out var lane) ? lane : Enumerable.Empty<int>();
    private readonly Dictionary<int, IReadOnlyList<int>> _laneOf = new();

    /// <summary>
    /// 离桩：满电的空闲车、让给低电量车的、人工结束充电的（还在充的先选好停点再结束充电，不计充电次数）。没有能停的点则告警并留在原地。
    /// 返回没能离开的原因，null = 已出发
    /// </summary>
    private async Task<string?> LeaveChargerAsync(StrategySnapshot snap, int rms, string what, string reason,
        List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var v = snap.Vehicles.First(x => x.RmsId == rms);
        if (await ParkingGoalAsync(v.RmsId, avoid: LaneCells(v.Pose.CellIdx).ToHashSet()).ConfigureAwait(false) is not { } goal)
        {
            string stay = $"第 {v.Pose.Layer} 层没有能停的点，暂留在充电桩";
            if (_lastUnreachable.TryGetValue(v.RmsId, out var t) && snap.NowTick - t < _cfg.Charging.CooldownTicks) return stay;
            _lastUnreachable[v.RmsId] = snap.NowTick;
            AddAlarm($"[{snap.NowTick}] 车{v.RmsId} 该离桩（{reason}），但{stay}");
            return stay;
        }
        if (_store.All().FirstOrDefault(j => j.ClaimedBy == v.RmsId && j.Kind == IntentKind.Charging && j.Status == JobStatus.InService) is { } j)
        {
            if (!await _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, snap.NowTick, reason).ConfigureAwait(false)) return "充电作业状态刚变化，请再试一次";
            await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
            snap = await BuildAsync().ConfigureAwait(false);
            v = snap.Vehicles.First(x => x.RmsId == rms);
            AddAlarm($"[{snap.NowTick}] {what}：车{v.RmsId} {reason}");
        }
        var o = await StartIdleMoveAsync(snap, v, $"{ParkJobPrefix}{v.RmsId}-{JobStamp}-{++_parkSeq}", goal, DispatchPurpose.Relocation, what).ConfigureAwait(false);
        if (o is null) return "离桩移位没有认领到车";
        submits.Add((ParkJobPrefix + v.RmsId, v.RmsId, o.Status, o.Reason));
        notes.Add($"车{v.RmsId} {what} → 格 {goal.CellIdx}：{o.Status}");
        return o.Status == SubmitStatus.Rejected ? "离桩路线被拒：" + o.Reason : null;
    }

    /// <summary>请内核选停点（空闲让位、主动离开、驮货等待、满电离桩共用）；选不出返回 null</summary>
    private async Task<PoseGoal?> ParkingGoalAsync(int rms, int? goal = null, IReadOnlySet<int>? avoid = null, bool clearWay = false) =>
        await _gateway.PickParkingAsync(rms, goal, avoid, clearWay).ConfigureAwait(false) is int cell ? new PoseGoal(_map.LayerOf(cell), cell) : null;

    private async Task StartChargingAsync(StrategySnapshot snap, int rms, string chargerCode, bool urgent, bool full, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var ch = snap.Chargers.First(c => c.Code == chargerCode);
        var v = snap.Vehicles.First(x => x.RmsId == rms);
        string jobId = $"{(full ? JobRules.FullChargePrefix : JobRules.ChargePrefix)}{rms}-{JobStamp}-{++_chargeSeq}";   // yzc: 加单调序号：同一拍重复建议（直接调 RunRound 再 Tick）不撞号抛异常
        await _store.AddAsync(new JobRecord
        {
            JobId = jobId, Kind = IntentKind.Charging, Pickup = new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }),
            Dropoff = new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }), Priority = urgent ? 100 : 0, OrderTimeUtc = _nowUtc(),
            ChargerCode = chargerCode, Abortable = !urgent,
        }).ConfigureAwait(false);
        var claim = await _store.TryClaimAsync(jobId, 1, rms, snap.NowTick).ConfigureAwait(false);
        if (!claim.Success)
        {
            // yzc: 认领失败时把刚建的充电意图作废，不留 New 状态的孤儿记录
            await _store.TransitionAsync(jobId, 0, JobStatus.New, JobStatus.Cancelled, snap.NowTick).ConfigureAwait(false);
            notes.Add($"充电认领失败 车{rms}：{claim.Reason}");
            return;
        }
        _lastAdvice[rms] = snap.NowTick;
        _noIdleCharge.Remove(rms);
        // 车已停在这个桩上：不用移动，直接进入充电中（停在桩上由车自己控制充电，协议没有单独的充电指令）
        if (v.Pose.Layer == ch.Layer && v.Pose.CellIdx == ch.CellIdx)
        {
            if (await _store.TransitionAsync(jobId, claim.ClaimVersion, JobStatus.Claimed, JobStatus.InService, snap.NowTick).ConfigureAwait(false))
                await RecordChargeAsync(_store.ChargeStartedAsync(_store.Get(jobId)!, _builder.SocOf(rms)), jobId, snap.NowTick).ConfigureAwait(false);
            notes.Add($"车{rms} 原地充电（{chargerCode}）");
            return;
        }
        var job = _store.Get(jobId)!;
        var req = new MoveRequest(_siteId, claim.RequestId!, rms, jobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc, DispatchPurpose.Charging,
            job.Abortable, claim.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, null, "充电"));
        var o = await SubmitAsync(req, snap.NowTick).ConfigureAwait(false);
        submits.Add((jobId, rms, o.Status, o.Reason));
        if (o.Status == SubmitStatus.Rejected) await CloseAndReleaseAsync(jobId, claim.ClaimVersion, snap.NowTick, "充电提交被拒：" + o.Reason).ConfigureAwait(false);
        notes.Add($"车{rms} {(urgent ? "MustCharge" : "ShouldCharge")} → {chargerCode}：{o.Status}");
    }

    private async Task EndChargingAsync(int rms, int now, List<string> notes)
    {
        var j = _store.All().FirstOrDefault(x => x.ClaimedBy == rms && x.Kind == IntentKind.Charging && JobRules.IsActive(x.Status));
        if (j is null) return;
        // yzc: 充电结束：业务完成 + 关闭认领；充电位按"车已离开"证据释放（快照中物理占用者即视为占桩）
        if (await _store.CompleteAsync(j.JobId, j.ClaimVersion, now).ConfigureAwait(false))
        {
            await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
            // 充电次数：正常充完 +1；充到 100% 清零（重启后由作业表按同一口径重新统计，见 LoadChargeCountsAsync）
            _chargeCounts[rms] = JobRules.IsFullChargeJob(j.JobId) ? 0 : _chargeCounts.GetValueOrDefault(rms) + 1;
            await RecordChargeAsync(_store.ChargeEndedAsync(j.JobId, _builder.SocOf(rms)), j.JobId, now).ConfigureAwait(false);
        }
        notes.Add($"车{rms} 充电结束（{j.JobId}，上次充满后已充 {_chargeCounts.GetValueOrDefault(rms)} 次）");
        IsDirty = true;
    }

    #endregion

    #region 【TCP车辆链路补齐方案 L6】层均衡（旧 AutoChangeLayerTask 的内核版）

    // shk：【TCP车辆链路补齐方案 L6】作业号前缀：层均衡意图 = IntentKind.Relocation + "LYR-" 前缀（与业务作业 RMS-、充电 CHG- 区分；业务桥接只认 RMS- / 充电，会跳过它）
    private const string LayerJobPrefix = "LYR-";
    // 满电离桩的移位作业号前缀（与层均衡共用 Relocation 意图和到位收尾）
    private const string ParkJobPrefix = "PRK-";
    // 空闲占位车让位的移位作业号前缀
    private const string YieldJobPrefix = "YLD-";
    private static bool IsYieldJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(YieldJobPrefix, StringComparison.Ordinal);
    private static bool IsParkJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(ParkJobPrefix, StringComparison.Ordinal);
    private static bool IsLayerJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(LayerJobPrefix, StringComparison.Ordinal);

    /// <summary>
    /// shk：【TCP车辆链路补齐方案 L6】每拍调用（派车轮之后；到位收尾见 FinishIdleMovesAsync）：每 EvalPeriodSeconds 评估一次，策略给出的每台车都按充电同样的"建意图作业 → 认领 → 经 KernelMoveGateway 提交"发出。
    /// shk：【TCP车辆链路补齐方案 L6】与真实作业不冲突：认领后该车 ActiveClaimJobId 非空，派车策略不再选它；意图来源 LayerRebalance 优先级最低，由 IntentArbiter 在"仍然空闲的车"里裁决；
    /// 途中的自动调车数到 MaxConcurrentMoves 时不再发新的。dirty 且本拍没跑派车轮时让位（避免抢在待派作业之前挑走空闲车）。
    /// </summary>
    private async Task RebalanceLayersAsync(int nowTick, bool roundRan)
    {
        if (!_cfg.Layer.LayerRebalanceEnabled) return;
        if (IsDirty && !roundRan) return;
        var nowUtc = _nowUtc();
        if (nowUtc < _layerNextEvalUtc) return;
        _layerNextEvalUtc = nowUtc.AddSeconds(Math.Max(1, _cfg.Layer.EvalPeriodSeconds));
        if (!_recovered) return;   // 重启对账完成前不派
        var snap = await BuildAsync().ConfigureAwait(false);
        if (snap.RunState != SiteRunState.Running) return;
        snap = WithInterruptibleCharging(snap);   // 闲充可让出的车也能被调去缺车的层
        int inFlight = _store.All().Count(j => IsLayerJob(j) && JobRules.IsActive(j.Status));
        var res = _layer.Advise(snap, _layerMemory, inFlight);
        foreach (var w in res.Warnings) AddAlarm($"[{snap.NowTick}] 层均衡：{w}");
        if (res.Advices.Count == 0) return;
        var locked = snap.Vehicles.Where(v => v.ActiveClaimJobId is not null || v.RouteId is not null || v.Blocks != VehicleBlock.None || JammedIdle(v.RmsId))
            .Select(v => v.RmsId).ToHashSet();
        var byVehicle = res.Advices.ToDictionary(a => a.RmsId);
        foreach (var w in IntentArbiter.Arbitrate(res.Advices.Select(a => new IntentCandidate(a.RmsId, IntentSource.LayerRebalance, $"{a.FromLayer}>{a.ToLayer}", $"LYR@{snap.NowTick}")), locked))
            await StartLayerRebalanceAsync(snap, byVehicle[w.RmsId]).ConfigureAwait(false);
    }

    /// <summary>shk：【TCP车辆链路补齐方案 L6】发出层均衡移动：建意图作业 → 条件认领 → 经 KernelMoveGateway 提交（Purpose = LayerRebalance，跨层路线由内核运行时规划经提升机完成）；被拒则关闭认领作废</summary>
    private async Task StartLayerRebalanceAsync(StrategySnapshot snap, LayerRebalanceAdvice a)
    {
        var v = snap.Vehicles.First(x => x.RmsId == a.RmsId);
        if (!await YieldChargingAsync(a.RmsId, snap.NowTick, "层均衡", new List<string>()).ConfigureAwait(false)) return;
        string jobId = $"{LayerJobPrefix}{a.RmsId}-{JobStamp}-{++_layerSeq}";
        if (await StartIdleMoveAsync(snap, v, jobId, a.Goal, DispatchPurpose.LayerRebalance, "层均衡").ConfigureAwait(false) is not { } o) return;
        AddAlarm($"[{snap.NowTick}] 层均衡：车{a.RmsId} 第 {a.FromLayer} 层 → 第 {a.ToLayer} 层（停车格 {a.Goal.CellIdx}）{a.Reason}：{o.Status}{(o.Status == SubmitStatus.Rejected ? " " + o.Reason : "")}");
    }

    /// <summary>空闲车移位（层均衡 / 满电离桩共用）：建意图作业 → 条件认领 → 提交移动；认领失败返回 null</summary>
    private async Task<SubmitOutcome?> StartIdleMoveAsync(StrategySnapshot snap, StrategyVehicle v, string jobId, PoseGoal goal, DispatchPurpose purpose, string what)
    {
        await _store.AddAsync(new JobRecord
        {
            JobId = jobId, Kind = IntentKind.Relocation, Pickup = goal, Dropoff = goal,
            Priority = -1, OrderTimeUtc = _nowUtc(), Abortable = true,   // shk：Priority = -1：与真实作业抢路时最后让路
        }).ConfigureAwait(false);
        var claim = await _store.TryClaimAsync(jobId, 1, v.RmsId, snap.NowTick).ConfigureAwait(false);
        if (!claim.Success)
        {
            await _store.TransitionAsync(jobId, 0, JobStatus.New, JobStatus.Cancelled, snap.NowTick).ConfigureAwait(false);   // 认领失败：把刚建的意图作废，不留 New 状态的孤儿记录
            AddAlarm($"[{snap.NowTick}] {what}：车{v.RmsId} 认领失败：{claim.Reason}");
            return null;
        }
        var job = _store.Get(jobId)!;
        var req = new MoveRequest(_siteId, claim.RequestId!, v.RmsId, jobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc, purpose,
            job.Abortable, claim.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, null, what));
        var o = await SubmitAsync(req, snap.NowTick).ConfigureAwait(false);
        if (o.Status == SubmitStatus.Rejected) await CloseAndReleaseAsync(jobId, claim.ClaimVersion, snap.NowTick, what + "提交被拒：" + o.Reason).ConfigureAwait(false);
        return o;
    }

    /// <summary>shk：【TCP车辆链路补齐方案 L6】到位收尾：已下发的层均衡请求在内核侧完成（车到停车格）→ 作业完成 + 关闭认领；被拒 / 失败 / 排队超时由 Reconcile 统一收尾（移位意图不回池，作废）</summary>
    private async Task FinishIdleMovesAsync(int now)
    {
        await CloseReplacedClaimsAsync().ConfigureAwait(false);
        var moving = _store.All().Where(j => (IsLayerJob(j) || IsParkJob(j) || IsYieldJob(j)) && j.Status == JobStatus.Dispatched && j.RequestId is not null).ToList();
        if (moving.Count == 0) return;
        var states = await _gateway.QueryRequestsAsync(moving.Select(j => j.RequestId!)).ConfigureAwait(false);
        foreach (var j in moving)
        {
            if (!states.TryGetValue(j.RequestId!, out var st) || st != RequestState.Completed) continue;
            if (!await _store.CompleteAsync(j.JobId, j.ClaimVersion, now).ConfigureAwait(false)) continue;
            await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
            AddAlarm($"[{now}] {(IsParkJob(j) ? "离桩" : IsYieldJob(j) ? "让位" : "层均衡")}：车{j.ClaimedBy} 已到位（{j.JobId}，停车格 {j.Pickup.CellIdx}）");
            IsDirty = true;
        }
    }

    #endregion
}
