using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>
/// 充电：定期评估、去充、换桩、充完离桩、人工充电和停用充电桩。充电的状态都在这里，派车只问结果；
/// 认领、提交、选停点、取快照用派车执行器（co）的同一套方法。都在执行器锁内调用
/// </summary>
internal sealed class ChargingService(DispatchCoordinator co, string siteId, StrategyConfig cfg, IJobStore store, IMoveGateway gateway,
    StrategySnapshotBuilder builder, IChargingPolicy policy, Func<DateTime> nowUtc, IReadOnlyDictionary<int, int>? chargeCounts)
{
    private readonly Dictionary<int, int> _lastAdvice = new();
    private readonly Dictionary<int, int> _lastUnreachable = new();
    private long _chargeSeq;            // 充电意图作业号单调序号（同一拍重复建议也不撞号）
    private DateTime _chargeNextEvalUtc = DateTime.MinValue;                  // 下次充电评估时刻（周期 EvalPeriodSeconds）
    private readonly Dictionary<int, DateTime> _idleSince = new();            // 车号 → 从何时起空闲（无路线、无认领、可派），充电等待时间用
    private readonly Dictionary<int, int> _chargeCounts = chargeCounts?.ToDictionary(x => x.Key, x => x.Value) ?? [];   // 车号 → 上次充到 100% 之后正常充完的次数
    private readonly Dictionary<int, (string JobId, double Soc, DateTime SinceUtc, bool Alarmed)> _chargeProgress = new();   // 充电中电量停滞检查
    private readonly Dictionary<string, DateTime> _chargeSince = new(StringComparer.Ordinal);   // 充电作业 → 开始充的时刻（换桩要看充了多久；重启后从头计）

    /// <summary>
    /// 停用充电位：先停用（disable，经内核落库），再取消正在去该桩的充电作业，车停稳后由充电评估重新选桩。整个过程在执行器锁内，不会和选桩交错。
    /// 已到桩 / 充电中的车不动。途中有电量低于关机保护线或未知的车时不停用（Result 为 null、LowSoc 返回这些车）：取消后策略不再派它，会停在半路
    /// </summary>
    public async Task<(ManualResult? Result, IReadOnlyList<int> LowSoc, IReadOnlyList<int> Redirected)> DisableAsync(
        ChargerConfig charger, Func<Task<ManualResult>> disable, int now, string reason)
    {
        var ks = await builder.CaptureAsync().ConfigureAwait(false);
        var arrived = ks.Vehicles.Where(v => v.LastConfirmed.CellIdx == charger.CellIdx).Select(v => v.RmsId).ToHashSet();
        var heading = store.All().Where(j => j.Kind == IntentKind.Charging && j.ChargerCode == charger.Code && JobRules.IsActive(j.Status)
            && j.Status != JobStatus.InService && j.ClaimedBy is int r && !arrived.Contains(r)).ToList();
        var low = heading.Select(j => j.ClaimedBy!.Value).Where(r => !(builder.SocOf(r) >= cfg.Charging.ShutdownSoc)).ToList();
        if (low.Count > 0) return (null, low, []);
        var result = await disable().ConfigureAwait(false);
        if (!result.Accepted) return (result, [], []);
        foreach (var j in heading) await co.CancelJobCoreAsync(j.JobId, now, false, reason).ConfigureAwait(false);
        return (result, [], heading.Select(j => j.ClaimedBy!.Value).ToList());
    }

    // 人工结束充电的车：不再闲时充电，电量低于低电量线（或人工再派）才去充；只在内存，重启后恢复自动
    private readonly HashSet<int> _noIdleCharge = new();

    /// <summary>人工去充电：系统按自动充电同一规则选桩，充到 100%，中途不接任务</summary>
    public async Task<(bool Done, string Message)> GoAsync(int rms)
    {
        var c = cfg.Charging;
        if (!c.Enabled) return (false, "充电功能没有启用（Kernel:Charging:Enabled）");
        var snap = await co.BuildAsync().ConfigureAwait(false);
        if (!co.Recovered || snap.RunState != SiteRunState.Running) return (false, "调度内核还没恢复运行，请稍后再试");
        if (snap.Vehicles.FirstOrDefault(x => x.RmsId == rms) is not { } v) return (false, $"车 {rms} 未在内核登记");
        if (store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status)) is { } busy)
            return (false, busy.Kind == IntentKind.Charging
                ? $"车 {rms} 已经{(busy.Status == JobStatus.InService ? "在充电" : "在去充电的路上")}（充电位 {busy.ChargerCode}）"
                : $"车 {rms} 有作业 {busy.JobId}（{busy.Status}），做完或取消后再去充电");
        if (!DispatchEligibility.IsCandidate(v)) return (false, $"车 {rms} 不是空闲状态（{v.State}{(v.Blocks == VehicleBlock.None ? "" : "，" + v.Blocks)}），不能去充电");
        var energy = EnergyEstimator.Of(v, snap, c);
        if (energy.Wh is not double avail || energy.SocPercent is not double soc) return (false, $"车 {rms} 电量未知，不能去充电");
        if (soc >= 100) return (false, $"车 {rms} 电量已经是 100%");
        var pick = ChargerReach.Options(snap, co.PlannerFor(snap), v, c, new LayerCapacity(snap, cfg.Layer), cfg.Layer.AllowChangeLayer)
            .FirstOrDefault(o => o.Charger.OccupiedByRmsId == rms || (o.Charger.OccupiedByRmsId is null ? 0 : 1) + o.Charger.QueueLength < 1 + c.MaxQueueLength);
        if (pick is null) return (false, "没有空闲又能到的充电位");
        if (avail < pick.EtoWh) return (false, $"车 {rms} 电量 {soc:F0}% 不够开到充电位 {pick.Charger.Code}，请到现场处理");
        var submits = new List<(string, int, SubmitStatus Status, string Reason)>();
        var notes = new List<string>();
        await StartChargingAsync(snap, rms, pick.Charger.Code, urgent: true, full: true, submits, notes).ConfigureAwait(false);
        co.AddReport(new RoundReport(snap.NowTick, null, null, Array.Empty<ChargingAdvice>(), submits, notes));
        if (!store.All().Any(j => j.ClaimedBy == rms && j.Kind == IntentKind.Charging && JobRules.IsActive(j.Status)))
            return (false, submits.Count > 0 ? submits[0].Reason : string.Join("；", notes));
        return (true, submits.Count == 0 ? $"车 {rms} 已在充电位 {pick.Charger.Code} 上，开始充电"
            : $"车 {rms} 去充电位 {pick.Charger.Code} 充电，充到 100% 或人工结束{(submits[0].Status == SubmitStatus.Queued ? "；路线正在排队，条件满足后自动出发" : "")}");
    }

    /// <summary>电量低于低电量线（或电量未知）时返回说明，够用返回 null</summary>
    public string? LowSoc(int rms) => builder.SocOf(rms) is var soc && soc >= cfg.Charging.ChargeThreshold ? null
        : $"车 {rms} 电量 {(soc is double v ? $"{v:F0}%" : "未知")}，低于低电量线 {cfg.Charging.ChargeThreshold:F0}%";

    /// <summary>人工结束充电：在桩上的离桩到停车点，还在路上的取消。之后不再闲时充电，见 _noIdleCharge</summary>
    public async Task<(bool Done, string Message)> EndAsync(int rms, int now)
    {
        if (store.All().FirstOrDefault(j => j.ClaimedBy == rms && j.Kind == IntentKind.Charging && JobRules.IsActive(j.Status)) is not { } job)
            return (false, $"车 {rms} 没有在充电，也没有去充电");
        double low = cfg.Charging.ChargeThreshold;
        if (LowSoc(rms) is { } lowSoc) return (false, $"{lowSoc}，结束后马上又会去充，请充到 {low:F0}% 以上再结束");
        const string why = "人工结束充电";
        var snap = await co.BuildAsync().ConfigureAwait(false);
        string? failed;
        if (job.Status == JobStatus.InService)
            failed = await LeaveChargerAsync(snap, rms, why, why, [], []).ConfigureAwait(false);
        else if (snap.Chargers.Any(ch => ch.Code == job.ChargerCode && ch.CellIdx == snap.Vehicles.FirstOrDefault(v => v.RmsId == rms)?.Pose.CellIdx))
            failed = $"车 {rms} 刚到充电位，正在开始充电，请稍后再结束";   // 这时只取消作业，车会留在桩上又自动充起来
        else
            failed = await co.CancelJobCoreAsync(job.JobId, now, false, why).ConfigureAwait(false) is { State: CancelJobState.Rejected } r ? r.Reason : null;
        if (failed is not null) return (false, failed);
        _noIdleCharge.Add(rms);
        co.MarkDirty();
        return (true, $"车 {rms} 已结束充电；电量低于 {low:F0}% 才会再自动去充");
    }

    /// <summary>车到达充电位（业务/适配层确认 ChargingStart）。</summary>
    public async Task ConfirmStartedAsync(string jobId, int now)
    {
        if (store.Get(jobId) is { ClaimedBy: int rms } j
            && await store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.Dispatched, JobStatus.InService, now).ConfigureAwait(false))
            await RecordChargeAsync(store.ChargeStartedAsync(j, builder.SocOf(rms)), jobId, now).ConfigureAwait(false);
    }

    /// <summary>充电记录只供统计：写失败只告警，不影响充电与调度</summary>
    private async Task RecordChargeAsync(Task write, string jobId, int now)
    {
        try { await write.ConfigureAwait(false); }
        catch (Exception ex) { co.AddAlarm($"[{now}] 充电记录没写上（{jobId}）：{ex.GetBaseException().Message}"); }
    }

    /// <summary>记录每辆车从何时起空闲：内核侧空闲可派且无活动认领；一旦有认领 / 路线就清掉重新计时</summary>
    public void TrackIdle(SiteSnapshot ks)
    {
        var claimed = store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).Select(j => j.ClaimedBy!.Value).ToHashSet();
        var idle = StrategySnapshotBuilder.IdleVehicleIds(ks).Where(r => !claimed.Contains(r)).ToHashSet();
        foreach (var r in _idleSince.Keys.Where(r => !idle.Contains(r)).ToList()) _idleSince.Remove(r);
        var now = nowUtc();
        foreach (var r in idle) _idleSince.TryAdd(r, now);
    }

    /// <summary>可让出的充电作业：已到桩充电中、不是强制充满、电量已达工作电量</summary>
    public IEnumerable<JobRecord> Interruptible() => store.All().Where(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService
        && j.ClaimedBy is int r && !JobRules.IsFullChargeJob(j.JobId) && builder.SocOf(r) >= cfg.Charging.WorkSoc);

    /// <summary>选车用快照：可让出的充电车按"无活动认领"呈现（只影响选车；真正认领前由 YieldAsync 结束充电）</summary>
    public StrategySnapshot WithInterruptible(StrategySnapshot snap)
    {
        var ids = Interruptible().Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        return ids.Count == 0 ? snap : snap with { Vehicles = snap.Vehicles.Select(v => v.ActiveClaimJobId is { } id && ids.Contains(id)
            ? v with { ActiveClaimJobId = null, ActivePurpose = null } : v).ToList() };
    }

    /// <summary>车被作业叫走：结束它的闲时充电（作废、不计充电次数）。没在充电直接返回 true；不可让出返回 false</summary>
    public async Task<bool> YieldAsync(int rms, int now, string forJob, List<string> notes)
    {
        var j = store.All().FirstOrDefault(x => x.ClaimedBy == rms && x.Kind == IntentKind.Charging && JobRules.IsActive(x.Status));
        if (j is null) return true;
        if (!Interruptible().Any(x => x.JobId == j.JobId)
            || !await store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, $"被 {forJob} 叫走").ConfigureAwait(false))
        {
            notes.Add($"{forJob}→车{rms} 充电作业 {j.JobId} 不能让出，本行作废");
            return false;
        }
        await gateway.CloseClaimAsync(siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
        notes.Add($"车{rms} 结束闲时充电（{j.JobId}），去做 {forJob}");
        return true;
    }

    /// <summary>
    /// 充电评估（独立周期 EvalPeriodSeconds，不在派车轮里）：结束充电 → 告警 → 按档位派车去充 → 满电空闲车离桩。
    /// 场地非运行、重启对账未完成时不评估。
    /// </summary>
    public async Task RoundAsync()
    {
        var c = cfg.Charging;
        if (!c.Enabled || !co.Recovered) return;
        var utc = nowUtc();
        if (utc < _chargeNextEvalUtc) return;
        _chargeNextEvalUtc = utc.AddSeconds(c.EvalPeriodSeconds);
        var snap = await co.BuildAsync().ConfigureAwait(false);
        if (snap.RunState != SiteRunState.Running) return;

        var notes = new List<string>();
        var submits = new List<(string, int, SubmitStatus, string)>();
        var planner = co.PlannerFor(snap);
        var forceFull = _chargeCounts.Where(x => c.ForceFullEvery > 0 && x.Value >= c.ForceFullEvery).Select(x => x.Key).ToHashSet();
        var charging = store.All().Where(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService && j.ClaimedBy is not null).ToList();
        foreach (var id in _chargeSince.Keys.Except(charging.Select(j => j.JobId)).ToList()) _chargeSince.Remove(id);
        foreach (var j in charging) _chargeSince.TryAdd(j.JobId, utc);
        // 充电中的车被遥控开走：车停稳、位置已确认，却不在桩上，电量充不满就永远不会结束，这里作废；下一次评估再按电量决定去不去充
        foreach (var j in charging)
        {
            if (snap.Vehicles.FirstOrDefault(x => x.RmsId == j.ClaimedBy) is not { RouteId: null, State: VehicleState.Idle or VehicleState.Working } v
                || (v.Pose.Layer, v.Pose.CellIdx) == (j.Pickup.Layer, j.Pickup.CellIdx)) continue;
            string why = $"车{v.RmsId} 没充完就离开了充电位 {j.ChargerCode}";
            await co.CloseAndReleaseAsync(j.JobId, j.ClaimVersion, snap.NowTick, why).ConfigureAwait(false);
            co.AddAlarm($"[{snap.NowTick}] {why}，充电作业 {j.JobId} 已自动作废");
        }
        // 人工结束充电的车一直按"刚建议过"算：只压闲时充电，低电量照样去充。没能离桩、还停在桩上的不算，接着充
        var chargers = snap.Chargers.Select(ch => ch.CellIdx).ToHashSet();
        var lastAdvice = new Dictionary<int, int>(_lastAdvice);
        foreach (var v in snap.Vehicles.Where(v => _noIdleCharge.Contains(v.RmsId) && !chargers.Contains(v.Pose.CellIdx))) lastAdvice[v.RmsId] = snap.NowTick;
        var advices = policy.Advise(snap, planner, new ChargingMemory(lastAdvice, _lastUnreachable, _idleSince, forceFull,
            charging.GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => _chargeSince[g.First().JobId])));
        CheckChargeStall(utc, snap.NowTick);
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
                    co.AddAlarm($"[{snap.NowTick}] 车{a.RmsId} {a.Level}：{a.Reason}");
                    break;
            }
        }
        var locked = snap.Vehicles.Where(v => v.ActiveClaimJobId is not null || v.RouteId is not null || v.Blocks != VehicleBlock.None || co.JammedIdle(v.RmsId))
            .Select(v => v.RmsId).ToHashSet();
        var go = advices.Where(a => a.Level is ChargingLevel.MustCharge or ChargingLevel.ShouldCharge && a.ChargerCode is not null).ToDictionary(a => a.RmsId);
        foreach (var m in IntentArbiter.Arbitrate(go.Values.Select(a => new IntentCandidate(a.RmsId,
                     a.Level == ChargingLevel.MustCharge ? IntentSource.MustCharge : IntentSource.ShouldCharge, a.ChargerCode!)), locked))
            await StartChargingAsync(snap, m.RmsId, m.Key, m.Source == IntentSource.MustCharge, go[m.RmsId].FullCharge, submits, notes).ConfigureAwait(false);

        foreach (var a in advices.Where(a => a.Level == ChargingLevel.SwapOut && !co.JammedIdle(a.RmsId) || a.Level == ChargingLevel.LeaveCharger && !locked.Contains(a.RmsId)))
            await LeaveChargerAsync(snap, a.RmsId, a.Level == ChargingLevel.SwapOut ? "换桩让位" : "满电离桩", a.Reason, submits, notes).ConfigureAwait(false);
        if (submits.Count > 0 || notes.Count > 0)
            co.AddReport(new RoundReport(snap.NowTick, null, null, advices, submits, notes));
    }

    /// <summary>充电中电量长时间没变化：告警一次（电量变化后重新计时）</summary>
    private void CheckChargeStall(DateTime utc, int nowTick)
    {
        double limit = cfg.Charging.StallAlarmMinutes;
        if (limit <= 0) return;
        var active = store.All().Where(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService && j.ClaimedBy is not null)
            .GroupBy(j => j.ClaimedBy!.Value).ToDictionary(g => g.Key, g => g.First().JobId);
        foreach (var r in _chargeProgress.Keys.Where(r => !active.ContainsKey(r)).ToList()) _chargeProgress.Remove(r);
        foreach (var (rms, jobId) in active)
        {
            if (builder.SocOf(rms) is not double soc) continue;
            if (!_chargeProgress.TryGetValue(rms, out var p) || p.JobId != jobId || p.Soc != soc) { _chargeProgress[rms] = (jobId, soc, utc, false); continue; }
            if (p.Alarmed || (utc - p.SinceUtc).TotalMinutes < limit) continue;
            _chargeProgress[rms] = p with { Alarmed = true };
            co.AddAlarm($"[{nowTick}] 车{rms} 充电异常：电量停在 {soc:F0}% 已 {(utc - p.SinceUtc).TotalMinutes:F0} 分钟（{jobId}），请检查充电桩与车辆");
        }
    }

    /// <summary>刚评估过没有能去的桩，还在冷却时间里</summary>
    public bool RecentlyUnreachable(int rms, int now) => _lastUnreachable.TryGetValue(rms, out int t) && now - t < cfg.Charging.CooldownTicks;

    /// <summary>电量低于关机保护线，不能再叫它动</summary>
    public bool TooLowToMove(int rms) => cfg.Charging.Enabled && builder.SocOf(rms) < cfg.Charging.ShutdownSoc;

    /// <summary>
    /// 离桩：满电的空闲车、让给低电量车的、人工结束充电的（还在充的先选好停点再结束充电，不计充电次数）。没有能停的点则告警并留在原地。
    /// 返回没能离开的原因，null = 已出发
    /// </summary>
    private async Task<string?> LeaveChargerAsync(StrategySnapshot snap, int rms, string what, string reason,
        List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var v = snap.Vehicles.First(x => x.RmsId == rms);
        if (await co.ParkingGoalAsync(v.RmsId, avoid: co.LaneCells(v.Pose.CellIdx).ToHashSet()).ConfigureAwait(false) is not { } goal)
        {
            string stay = $"第 {v.Pose.Layer} 层没有能停的点，暂留在充电桩";
            if (RecentlyUnreachable(v.RmsId, snap.NowTick)) return stay;
            _lastUnreachable[v.RmsId] = snap.NowTick;
            co.AddAlarm($"[{snap.NowTick}] 车{v.RmsId} 该离桩（{reason}），但{stay}");
            return stay;
        }
        if (store.All().FirstOrDefault(j => j.ClaimedBy == v.RmsId && j.Kind == IntentKind.Charging && j.Status == JobStatus.InService) is { } j)
        {
            if (!await store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, snap.NowTick, reason).ConfigureAwait(false)) return "充电作业状态刚变化，请再试一次";
            await gateway.CloseClaimAsync(siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
            snap = await co.BuildAsync().ConfigureAwait(false);
            v = snap.Vehicles.First(x => x.RmsId == rms);
            co.AddAlarm($"[{snap.NowTick}] {what}：车{v.RmsId} {reason}");
        }
        var o = await co.StartIdleMoveAsync(snap, v, co.NewParkJobId(v.RmsId), goal, DispatchPurpose.Relocation, what).ConfigureAwait(false);
        if (o is null) return "离桩移位没有认领到车";
        submits.Add((DispatchCoordinator.ParkJobPrefix + v.RmsId, v.RmsId, o.Status, o.Reason));
        notes.Add($"车{v.RmsId} {what} → 格 {goal.CellIdx}：{o.Status}");
        return o.Status == SubmitStatus.Rejected ? "离桩路线被拒：" + o.Reason : null;
    }

    private async Task StartChargingAsync(StrategySnapshot snap, int rms, string chargerCode, bool urgent, bool full, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        var ch = snap.Chargers.First(c => c.Code == chargerCode);
        var v = snap.Vehicles.First(x => x.RmsId == rms);
        string jobId = $"{(full ? JobRules.FullChargePrefix : JobRules.ChargePrefix)}{rms}-{co.JobStamp}-{++_chargeSeq}";   // 序号保证同一秒建两张也不撞号
        await store.AddAsync(new JobRecord
        {
            JobId = jobId, Kind = IntentKind.Charging, Pickup = new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }),
            Dropoff = new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }), Priority = urgent ? 100 : 0, OrderTimeUtc = nowUtc(),
            ChargerCode = chargerCode, Abortable = !urgent,
        }).ConfigureAwait(false);
        var claim = await store.TryClaimAsync(jobId, 1, rms, snap.NowTick).ConfigureAwait(false);
        if (!claim.Success)
        {
            // 认领失败时把刚建的充电意图作废，不留 New 状态的孤儿记录
            await store.TransitionAsync(jobId, 0, JobStatus.New, JobStatus.Cancelled, snap.NowTick).ConfigureAwait(false);
            notes.Add($"充电认领失败 车{rms}：{claim.Reason}");
            return;
        }
        _lastAdvice[rms] = snap.NowTick;
        _noIdleCharge.Remove(rms);
        // 车已停在这个桩上：不用移动，直接进入充电中（停在桩上由车自己控制充电，协议没有单独的充电指令）
        if (v.Pose.Layer == ch.Layer && v.Pose.CellIdx == ch.CellIdx)
        {
            if (await store.TransitionAsync(jobId, claim.ClaimVersion, JobStatus.Claimed, JobStatus.InService, snap.NowTick).ConfigureAwait(false))
                await RecordChargeAsync(store.ChargeStartedAsync(store.Get(jobId)!, builder.SocOf(rms)), jobId, snap.NowTick).ConfigureAwait(false);
            notes.Add($"车{rms} 原地充电（{chargerCode}）");
            return;
        }
        var job = store.Get(jobId)!;
        var req = new MoveRequest(siteId, claim.RequestId!, rms, jobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc, DispatchPurpose.Charging,
            job.Abortable, claim.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, null, "充电"));
        var o = await co.SubmitAsync(req, snap.NowTick).ConfigureAwait(false);
        submits.Add((jobId, rms, o.Status, o.Reason));
        if (o.Status == SubmitStatus.Rejected) await co.CloseAndReleaseAsync(jobId, claim.ClaimVersion, snap.NowTick, "充电提交被拒：" + o.Reason).ConfigureAwait(false);
        notes.Add($"车{rms} {(urgent ? "MustCharge" : "ShouldCharge")} → {chargerCode}：{o.Status}");
    }

    private async Task EndChargingAsync(int rms, int now, List<string> notes)
    {
        var j = store.All().FirstOrDefault(x => x.ClaimedBy == rms && x.Kind == IntentKind.Charging && JobRules.IsActive(x.Status));
        if (j is null) return;
        // 充电结束：业务完成 + 关闭认领；充电位按"车已离开"证据释放（快照中物理占用者即视为占桩）
        if (await store.CompleteAsync(j.JobId, j.ClaimVersion, now).ConfigureAwait(false))
        {
            await gateway.CloseClaimAsync(siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
            // 充电次数：正常充完 +1；充到 100% 清零（重启后由作业表按同一口径重新统计，见 LoadChargeCountsAsync）
            _chargeCounts[rms] = JobRules.IsFullChargeJob(j.JobId) ? 0 : _chargeCounts.GetValueOrDefault(rms) + 1;
            await RecordChargeAsync(store.ChargeEndedAsync(j.JobId, builder.SocOf(rms)), j.JobId, now).ConfigureAwait(false);
        }
        notes.Add($"车{rms} 充电结束（{j.JobId}，上次充满后已充 {_chargeCounts.GetValueOrDefault(rms)} 次）");
        co.MarkDirty();
    }
}
