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
// shk：迁自 kernel-demo Scheduling.Strategies/Execution/DispatchCoordinator.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Execution，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
// shk：原 using Scheduling.Strategies.Dispatch 已由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】（原注释：   // yzc: 【章节9.2】死锁级3 自动取消的决策号沿用 InputHasher（与 DefaultDeadlockPolicy 同一算法））

namespace Kean.Domain.Kernel.Strategies.Execution;

// yzc: 策略规格 §3.6 / §3.8 / §8 —— 策略执行器 DispatchCoordinator（每场地唯一活动执行器，跑在内核单写者之外）。
//      只执行建议：按统一优先序逐个"先认领、后提交"，按结果确认/释放认领；不做启发式选择、不绕 SubmitMove、不直接写内核状态。
//      一轮的意图裁决顺序（§8）：MustCharge > 普通作业 > ShouldCharge；已有活动意图的车不被抢占。

public sealed record RoundReport(
    int Tick,
    AssignmentResult? Dispatch,
    AssignmentResult? Repair,
    IReadOnlyList<ChargingAdvice> ChargingAdvices,
    IReadOnlyList<(string JobId, int RmsId, SubmitStatus Status, string Reason)> Submits,
    IReadOnlyList<string> Notes);

/// <summary>shk：业务取消 / 改车的处理结果：Cancelled = 已作废（或改车已回池）；Closing = 正在撤销请求、关闭认领（下一拍继续，完成后作废 / 回池）；
/// shk：Rejected = 不能取消（载货中已转人工 / 作业不存在 / 已完成），Reason 说明【迁移方案§2.3.12 E-3】</summary>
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
    private bool _recovered;            // yzc: 【章节12-Shk-策略模块】重启对账完成前暂停新派车（§3.6 重启对账 / ST-23）
    private readonly HashSet<int> _orphans = new();                                            // yzc: 【章节12-Shk-策略模块】孤儿请求车：冻结新派车，人工处置
    private readonly Dictionary<string, int> _newSince = new(StringComparer.Ordinal);           // yzc: 【章节12-Shk-策略模块】作业进入 New 的拍（准入等待告警）
    // yzc: 【章节12-Shk-策略模块】准入等待告警去重（§3.2 AdmissionWaitExceeded）
    private readonly HashSet<string> _admissionAlarmed = new(StringComparer.Ordinal);

    // yzc: 【章节9.2】四级解除的级3 / 级4 由执行器的周期 Tick 驱动：死锁监督器（读内核等待边 + 活性审计）与已发起取消、待确认的环（指纹 → 被取消作业号）
    private readonly DeadlockSupervisor _deadlock;
    private readonly Dictionary<string, string> _deadlockCancels = new(StringComparer.Ordinal);

    // shk：【TCP车辆链路补齐方案 L6】层均衡：策略 + 防抖记忆（内存）+ 作业号序号 + 下次评估时刻（评估周期 EvalPeriodSeconds，按壁钟 UTC，与快照取数时钟同源）
    private readonly ILayerRebalancePolicy _layer;
    private readonly LayerRebalanceMemory _layerMemory = new();
    private long _layerSeq;
    private DateTime _layerNextEvalUtc = DateTime.MinValue;

    public List<string> Alarms { get; } = new();
    /// <summary>yzc: 【章节9.2】死锁监督器（诊断 / 验收用：环阶段、内核已升级指纹、级4 告警）</summary>
    public DeadlockSupervisor Deadlock => _deadlock;
    // yzc: 【章节12-Shk-策略模块】孤儿车 / 重启对账状态（ST-23）
    // shk：对外返回副本（原来直接返回内部 HashSet，调用方遍历时执行器线程在改，会抛"集合已修改"）【迁移方案§5-C-3】
    public IReadOnlySet<int> OrphanVehicles { get { lock (_diagLock) return new HashSet<int>(_orphans); } }
    public bool Recovered => _recovered;
    public List<RoundReport> Reports { get; } = new();

    public DispatchCoordinator(string siteId, StrategyConfig cfg, SiteMap map, IReadOnlyDictionary<string, IVehicleAdapter> models,
        IJobStore store, IMoveGateway gateway, StrategySnapshotBuilder builder, IDispatchPolicy dispatch, IChargingPolicy charging, Func<DateTime> nowUtc,
        IDeadlockPolicy? deadlockPolicy = null,   // yzc: 【章节9.2】可选死锁策略（默认 DefaultDeadlockPolicy），放在末尾不影响现有构造调用
        ILayerRebalancePolicy? layerRebalance = null)   // shk：【TCP车辆链路补齐方案 L6】可选层均衡策略（默认 DefaultLayerRebalancePolicy），放在末尾不影响现有构造调用
    {
        _siteId = siteId; _cfg = cfg.Validate(); _map = map; _models = models; _store = store; _gateway = gateway;
        _builder = builder; _dispatch = dispatch; _charging = charging; _nowUtc = nowUtc;
        _deadlock = new DeadlockSupervisor(deadlockPolicy ?? new DefaultDeadlockPolicy(_cfg), map);   // yzc: 【章节9.2】级3 / 级4 监督器随执行器创建
        _layer = layerRebalance ?? new DefaultLayerRebalancePolicy(_cfg, map);   // shk：【TCP车辆链路补齐方案 L6】层均衡策略随执行器创建
    }

    /// <summary>yzc: 触发置脏（作业到达、车转 Idle、认领释放、桩/口状态变化），合并为每 DispatchEveryTicks 至多一轮。</summary>
    public void MarkDirty() { lock (_diagLock) _dirty = true; }   // shk：置脏走轻量诊断状态锁，不阻塞外部查询或等待异步执行器【迁移方案§5-C-3】

    /// <summary>
    /// shk：暂停派新作业（旧"一键禁用"在 Active 下转到这里，用户 2026-12-09 确认）：暂停期间不跑派车轮（不认领新作业、不建议充电），
    /// shk：对账、死锁监督、在途作业的取放确认照常；只在内存，重启后恢复为不暂停【迁移方案§2.3.12 E-4】
    /// </summary>
    public bool DispatchPaused
    {
        get { lock (_diagLock) return _paused; }
        set { lock (_diagLock) { _paused = value; _dirty = true; } }
    }
    private bool _paused;

    // ==================== shk：执行器串行化（迁移方案 §5-C-3） ====================
    // shk：执行器内部全是普通 Dictionary / HashSet / List（请求表、孤儿、准入计时、死锁取消、报告、告警），异步化后用 SemaphoreSlim 串行化公开异步入口；
    // shk：轻量只读快照（AlarmsSnapshot / ReportsSnapshot / OrphanVehicles / DispatchPaused / MarkDirty / ClearOrphan）走 _diagLock，不跨 await 持锁。
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly object _diagLock = new();

    /// <summary>shk：诊断列表（Reports / Alarms）最多保留条数，超出丢最旧的，防止长期运行内存无界增长【迁移方案§5-C-14】</summary>
    public int DiagnosticsKeep { get; init; } = 10000;

    /// <summary>shk：告警列表的线程安全副本（宿主 / 界面读这个，不要直接遍历 Alarms）【迁移方案§5-C-3】</summary>
    public IReadOnlyList<string> AlarmsSnapshot() { lock (_diagLock) return Alarms.ToList(); }

    /// <summary>shk：派车轮报告的线程安全副本【迁移方案§5-C-3】</summary>
    public IReadOnlyList<RoundReport> ReportsSnapshot() { lock (_diagLock) return Reports.ToList(); }

    private void AddAlarm(string msg) { lock (_diagLock) Alarms.Add(msg); }

    private void AddReport(RoundReport report) { lock (_diagLock) Reports.Add(report); }

    private bool IsDirty { get { lock (_diagLock) return _dirty; } set { lock (_diagLock) _dirty = value; } }

    /// <summary>shk：裁剪诊断列表到 DiagnosticsKeep 条（每个公开入口收尾时调用）【迁移方案§5-C-14】</summary>
    private void TrimDiagnostics()
    {
        lock (_diagLock)
        {
            if (Alarms.Count > DiagnosticsKeep) Alarms.RemoveRange(0, Alarms.Count - DiagnosticsKeep);
            if (Reports.Count > DiagnosticsKeep) Reports.RemoveRange(0, Reports.Count - DiagnosticsKeep);
        }
    }

    /// <summary>shk：每拍入口（串行化包装，逻辑见 TickCoreAsync）【迁移方案§5-C-3】</summary>
    public async Task<RoundReport?> TickAsync(int nowTick)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await TickCoreAsync(nowTick).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>shk：派车轮入口（串行化包装，逻辑见 RunRoundCoreAsync）【迁移方案§5-C-3】</summary>
    public async Task<RoundReport> RunRoundAsync()
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await RunRoundCoreAsync().ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>shk：重启对账入口（串行化包装，逻辑见 RecoverCoreAsync）【迁移方案§5-C-3】</summary>
    public async Task<IReadOnlyList<string>> RecoverAsync(int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await RecoverCoreAsync(now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>shk：死锁级 4 取消入口（串行化包装）【迁移方案§5-C-3】</summary>
    public async Task<DeadlockCancelResult> ApplyDeadlockCancelAsync(string decisionId, string cycleFingerprint, ResequenceCandidate c, int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await ApplyDeadlockCancelCoreAsync(decisionId, cycleFingerprint, c, now).ConfigureAwait(false); }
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
    /// shk：已取货载货中（段 2）→ 拒绝并转人工（载货车不能自动放弃作业）。用户 2026-12-08 确认【迁移方案§2.3.12 E-3】
    /// </summary>
    public async Task<CancelJobResult> CancelJobAsync(string jobId, int now, bool reassign, string reason)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await CancelJobCoreAsync(jobId, now, reassign, reason).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    // shk：取消中的作业（作业号 → 原因）：关闭认领完成回池后再作废；只在内存，重启丢失由调用方（桥接每轮复核业务行）再次取消兜底【迁移方案§2.3.12 E-3】
    private readonly Dictionary<string, string> _cancelPending = new(StringComparer.Ordinal);

    /// <summary>shk：CancelJob 的实现（已在执行器信号量内）【迁移方案§2.3.12 E-3】</summary>
    private async Task<CancelJobResult> CancelJobCoreAsync(string jobId, int now, bool reassign, string reason)
    {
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
        // shk：载货中（已取货 / 段 2）不能自动放弃：转人工，保留认领与占用
        if (j.Status == JobStatus.PickedUp || (j.Kind == IntentKind.Transport && j.Segment == 2))
        {
            await ToManualAsync(j, now, $"业务{what}被拒：车已取货载货中（{reason}）").ConfigureAwait(false);
            return new CancelJobResult(CancelJobState.Rejected, "车已取货载货中，不能自动" + what + "，已转人工");
        }
        if (reassign) _cancelPending.Remove(jobId); else _cancelPending[jobId] = reason;
        if (j.Status != JobStatus.Closing && j.RequestId is not null) await _gateway.CancelRequestAsync(j.RequestId).ConfigureAwait(false);
        bool released = await CloseAndReleaseAsync(jobId, j.ClaimVersion, now, $"业务{what}：{reason}").ConfigureAwait(false);
        IsDirty = true;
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
        var jobs = _store.All().Where(j => j.Status == JobStatus.New && j.PreconditionsMet).Select(j => $"{j.JobId}:{j.Version}");
        return string.Join(",", jobs) + "|" + string.Join(",", StrategySnapshotBuilder.IdleVehicleIds(ks));
    }

    // shk：传入策略配置，试算才按 AllowChangeLayer 做跨层估算（本层 → 梯口 + 乘梯 + 目标层梯口 → 终点）【TCP车辆链路补齐方案 L5】
    public ITrialPlanner PlannerFor(StrategySnapshot snap) => new SnapshotTrialPlanner(_map, _models, snap, _cfg.Charging.EffectivePower, _cfg);

    /// <summary>yzc: 每拍调用（宿主在 kernel.PumpAsync() 之后）：先对账/收尾，再按节拍跑派车轮。</summary>
    private async Task<RoundReport?> TickCoreAsync(int nowTick)
    {
        // yzc: 【章节12-Shk-策略模块】先重启对账（ST-23）→ 常规对账 → 准入等待告警（每拍检查，§3.2）
        if (!_recovered) await RecoverCoreAsync(nowTick).ConfigureAwait(false);
        await ReconcileAsync(nowTick).ConfigureAwait(false);
        AlarmAdmissionWait(nowTick);
        await SuperviseDeadlocksAsync(nowTick).ConfigureAwait(false);   // yzc: 【章节9.2】每拍驱动死锁级3 / 级4（对账之后：作业状态已是最新，取消确认能当拍看到）
        // yzc: 评审修正：全仓没有调用方 MarkDirty，作业到达 / 车转空闲都不触发派车轮（本轮结果完整清脏后，新作业要等下一次释放才派）。
        // yzc: 这里自己比对“可派作业集合 + 空闲车集合”的签名，变化即置脏（仍受 DispatchEveryTicks 节拍合并）
        string sig = WorkSignature(await _builder.CaptureAsync().ConfigureAwait(false));   // yzc: 【章节12-Shk-策略模块】对账之后取一次数（对账可能已改变内核状态）
        if (sig != _lastWorkSig) { _lastWorkSig = sig; IsDirty = true; }
        bool paused;
        lock (_diagLock) paused = _paused;
        if (paused) return null;   // shk：暂停派新作业：不跑派车轮（脏标记保留，恢复后立即补一轮）【迁移方案§2.3.12 E-4】
        RoundReport? report = null;
        bool ran = false;
        if (IsDirty && nowTick - _lastRoundTick >= _cfg.Dispatch.DispatchEveryTicks)
        {
            _lastRoundTick = nowTick;
            report = await RunRoundCoreAsync().ConfigureAwait(false);
            AddReport(report);
            ran = true;
        }
        await RebalanceLayersAsync(nowTick, ran).ConfigureAwait(false);   // shk：【TCP车辆链路补齐方案 L6】层均衡放在派车轮之后：真实作业先挑车，层均衡只用本拍之后仍然空闲的车
        return report;
    }

    private async Task<RoundReport> RunRoundCoreAsync()
    {
        var notes = new List<string>();
        var submits = new List<(string, int, SubmitStatus, string)>();
        var snap = await BuildAsync().ConfigureAwait(false);
        // yzc: 【章节12-Shk-策略模块】先完成重启对账（恢复 fence、补标/收尾/孤儿冻结）再开放派车入口
        if (!_recovered) { notes.AddRange(await RecoverCoreAsync(snap.NowTick).ConfigureAwait(false)); snap = await BuildAsync().ConfigureAwait(false); }
        if (snap.RunState != SiteRunState.Running)
            return new RoundReport(snap.NowTick, null, null, Array.Empty<ChargingAdvice>(), submits, new[] { $"场地 {snap.RunState}，暂停派车" });
        // yzc: 本轮不再置脏；搜索/扫描被截断而可行性尚未穷尽时保持 dirty（§3.8），见下
        IsDirty = false;

        // ---------- MustCharge / EndCharging / EnergyRisk ----------
        var planner = PlannerFor(snap);
        var advices = _charging.Advise(snap, planner, new ChargingMemory(_lastAdvice, _lastUnreachable));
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
        var locked = snap.Vehicles.Where(v => v.ActiveClaimJobId is not null || v.RouteId is not null || v.Blocks != VehicleBlock.None)
            .Select(v => v.RmsId).ToHashSet();
        var must = IntentArbiter.Arbitrate(advices.Where(a => a.Level == ChargingLevel.MustCharge && a.ChargerCode is not null)
            .Select(a => new IntentCandidate(a.RmsId, IntentSource.MustCharge, a.ChargerCode!, $"CHG@{snap.NowTick}")), locked);
        foreach (var m in must) await StartChargingAsync(snap, m.RmsId, m.Key, true, submits, notes).ConfigureAwait(false);
        if (must.Count > 0) snap = await BuildAsync().ConfigureAwait(false);

        // ---------- 普通作业 ----------
        planner = PlannerFor(snap);
        var result = _dispatch.Assign(snap, planner, snap.Budget);
        if (result.RejectedReason is not null) notes.Add("派车整轮拒绝：" + result.RejectedReason);
        var (rejected, aborted) = await ProcessAsync(result, submits, notes).ConfigureAwait(false);
        if (!result.IsComplete) IsDirty = true;
        // yzc: 【章节12-Shk-策略模块】记录 New 起始拍与最近跳过原因，供 AdmissionWaitExceeded 告警
        CheckAdmissionWait(snap, result);

        // ---------- 失败重排 / 过半重跑（每轮最多 1 次，只对确定拒绝且已条件释放的对）----------
        AssignmentResult? repair = null;
        if (!aborted && rejected.Count > 0)
        {
            var fresh = await BuildAsync().ConfigureAwait(false);
            bool overHalf = rejected.Count * 2 > result.Assignments.Count;
            // yzc: 评审修正：刚被内核确定拒绝的车本轮不再参与重排。内核拒绝无副作用，车的代次 / 快照都不变，
            // yzc: 试算与匹配是纯函数，不排除就会原样再选出同一对、再被拒一次，“在残余未用车上补配”实际没发生
            var rejRms = result.Assignments.Where(a => rejected.Contains(a.JobId)).Select(a => a.RmsId).ToHashSet();
            fresh = fresh with { Vehicles = fresh.Vehicles.Select(v => rejRms.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.Frozen } : v).ToList() };
            // yzc: 过半 → 重取快照重派残余集合；否则只对被拒作业在残余未用车上补配一次。已 Accepted/Queued/未知的车不动（它们已有认领）
            var scoped = overHalf ? fresh : fresh with { Jobs = fresh.Jobs.Where(j => rejected.Contains(j.JobId)).ToList() };
            repair = _dispatch.Assign(scoped, PlannerFor(scoped), scoped.Budget);
            await ProcessAsync(repair, submits, notes).ConfigureAwait(false);
            notes.Add(overHalf ? $"过半拒绝（{rejected.Count}/{result.Assignments.Count}），整组重派残余一次" : $"失败单车重排 {rejected.Count} 单");
        }

        // ---------- ShouldCharge：仍空闲且无意图的车机会充电 ----------
        var after = await BuildAsync().ConfigureAwait(false);
        var free = after.Vehicles.Where(v => v.ActiveClaimJobId is null && v.RouteId is null && v.Blocks == VehicleBlock.None).Select(v => v.RmsId).ToHashSet();
        var lockedAfter = after.Vehicles.Select(v => v.RmsId).Where(r => !free.Contains(r)).ToHashSet();
        var should = IntentArbiter.Arbitrate(advices.Where(a => a.Level == ChargingLevel.ShouldCharge && a.ChargerCode is not null)
            .Select(a => new IntentCandidate(a.RmsId, IntentSource.ShouldCharge, a.ChargerCode!, $"CHG@{after.NowTick}")), lockedAfter);
        foreach (var s in should) await StartChargingAsync(after, s.RmsId, s.Key, false, submits, notes).ConfigureAwait(false);

        return new RoundReport(snap.NowTick, result, repair, advices, submits, notes);
    }

    /// <summary>
    /// yzc: §3.6 逐个处理建议：① 核验依据 → 作业库条件认领 ② 经授权入口提交 ③ 按结果确认/释放。
    ///      返回确定性拒绝且已条件释放的作业；Build/Config 变化则整轮作废（aborted）。
    /// </summary>
    private async Task<(HashSet<string> Rejected, bool Aborted)> ProcessAsync(AssignmentResult result, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in result.Assignments)
        {
            var cur = await BuildAsync().ConfigureAwait(false);
            if (cur.BuildId != a.Basis.BuildId || cur.ConfigVersion != a.Basis.ConfigVersion)
            {
                notes.Add($"Build/Config 改变，整轮作废（{a.JobId} 起未提交）");
                return (rejected, true);
            }
            var v = cur.Vehicles.FirstOrDefault(x => x.RmsId == a.RmsId);
            // yzc: 局部依据：只校验本行涉及的车（其他车确认不使本行作废，ST-7）
            if (v is null || v.Generation != a.Basis.VehicleGeneration)
            {
                notes.Add($"{a.JobId}→车{a.RmsId} 依据过期（本车代次变化），本行作废");
                continue;
            }
            var claim = await _store.TryClaimAsync(a.JobId, a.Basis.JobVersion, a.RmsId, cur.NowTick).ConfigureAwait(false);
            if (!claim.Success)
            {
                notes.Add($"{a.JobId}→车{a.RmsId} 认领失败：{claim.Reason}");
                continue;
            }
            var job = _store.Get(a.JobId)!;
            var req = new MoveRequest(_siteId, claim.RequestId!, a.RmsId, a.JobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc,
                DispatchPurpose.JobEmpty, job.Abortable, claim.ClaimVersion, cur.BuildId, cur.ConfigVersion, a.Basis.VehicleGeneration,
                new RemainingIntentSpec(job.Dropoff, MoveKind.DropOff, "段1取货后段2卸货"));
            var outcome = await SubmitAsync(req, cur.NowTick).ConfigureAwait(false);
            submits.Add((a.JobId, a.RmsId, outcome.Status, outcome.Reason));
            if (outcome.Status == SubmitStatus.Rejected)
            {
                // yzc: 确定性拒绝：关闭整次认领，Closed 后条件释放回池（不刷新 OrderTimeUtc）；关闭未完成仍保留认领
                if (await CloseAndReleaseAsync(job.JobId, claim.ClaimVersion, cur.NowTick, "提交被拒：" + outcome.Reason).ConfigureAwait(false)) rejected.Add(a.JobId);
            }
        }
        return (rejected, false);
    }

    private async Task<SubmitOutcome> SubmitAsync(MoveRequest req, int now)
    {
        _requests[req.RequestId] = req;
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        var cv = req.ClaimVersion;
        var from = _store.Get(req.JobId!)!.Status;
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
    private async Task ToManualAsync(JobRecord j, int now, string why)
    {
        if (j.Status == JobStatus.ManualRequired) return;
        if (await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, JobStatus.ManualRequired, now, x => { x.UnknownSinceTick = null; x.LostSinceTick = null; }).ConfigureAwait(false))
            AddAlarm($"[{now}] {j.JobId} {why}，转人工（保留认领与占用）");
    }

    /// <summary>yzc: 请求在内核侧确定不会再推进（拒绝 / 撤销 / 结束未完成）：段1 与充电关闭认领回池，段2（载货）转人工</summary>
    private async Task SettleDeadRequestAsync(JobRecord j, int now, string why)
    {
        if (j.Segment == 2 || j.Status == JobStatus.PickedUp) { await ToManualAsync(j, now, why).ConfigureAwait(false); return; }
        if (await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, why).ConfigureAwait(false)) AddAlarm($"[{now}] {j.JobId} {why}，已关闭认领并回池");
        IsDirty = true;
    }

    /// <summary>
    /// yzc: 对账（§3.6 结果表 / 有限等待）：Queued 期限到先撤销本请求并关闭整次认领；未知按 RequestId 查询，NotFound 同 ID 重发；
    ///      超过 RequestReconcileTimeout 转人工并保留认领与占用；Closing 继续关闭直到 Closed。
    ///      评审修正：已下发（Dispatched / PickedUp）的请求在内核侧结束未完成或查不到，持续 RequestReconcileTimeout 后收尾；
    ///      ManualRequired / InService 等状态不再进入未知分支；对账重发得到的确定拒绝按拒绝收尾，不再误报“未知超时”。
    /// yzc: 【章节12-Shk-策略模块】E-12 §12.5：请求状态"事件为主、快照为辅"（一拍一次批量查询，网关一次取数一次拉事件）：
    ///      · 事件确认的终态（Failed / Rejected / Cancelled）当拍收尾，结束原因写进作业记录，不再等对账期限（T6）；
    ///      · Closing（收尾中 / 取消中）= 仍在途，等停稳证据，不计丢失；它说明内核已接收该请求，未知 / 排队分支按已接收处理；
    ///      · 只有快照推断的 Ended / NotFound 仍按对账期限兜底（NotFound 不证明旧消息不会到）。
    /// </summary>
    private async Task ReconcileAsync(int now)
    {
        var active = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null).ToList();
        var states = await _gateway.QueryRequestsAsync(active.Where(j => j.Status != JobStatus.Closing).Select(j => j.RequestId!)).ConfigureAwait(false);
        string Why(string rid, RequestState st) => _gateway.DescribeRequest(rid) is { } d ? $"{st}：{d}" : st.ToString();
        foreach (var j in active)
        {
            var rid = j.RequestId!;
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
                    // yzc: 排队期限只作用于段1 / 充电：载货段2 撤销等于把载货车开回池，不允许（内核期限到会置待人工，由人工处置）
                    else if (j.Segment == 1 && now - (j.QueuedSinceTick ?? now) >= _cfg.Dispatch.QueuedClaimTimeoutTicks)
                    {
                        await _gateway.CancelRequestAsync(rid).ConfigureAwait(false);
                        await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, "排队期限到").ConfigureAwait(false);
                        IsDirty = true;
                    }
                    break;
                }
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
                    else if (now - since >= _cfg.Dispatch.RequestReconcileTimeoutTicks)
                        await ToManualAsync(j, now, "下发结果未知超时").ConfigureAwait(false);
                    else if (st == RequestState.NotFound && _requests.TryGetValue(rid, out var req))
                        await _gateway.SubmitAsync(req).ConfigureAwait(false);   // yzc: 同 ID 重发（幂等）；若被确定拒绝，网关记终态，下一拍按 Rejected 分支收尾
                    break;
                }
                case JobStatus.Dispatched or JobStatus.PickedUp:
                {
                    var st = states[rid];
                    // yzc: 【章节12-Shk-策略模块】E-12：事件确认的终态当拍收尾（原因带路线终态与原因），不再等对账期限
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
                    // yzc: 持续一个对账期限再收尾（只剩快照推断：NotFound 不证明旧消息不会到；Ended 没有事件给出结束方式，留余量给内核自身的恢复）
                    if (now - lostSince >= _cfg.Dispatch.RequestReconcileTimeoutTicks)
                        await SettleDeadRequestAsync(j, now, $"已下发请求在内核侧{(st == RequestState.Ended ? "已结束未完成" : $"状态 {st}")}超时").ConfigureAwait(false);
                    break;
                }
            }
        }
    }

    #region 【章节12-Shk-策略模块】重启对账 / 孤儿 / 准入等待 / 死锁级3 执行（ST-23 / §3.2 / ST-22）

    /// <summary>yzc: 【章节12-Shk-策略模块】快照 = 构造方快照 + 孤儿车冻结（孤儿请求车不派新单，等人工）。</summary>
    private async Task<StrategySnapshot> BuildAsync()
    {
        var s = await _builder.BuildAsync().ConfigureAwait(false);
        HashSet<int>? orphans = null;
        lock (_diagLock) { if (_orphans.Count > 0) orphans = new HashSet<int>(_orphans); }
        if (orphans is null) return s;
        return s with { Vehicles = s.Vehicles.Select(v => orphans.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.ManualRequired } : v).ToList() };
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

    /// <summary>yzc: 【章节12-Shk-策略模块】人工处置孤儿车后解除冻结。</summary>
    public void ClearOrphan(int rmsId) { lock (_diagLock) { if (_orphans.Remove(rmsId)) _dirty = true; } }   // shk：人工清孤儿走轻量诊断锁【迁移方案§5-C-3】

    /// <summary>yzc: 【章节12-Shk-策略模块】准入长期等待告警（§3.2 AdmissionWaitExceeded）：只报警，不靠 aging 偷改优先级；同一作业离开 New 前只报一次。</summary>
    private void CheckAdmissionWait(StrategySnapshot snap, AssignmentResult result)
    {
        var newIds = snap.Jobs.Where(j => j.Status == JobStatus.New && j.Segment == 1).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _newSince.Keys.Where(k => !newIds.Contains(k)).ToList()) { _newSince.Remove(id); _admissionAlarmed.Remove(id); _lastSkip.Remove(id); }
        foreach (var id in newIds) _newSince.TryAdd(id, snap.NowTick);
        foreach (var sk in result.Skipped) _lastSkip[sk.JobId] = sk;
        AlarmAdmissionWait(snap.NowTick);
    }

    // yzc: 【章节12-Shk-策略模块】作业最近一次跳过原因（告警文案用）
    private readonly Dictionary<string, SkippedJob> _lastSkip = new(StringComparer.Ordinal);

    /// <summary>yzc: 【章节12-Shk-策略模块】每拍检查（不依赖派车轮：任务池"已确定不可行"时不会再置脏开轮，告警仍须按时发出）。</summary>
    private void AlarmAdmissionWait(int now)
    {
        foreach (var (id, since) in _newSince)
        {
            if (now - since < _cfg.Dispatch.AdmissionWaitLimitTicks || !_lastSkip.TryGetValue(id, out var sk)) continue;
            var cur = _store.Get(id);
            if (cur is null || cur.Status != JobStatus.New) continue;
            if (_admissionAlarmed.Add(id))
                AddAlarm($"[{now}] AdmissionWaitExceeded {id} 已等待 {now - since} 拍（{sk.Reason}{(sk.Detail is null ? "" : " " + sk.Detail)}），优先级不变");
        }
    }

    // yzc: 【章节12-Shk-策略模块】死锁级3 取消执行结果（ST-22）
    public sealed record DeadlockCancelResult(bool Cancelled, string Reason);

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】死锁级3 取消执行（规格 §6.4 / ST-22）：业务 Accepted 后（或 AutoCancelRoute 模式）由执行器按候选执行，必须：
    ///      ① 核验 Job/Request/ClaimVersion/车号与候选一致——不符说明原作业已变（迟到回执），不取消新作业；
    ///      ② 业务声明 Abortable；载货（段2/已取货）/服务中不可中止 → 跳过（交人工）；
    ///      ③ 只撤销本请求（停止签新许可、等设备停稳证据）并把作业条件迁移到 Closing、发 JobAbortedByDeadlock；
    ///         不直接删库、不释放占用；认领级 Closed 后由对账条件回池（不刷新 OrderTimeUtc）。
    /// </summary>
    private async Task<DeadlockCancelResult> ApplyDeadlockCancelCoreAsync(string decisionId, string cycleFingerprint, ResequenceCandidate c, int now)
    {
        if (c.JobId is null) return new(false, "候选无 JobId");
        var j = _store.Get(c.JobId);
        if (j is null) return new(false, "作业不存在");
        if (j.ClaimVersion != c.ClaimVersion || j.RequestId != c.RequestId || j.ClaimedBy != c.RmsId)
            return new(false, $"依据不符（当前 车{j.ClaimedBy}/{j.RequestId}/CV{j.ClaimVersion}），不取消新作业");
        if (!j.Abortable) return new(false, "业务未声明 Abortable，跳过");
        if (j.Segment == 2 || j.Status is JobStatus.PickedUp or JobStatus.InService)
            return new(false, $"载货/服务中（{j.Status} 段{j.Segment}）不可中止，跳过并交人工");
        if (j.Status is not (JobStatus.Claimed or JobStatus.Dispatched or JobStatus.Queued))
            return new(false, $"状态 {j.Status} 不可取消");
        await _gateway.CancelRequestAsync(j.RequestId!).ConfigureAwait(false);
        if (!await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, JobStatus.Closing, now).ConfigureAwait(false))
            return new(false, "条件迁移失败（并发变化）");
        await _store.AppendOutboxAsync(new OutboxEvent("JobAbortedByDeadlock", j.JobId, j.ClaimVersion, j.ClaimedBy, j.RequestId, $"{decisionId}|{cycleFingerprint}")).ConfigureAwait(false);
        IsDirty = true;
        return new(true, "已撤销请求，作业 Closing；认领级 Closed 后条件回池");
    }

    /// <summary>
    /// yzc: 【章节9.2】四级解除的级3 / 级4 接线（原来 Scan / ApplyDeadlockCancel 只有测试调用，运行时没人驱动）。每拍由 Tick 调一次：
    /// yzc: 【章节9.2】① 已发起取消的环：被取消作业离开 Closing（认领 Closed 已回池 / 已终态 / 已不存在）→ OnCancelConfirmed；
    /// yzc: 【章节9.2】② Scan（判环用内核同一纯函数，级1 失败以内核 CycleEscalated 为主判据；已按指纹去重）；
    /// yzc: 【章节9.2】③ RequestBusinessResequence：demo 没有业务重排端口，执行器代业务按候选顺序（最低优先序在前）执行 ApplyDeadlockCancel，
    /// yzc: 【章节9.2】   第一台成功即回执 Accepted（等取消确认），全部不可取消回执 Rejected（下一拍监督器转级4）；
    /// yzc: 【章节9.2】④ AutoCancelRoute：对决策给出的车按其成员身份执行 ApplyDeadlockCancel（失败则留在 Level3Accepted，取消确认超时后转级4）；
    /// yzc: 【章节9.2】⑤ ManualRequired（级4）：只告警（监督器已按指纹去重，同一环只返回一次），不自动删作业 / 指令 / 占用
    /// </summary>
    private async Task SuperviseDeadlocksAsync(int now)
    {
        foreach (var (fp, jobId) in _deadlockCancels.ToList())
        {
            var cj = _store.Get(jobId);
            if (cj is not null && cj.Status == JobStatus.Closing) continue;   // yzc: 【章节9.2】仍在等停稳证据 / 认领关闭
            _deadlock.OnCancelConfirmed(fp, now);
            _deadlockCancels.Remove(fp);
        }
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        var snap = _builder.Compose(ks, _builder.NowUtc());   // yzc: 【章节9.2】同一份内核快照组合策略快照（一次取数）
        foreach (var (cycle, dec) in _deadlock.Scan(ks, snap, DeadlockMemberOf))
        {
            string fp = cycle.Fingerprint;
            switch (dec.Action)
            {
                case DeadlockAction.RequestBusinessResequence:
                {
                    var req = dec.Request!;
                    var fails = new List<string>();
                    bool accepted = false;
                    foreach (var c in req.Candidates)
                    {
                        var r = await ApplyDeadlockCancelCoreAsync(req.DecisionId, fp, c, now).ConfigureAwait(false);
                        if (r.Cancelled) { accepted = true; _deadlockCancels[fp] = c.JobId!; AddAlarm($"[{now}] 死锁 {fp} 级3：取消车{c.RmsId} 作业 {c.JobId}（{dec.Reason}）：{r.Reason}"); break; }
                        fails.Add($"车{c.RmsId}/{c.JobId}：{r.Reason}");
                    }
                    _deadlock.OnReceipt(fp, accepted ? ResequenceReceipt.Accepted : ResequenceReceipt.Rejected, now);
                    if (!accepted) AddAlarm($"[{now}] 死锁 {fp} 级3 无候选可取消（{string.Join("；", fails)}），转人工");
                    break;
                }
                case DeadlockAction.AutoCancelRoute:
                {
                    var m = cycle.Members.FirstOrDefault(x => x.RmsId == dec.CancelRmsId);
                    if (m is null) { AddAlarm($"[{now}] 死锁 {fp} 级3 自动取消：车{dec.CancelRmsId} 不在成员中，等取消确认超时转人工"); break; }
                    string decisionId = cycle.DecisionId ?? "DL-" + InputHasher.Sha(fp + "@" + cycle.FirstSeenTick);   // yzc: 【章节9.2】与 DefaultDeadlockPolicy 同一决策号口径
                    var r = await ApplyDeadlockCancelCoreAsync(decisionId, fp, new ResequenceCandidate(m.JobId, m.RequestId, m.ClaimVersion, m.RmsId, m.Key, m.Abortable), now).ConfigureAwait(false);
                    if (r.Cancelled) _deadlockCancels[fp] = m.JobId!;
                    AddAlarm($"[{now}] 死锁 {fp} 级3 自动取消车{m.RmsId} 作业 {m.JobId}：{(r.Cancelled ? "" : "未执行，")}{r.Reason}");
                    break;
                }
                case DeadlockAction.ManualRequired:
                    AddAlarm($"[{now}] 死锁 {fp} 级4 转人工：{dec.Reason}（不自动删作业 / 指令 / 占用）");
                    break;
            }
        }
    }

    /// <summary>
    /// yzc: 【章节9.2】环成员的作业身份（供 DeadlockPolicy 选可安全中止的候选）：取该车的活动认领；
    /// yzc: 【章节9.2】载货 = 段2 或已取货，不可中止动作 = 服务中（充电等）；无活动认领的车不可中止、排最低优先序
    /// </summary>
    private CycleMember DeadlockMemberOf(VehicleView v)
    {
        var j = _store.All().FirstOrDefault(x => x.ClaimedBy == v.RmsId && JobRules.IsActive(x.Status));
        if (j is null) return new CycleMember(v.RmsId, new OrderKey(int.MinValue, DateTime.MaxValue, v.RmsId), null, v.RequestId, 0, false, false, false);
        return new CycleMember(v.RmsId, new OrderKey(j.Priority, j.OrderTimeUtc, v.RmsId), j.JobId, j.RequestId, j.ClaimVersion, j.Abortable,
            j.Segment == 2 || j.Status == JobStatus.PickedUp, j.Status == JobStatus.InService);
    }

    #endregion

    #region 业务阶段推进（由业务层调用）

    /// <summary>yzc: 业务确认取货完成 → 对同一认领车提交段2（Purpose=JobLoaded，RequestId 换段号，OrderTimeUtc 不变；不重新匹配）。</summary>
    private async Task<SubmitOutcome> ConfirmPickupCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId) ?? throw new ArgumentException(jobId);
        string rid = JobRules.RequestIdOf(_siteId, jobId, 2, j.ClaimVersion);
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.Dispatched, JobStatus.PickedUp, now, x => { x.Segment = 2; x.RequestId = rid; }).ConfigureAwait(false))
            return new SubmitOutcome(SubmitStatus.Rejected, $"状态不符：{j.Status}");
        var snap = await BuildAsync().ConfigureAwait(false);
        var v = snap.Vehicles.First(x => x.RmsId == j.ClaimedBy);
        // yzc: 段2 是新 RequestId，携带本车最新代次
        var req = new MoveRequest(_siteId, rid, v.RmsId, jobId, 2, j.Dropoff, j.Priority, j.OrderTimeUtc, DispatchPurpose.JobLoaded, false,
            j.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, MoveKind.DropOff, "卸货"));
        _requests[rid] = req;
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        if (o.Status == SubmitStatus.Rejected)
        {
            // yzc: 段1已取货的作业不因段2拒绝自动回 New：按业务安全暂停/人工
            await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.PickedUp, JobStatus.ManualRequired, now).ConfigureAwait(false);
            AddAlarm($"[{now}] {jobId} 段2被拒（{o.Reason}），载货作业转人工");
        }
        else if (o.Status == SubmitStatus.Unknown)
            await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.PickedUp, JobStatus.PickedUp, now, x => x.UnknownSinceTick = now).ConfigureAwait(false);
        return o;
    }

    /// <summary>yzc: 业务确认卸货完成 → 作业完成 + 关闭认领（fence 防迟到段）。</summary>
    private async Task ConfirmDropoffCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId) ?? throw new ArgumentException(jobId);
        if (await _store.CompleteAsync(jobId, j.ClaimVersion, now).ConfigureAwait(false)) await _gateway.CloseClaimAsync(_siteId, jobId, j.ClaimVersion).ConfigureAwait(false);
        IsDirty = true;
    }

    /// <summary>yzc: 车到达充电位（业务/适配层确认 ChargingStart）。</summary>
    private Task ConfirmChargingStartedCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId);
        return j is not null ? _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.Dispatched, JobStatus.InService, now) : Task.CompletedTask;
    }

    private async Task StartChargingAsync(StrategySnapshot snap, int rms, string chargerCode, bool urgent, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var ch = snap.Chargers.First(c => c.Code == chargerCode);
        var v = snap.Vehicles.First(x => x.RmsId == rms);
        string jobId = $"CHG-{rms}-{snap.NowTick}-{++_chargeSeq}";   // yzc: 加单调序号：同一拍重复建议（直接调 RunRound 再 Tick）不撞号抛异常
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
        if (await _store.CompleteAsync(j.JobId, j.ClaimVersion, now).ConfigureAwait(false)) await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
        notes.Add($"车{rms} 充电结束（{j.JobId}）");
        IsDirty = true;
    }

    #endregion

    #region 【TCP车辆链路补齐方案 L6】层均衡（旧 AutoChangeLayerTask 的内核版）

    // shk：【TCP车辆链路补齐方案 L6】作业号前缀：层均衡意图 = IntentKind.Relocation + "LYR-" 前缀（与业务作业 RMS-、充电 CHG- 区分；业务桥接只认 RMS- / 充电，会跳过它）
    private const string LayerJobPrefix = "LYR-";
    private static bool IsLayerJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(LayerJobPrefix, StringComparison.Ordinal);

    /// <summary>
    /// shk：【TCP车辆链路补齐方案 L6】每拍调用（派车轮之后）：① 先收尾已到位的层均衡作业；② 每 EvalPeriodSeconds 评估一次，策略给出至多 1 台车就按充电同样的"建意图作业 → 认领 → 经 KernelMoveGateway 提交"发出。
    /// shk：【TCP车辆链路补齐方案 L6】与真实作业不冲突：认领后该车 ActiveClaimJobId 非空，派车策略不再选它；意图来源 LayerRebalance 优先级最低，由 IntentArbiter 在"仍然空闲的车"里裁决；
    /// shk：【TCP车辆链路补齐方案 L6】一次只换一台：已有层均衡作业在途（活动认领未结束）时策略整轮跳过。dirty 且本拍没跑派车轮时让位（避免抢在待派作业之前挑走空闲车）。
    /// </summary>
    private async Task RebalanceLayersAsync(int nowTick, bool roundRan)
    {
        if (!_cfg.Layer.LayerRebalanceEnabled) return;
        await FinishLayerMovesAsync(nowTick).ConfigureAwait(false);
        if (IsDirty && !roundRan) return;
        var nowUtc = _nowUtc();
        if (nowUtc < _layerNextEvalUtc) return;
        _layerNextEvalUtc = nowUtc.AddSeconds(Math.Max(1, _cfg.Layer.EvalPeriodSeconds));
        if (!_recovered) return;   // 重启对账完成前不派
        var snap = await BuildAsync().ConfigureAwait(false);
        if (snap.RunState != SiteRunState.Running) return;
        bool inFlight = _store.All().Any(j => IsLayerJob(j) && JobRules.IsActive(j.Status));
        var res = _layer.Advise(snap, _layerMemory, inFlight);
        foreach (var w in res.Warnings) AddAlarm($"[{snap.NowTick}] 层均衡：{w}");
        if (res.Advice is not { } a) return;
        var locked = snap.Vehicles.Where(v => v.ActiveClaimJobId is not null || v.RouteId is not null || v.Blocks != VehicleBlock.None)
            .Select(v => v.RmsId).ToHashSet();
        var win = IntentArbiter.Arbitrate(new[] { new IntentCandidate(a.RmsId, IntentSource.LayerRebalance, $"{a.FromLayer}>{a.ToLayer}", $"LYR@{snap.NowTick}") }, locked);
        if (win.Count == 0) return;
        await StartLayerRebalanceAsync(snap, a).ConfigureAwait(false);
    }

    /// <summary>shk：【TCP车辆链路补齐方案 L6】发出层均衡移动：建意图作业 → 条件认领 → 经 KernelMoveGateway 提交（Purpose = LayerRebalance，跨层路线由内核运行时规划经提升机完成）；被拒则关闭认领作废</summary>
    private async Task StartLayerRebalanceAsync(StrategySnapshot snap, LayerRebalanceAdvice a)
    {
        var v = snap.Vehicles.First(x => x.RmsId == a.RmsId);
        string jobId = $"{LayerJobPrefix}{a.RmsId}-{snap.NowTick}-{++_layerSeq}";
        await _store.AddAsync(new JobRecord
        {
            JobId = jobId, Kind = IntentKind.Relocation, Pickup = a.Goal, Dropoff = a.Goal,
            Priority = -1, OrderTimeUtc = _nowUtc(), Abortable = true,   // shk：Priority = -1：与真实作业抢路时最后让路
        }).ConfigureAwait(false);
        var claim = await _store.TryClaimAsync(jobId, 1, a.RmsId, snap.NowTick).ConfigureAwait(false);
        if (!claim.Success)
        {
            await _store.TransitionAsync(jobId, 0, JobStatus.New, JobStatus.Cancelled, snap.NowTick).ConfigureAwait(false);   // 认领失败：把刚建的意图作废，不留 New 状态的孤儿记录
            AddAlarm($"[{snap.NowTick}] 层均衡：车{a.RmsId} 认领失败：{claim.Reason}");
            return;
        }
        var job = _store.Get(jobId)!;
        var req = new MoveRequest(_siteId, claim.RequestId!, a.RmsId, jobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc, DispatchPurpose.LayerRebalance,
            job.Abortable, claim.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, null, "层均衡"));
        var o = await SubmitAsync(req, snap.NowTick).ConfigureAwait(false);
        if (o.Status == SubmitStatus.Rejected) await CloseAndReleaseAsync(jobId, claim.ClaimVersion, snap.NowTick, "层均衡提交被拒：" + o.Reason).ConfigureAwait(false);
        AddAlarm($"[{snap.NowTick}] 层均衡：车{a.RmsId} 第 {a.FromLayer} 层 → 第 {a.ToLayer} 层（停车格 {a.Goal.CellIdx}）{a.Reason}：{o.Status}{(o.Status == SubmitStatus.Rejected ? " " + o.Reason : "")}");
    }

    /// <summary>shk：【TCP车辆链路补齐方案 L6】到位收尾：已下发的层均衡请求在内核侧完成（车到停车格）→ 作业完成 + 关闭认领；被拒 / 失败 / 排队超时由 Reconcile 统一收尾（移位意图不回池，作废）</summary>
    private async Task FinishLayerMovesAsync(int now)
    {
        var moving = _store.All().Where(j => IsLayerJob(j) && j.Status == JobStatus.Dispatched && j.RequestId is not null).ToList();
        if (moving.Count == 0) return;
        var states = await _gateway.QueryRequestsAsync(moving.Select(j => j.RequestId!)).ConfigureAwait(false);
        foreach (var j in moving)
        {
            if (!states.TryGetValue(j.RequestId!, out var st) || st != RequestState.Completed) continue;
            if (!await _store.CompleteAsync(j.JobId, j.ClaimVersion, now).ConfigureAwait(false)) continue;
            await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
            AddAlarm($"[{now}] 层均衡：车{j.ClaimedBy} 已到位（{j.JobId}，停车格 {j.Pickup.CellIdx}）");
            IsDirty = true;
        }
    }

    #endregion
}
