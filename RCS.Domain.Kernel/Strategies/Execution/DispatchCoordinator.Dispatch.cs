using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>派车轮：取快照、算、逐单复核提交</summary>
public sealed partial class DispatchCoordinator
{
    private int _lastRoundTick = int.MinValue / 2;
    private string _lastWorkSig = "";   // 上一拍的可派作业 + 空闲车签名（自动置脏用）
    private int _retryAtTick = int.MaxValue;                                  // 有单没派出时，下次兜底重算的拍
    private readonly Dictionary<string, int> _newSince = new(StringComparer.Ordinal);           // 作业进入 New 的拍（准入等待告警）
    // 已报过“等太久还没派车”的作业
    private readonly HashSet<string> _admissionAlarmed = new(StringComparer.Ordinal);

    /// <summary>可派作业（New 且前置满足，带版本）+ 内核空闲车集合的签名，二者任一变化就该重新派车</summary>
    // 空闲车集合取自传入的同一份内核快照，口径 = DispatchEligibility.IsIdle
    private string WorkSignature(SiteSnapshot ks)
    {
        var jobs = _store.All().Where(j => j.Status == JobStatus.New && j.PreconditionsMet && !_gated.Contains(j.JobId)).Select(j => $"{j.JobId}:{j.Version}{(_putBack.Barred(j.JobId) is { } cars ? "!" + string.Join("+", cars) : "")}");
        // 空闲车带上"是否低于低电量线"，闲充可让出的车单列：电量跨线后可派车集合变了，要重新派车
        var idle = StrategySnapshotBuilder.IdleVehicleIds(ks).Select(r => _cfg.Charging.Enabled && _builder.SocOf(r) < _cfg.Charging.ChargeThreshold ? $"{r}L" : $"{r}");
        // 起终点被占而挂起的单：占位车变了（开走 / 换了一辆 / 解除隔离）就重新算
        var quarantined = ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Cell).Select(l => l.Resource.CellIdx).ToHashSet();
        string Held(int cell) => string.Join("+", StrategySnapshotBuilder.HoldersOf(ks, cell)) + (quarantined.Contains(cell) ? "Q" : "");
        var waiting = WaitingJobs().Where(w => w.Skip.Blockers is not null).Select(w => $"{w.Job.JobId}@{Held(w.Job.Pickup.CellIdx)}/{Held(w.Job.Dropoff.CellIdx)}");
        // 设了上限的层：车数变了（有车离开，或停用了、不算本层的车）就重新算，等名额的单不用等兜底间隔
        var onLayer = (_cfg.Layer.MaxVehicles?.Keys ?? Enumerable.Empty<int>()).OrderBy(l => l).Select(l => ks.Vehicles.Count(v => v.LastConfirmed.Layer == l && v.State != VehicleState.Maintenance));
        return string.Join(",", _lead.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}:{x.Value.Priority}:{x.Value.Order.Ticks}")) + "|" + string.Join(",", onLayer) + "|" + string.Join(",", jobs) + "|" + string.Join(",", waiting) + "|" + string.Join(",", idle) + "|" + string.Join(",", _charging.Interruptible().Concat(InterruptibleMoves()).Select(j => j.ClaimedBy));
    }

    // 传入策略配置，试算才按 AllowChangeLayer 做跨层估算（本层 → 梯口 + 乘梯 + 目标层梯口 → 终点）
    public ITrialPlanner PlannerFor(StrategySnapshot snap, CancellationToken stop = default) => new SnapshotTrialPlanner(_map, _models, snap, _cfg.Charging.EffectivePower, _cfg, _reach, stop);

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
        // 充电不在派车轮里算（见 ChargingService.RoundAsync）；闲充且达到工作电量的车按空闲车参与选车，选中后提交前先结束充电
        snap = ForDispatch(snap);
        _satOut = _sitOut.Count > 0;
        if (_satOut) snap = snap with { Vehicles = snap.Vehicles.Select(v => _sitOut.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.Frozen } : v).ToList() };
        _sitOut.Clear();
        _retryAtTick = int.MaxValue;
        _roundRunning = true;
        Volatile.Write(ref _round, Task.Run(() => RunRoundAsync(snap)));
        return true;
    }

    private readonly HashSet<int> _sitOut = new();   // 等写库以后才提交、又被内核拒绝的车：下一轮不参加，不然原样再选出同一对、再被拒一次
    private bool _satOut;                            // 这一轮有没有这样的车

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
            // 刚被内核拒绝的车本轮不再参与：输入没变，不排除就会原样再选出同一对、再被拒一次
            var rejRms = result.Assignments.Where(a => rejected.Contains(a.JobId)).Select(a => a.RmsId).ToHashSet();
            fresh = fresh with { Vehicles = fresh.Vehicles.Select(v => rejRms.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.Frozen } : v).ToList() };
            // 过半 → 重取快照重派残余集合；否则只对被拒作业在残余未用车上补配一次。已 Accepted/Queued/未知的车不动（它们已有认领）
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
        // 记录 New 起始拍与最近跳过原因，供 AdmissionWaitExceeded 告警
        CheckAdmissionWait(snap, result);

        // 没派出的单不再立即重算整轮（同样的输入只会得到同样的结果）：没算完的短间隔重试，确定派不出的等变化 + 长间隔兜底；没有空闲车时只等变化
        var left = _store.All().Where(j => j.Status == JobStatus.New && j.Kind == IntentKind.Transport && j.PreconditionsMet && !_gated.Contains(j.JobId)).Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        bool unsubmitted = _satOut || result.Assignments.Any(x => left.Contains(x.JobId));   // 有车这一轮没让参加：不能当成没有空闲车，过会儿让它再试
        _retryAtTick = left.Count == 0 || (result.Scope.CandidateRmsIds.Count <= result.Assignments.Count && !unsubmitted) ? int.MaxValue
            : ks.NowTick + (result.IsComplete && !unsubmitted ? _cfg.Dispatch.RetryWaitingTicks : _cfg.Dispatch.RetryIncompleteTicks);
        AddReport(new RoundReport(snap.NowTick, result, repair, Array.Empty<ChargingAdvice>(), submits, notes));
        _roundRunning = false;
        if (!_stop.IsCancellationRequested && !DispatchPaused) await AfterRoundAsync(ks, ks.NowTick, snap).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 逐个处理建议：① 核验依据 → 作业库条件认领 ② 经授权入口提交 ③ 按结果确认/释放。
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
        {
            bool go = true;   // 一单出错只跳过它自己，后面的单照派；已经认领了的由下一拍对账收尾
            bool ok = await LockedAsync(() => GuardAsync(CarKeyPrefix + a.RmsId, a.RmsId, $"车 {a.RmsId}", " ", $"派单 {a.JobId} ", async () => go = await CommitAsync(a, chosen, rejected, submits, notes).ConfigureAwait(false))).ConfigureAwait(false);
            if (!ok) IsDirty = true;
            if (!go) return (rejected, true);
        }
        return (rejected, false);
    }

    /// <summary>复核并提交一单（执行器锁内）；返回 false 表示其余各单都不再提交。freed = 车手上的让位、充电刚放掉，写成后回来接着派</summary>
    private async Task<bool> CommitAsync(Assignment a, IReadOnlySet<int> chosen, HashSet<string> rejected, List<(string, int, SubmitStatus, string)> submits, List<string> notes, bool freed = false)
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
        // 局部依据：只校验本行涉及的车（其他车有变化不影响本行）
        // 正在让位、离桩途中的车一直在动，代次总在变：按现在的位置提交
        if (v is null || v.Blocks != VehicleBlock.None || !freed && v.Generation != a.Basis.VehicleGeneration && !InterruptibleMoves().Any(j => j.ClaimedBy == a.RmsId))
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
        // 计算期间这一层的别的车可能坏了、走了：保留层最后 1 台能干活的车不叫走，口径同派车计算
        int home = v.Pose.Layer;
        if (home != pending.Pickup.Layer && _cfg.Layer.Reserved(home) && DispatchEligibility.Able(ForDispatch(cur), _cfg.Charging).Count(x => DispatchEligibility.FinalLayer(x) == home) <= 1)
        {
            notes.Add($"{a.JobId}→车{a.RmsId} 未提交：第 {home} 层是保留层，现在只剩这 1 台能干活");
            IsDirty = true;
            return true;
        }
        // 一条层间线只能有一台车：刚派出的前一单也可能要用这条线
        if (CheckStations && PortGate.IsPort(_map, pending.Pickup.CellIdx) && PortCar(pending, pending.Pickup, await _builder.CaptureAsync().ConfigureAwait(false)) is int inPort)
        {
            notes.Add($"{a.JobId}→车{a.RmsId} 未提交：要取货的层间线归车{inPort}");
            IsDirty = true;
            return true;
        }
        if (freed) { await ClaimAsync(a, chosen, cur, rejected, submits, notes).ConfigureAwait(false); return true; }
        // 车手上有让位、充电的先放掉。放开过锁的，本轮已经往下走了：从头复核，也不再记进本轮
        bool later = false;
        await ReleaseIdleJobAsync(a.RmsId, cur.NowTick, a.JobId, notes, () => later ? CommitAsync(a, chosen, [], [], [], freed: true) : ClaimAsync(a, chosen, cur, rejected, submits, notes)).ConfigureAwait(false);
        later = true;
        return true;
    }

    /// <summary>认领，写成后提交行走。认领还在写库时单和车都先算被占，锁放开，别的单照派</summary>
    private async Task ClaimAsync(Assignment a, IReadOnlySet<int> chosen, StrategySnapshot cur, HashSet<string> rejected, List<(string, int, SubmitStatus, string)> submits, List<string> notes)
    {
        bool later = false;
        void Turn()
        {
            if (_cfg.Dispatch.InOutRatio is { } ratio && cur.Jobs.FirstOrDefault(x => x.JobId == a.JobId) is { } done) _turns[done.Pickup.Layer] = _turns.GetValueOrDefault(done.Pickup.Layer).After(done.Flow, ratio);
        }
        var save = _store.TryClaimAsync(a.JobId, a.Basis.JobVersion, a.RmsId, cur.NowTick);
        bool now = await AfterAsync(a.JobId, "派单", save, async () =>
        {
            var claim = await save.ConfigureAwait(false);
            if (claim.Success) { await SubmitClaimedAsync().ConfigureAwait(false); return; }
            if (!later) { notes.Add($"{a.JobId}→车{a.RmsId} 认领失败：{claim.Reason}"); return; }
            AddAlarm($"{a.JobId}→车{a.RmsId} 认领失败，重新派车：{claim.Reason}");
            IsDirty = true;
        }).ConfigureAwait(false);
        later = true;
        if (now) return;
        submits.Add((a.JobId, a.RmsId, SubmitStatus.Unknown, "认领还在写库，写成后提交"));
        Turn();

        async Task SubmitClaimedAsync()
        {
            var job = _store.Get(a.JobId)!;
            var aside = await ClearLaneAsync(job.JobId, job.Pickup.CellIdx, chosen, cur.NowTick).ConfigureAwait(false);
            bool sent = await AfterAsync(a.JobId, "提交行走", aside, async () =>
            {
                if (_store.Get(a.JobId) is not { Status: JobStatus.Claimed } j || j.ClaimVersion != job.ClaimVersion) return;   // 等的这会儿被取消了
                var snap = later ? await BuildAsync().ConfigureAwait(false) : cur;
                var req = new MoveRequest(_siteId, j.RequestId!, a.RmsId, a.JobId, 1, j.Pickup, j.Priority, j.OrderTimeUtc,
                    DispatchPurpose.JobEmpty, j.Abortable, j.ClaimVersion, snap.BuildId, snap.ConfigVersion, snap.Vehicles.First(x => x.RmsId == a.RmsId).Generation,
                    new RemainingIntentSpec(j.Dropoff, MoveKind.DropOff, "段1取货后段2卸货"));
                var outcome = await SubmitAsync(req, later ? _tick : cur.NowTick).ConfigureAwait(false);
                if (!later) submits.Add((a.JobId, a.RmsId, outcome.Status, outcome.Reason));
                if (outcome.Status != SubmitStatus.Rejected) { if (!later) Turn(); return; }
                // 确定性拒绝：关闭整次认领，Closed 后条件释放回池（不刷新 OrderTimeUtc）；关闭未完成仍保留认领
                AddAlarm($"[{cur.NowTick}] {a.JobId} 派给车{a.RmsId} 被内核拒绝，重新派车：{outcome.Reason}");
                bool released = await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, cur.NowTick, "提交被拒：" + outcome.Reason, () => { if (later) IsDirty = true; return Task.CompletedTask; }).ConfigureAwait(false);
                if (released && !later) rejected.Add(a.JobId);
                else if (later || Busy(a.JobId)) _sitOut.Add(a.RmsId);
            }).ConfigureAwait(false);
            if (sent || later) return;
            later = true;
            submits.Add((a.JobId, a.RmsId, SubmitStatus.Unknown, "等通道里的车先出发，再提交"));
            Turn();
        }
    }

    /// <summary>提交行走。内核接下了、还在写库的，写成后再改作业状态。settled = 有了结论先问它，返回 true 表示它已经处理了这张单，不用再改状态</summary>
    internal async Task<SubmitOutcome> SubmitAsync(MoveRequest req, int now, Func<SubmitOutcome, Task<bool>>? settled = null)
    {
        _requests[req.RequestId] = req;
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        if (o.Saved is not { } saved) await SettleAsync().ConfigureAwait(false);
        else await AfterAsync(req.JobId!, "提交行走", saved, async () => { o = await saved.ConfigureAwait(false); await SettleAsync().ConfigureAwait(false); }, req.RequestId).ConfigureAwait(false);
        return o;

        async Task SettleAsync()
        {
            if (_store.Get(req.JobId!) is not { } claimed || claimed.ClaimVersion != req.ClaimVersion || claimed.RequestId != req.RequestId) return;   // 等写库这会儿放回、取消了
            var (cv, from) = (req.ClaimVersion, claimed.Status);
            if (o.BlockedBy is int ring && claimed.Segment == 1) _putBack.AddRing(BarKey(claimed), req.RmsId, ring, await _builder.CaptureAsync().ConfigureAwait(false), LaneCells);
            if (settled is not null && await settled(o).ConfigureAwait(false)) return;
            var save = o.Status switch
            {
                SubmitStatus.Accepted when from is JobStatus.Claimed or JobStatus.Queued => _store.TransitionAsync(req.JobId!, cv, from, JobStatus.Dispatched, now),
                SubmitStatus.Queued when from == JobStatus.Claimed => _store.TransitionAsync(req.JobId!, cv, from, JobStatus.Queued, now, j => j.QueuedSinceTick = now),
                SubmitStatus.Unknown => _store.TransitionAsync(req.JobId!, cv, from, from, now, j => j.UnknownSinceTick ??= now),   // 结果未知：保留认领与执行占用，按 RequestId 对账，不重派
                _ => null,
            };
            if (save is not null) await SavedAsync(req.JobId!, "提交行走", save).ConfigureAwait(false);
        }
    }

    private readonly HashSet<string> _gated = new(StringComparer.Ordinal);            // 现在不能派车的作业
    private readonly Dictionary<string, (int Priority, DateTime Order)> _lead = new(StringComparer.Ordinal);   // 别的单在等它先做完的作业 → 派车时按什么排：接过等它的那一单的先后；有车驮着货在等的排到最前

    private readonly HashSet<string> _ahead = new(StringComparer.Ordinal);            // 其中别的种类的单（直接或隔着几张）在等的：不受入库、出库、移库比例影响

    private readonly Dictionary<int, InOutTurn> _turns = new();   // 各层入库、出库、移库轮到谁；只在内存，重启从头轮

    private readonly LayerShortage _shortage = new();             // 哪些层缺车、没车等了多久

    /// <summary>快照 = 构造方快照 + 孤儿车冻结（孤儿请求车不派新单，等人工）。</summary>
    internal async Task<StrategySnapshot> BuildAsync()
    {
        var s = await _builder.BuildAsync().ConfigureAwait(false) with { InOut = new SortedDictionary<int, InOutTurn>(_turns) };
        s = s with { Jobs = s.Jobs.Select(j => _gated.Contains(j.JobId) ? j with { PreconditionsMet = false } : _lead.TryGetValue(j.JobId, out var lead) ? j with { Priority = lead.Priority, OrderTimeUtc = lead.Order, Awaited = _ahead.Contains(j.JobId) } : j)
            .Select(j => _putBack.Barred(j.JobId) is { } cars ? j with { Barred = cars } : j)
            .Select(j => _putBack.UnboundFrom(j.JobId) is int car ? j with { Unbound = car } : j).ToList() };
        HashSet<int> held;
        lock (_diagLock) held = [.. _orphans, .. _byHand.Keys];
        held.UnionWith(_store.All().Where(j => j.Status == JobStatus.ManualRequired).Select(j => j.ClaimedBy).OfType<int>());   // 手上的单待人工：处理完之前干不了活，本层不能指望它
        var holding = _holding.Keys.Select(id => _store.Get(id)?.ClaimedBy).OfType<int>().ToHashSet();   // 驮着货等终点的车：算本层有车（用户 2026-12-24 定）
        if (held.Count + holding.Count > 0) s = s with { Vehicles = s.Vehicles.Select(v => held.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.ManualRequired }
            : holding.Contains(v.RmsId) ? v with { Blocks = v.Blocks | VehicleBlock.Holding } : v).ToList() };
        return _shortage.Mark(s, _cfg);
    }

    /// <summary>等太久还没派车的告警：只报警，不改优先级；同一作业离开 New 前只报一次。</summary>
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

    // 作业最近一次跳过原因（告警文案用）
    private readonly Dictionary<string, SkippedJob> _lastSkip = new(StringComparer.Ordinal);

    /// <summary>每拍检查（不依赖派车轮：任务池"已确定不可行"时不会再置脏开轮，告警仍须按时发出）。</summary>
    private void AlarmAdmissionWait(int now)
    {
        var late = new List<(string Id, int Waited, SkippedJob Skip)>();
        foreach (var (id, since) in _newSince)
        {
            if (now - since < _cfg.Dispatch.AdmissionWaitLimitTicks || !_lastSkip.TryGetValue(id, out var sk) || sk.Reason is SkipReason.NotSelected or SkipReason.NoCandidateVehicle or SkipReason.LayerFull or SkipReason.LayerChangeHeld or SkipReason.Unbound or SkipReason.PreconditionNotMet) continue;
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

    /// <summary>派车用快照：可让出的充电车、移位车按空闲呈现；停在待派任务通道里、能让开的空闲车不算挡路（派出后先让它走，见 ClearLaneAsync）</summary>
    private StrategySnapshot ForDispatch(StrategySnapshot snap)
    {
        snap = _charging.WithInterruptible(snap);
        var moving = InterruptibleMoves().Select(j => j.JobId).ToHashSet(StringComparer.Ordinal);
        if (moving.Count > 0) snap = snap with { Vehicles = snap.Vehicles.Select(v => v.ActiveClaimJobId is { } id && moving.Contains(id) && v is { State: VehicleState.Working, Blocks: VehicleBlock.None }
            ? v with { State = VehicleState.Idle, RouteId = null, ActiveClaimJobId = null, ActivePurpose = null } : v).ToList() };
        if (!_cfg.Dispatch.YieldIdleBlockers) return snap;
        var lanes = snap.Jobs.Where(j => j.Status == JobStatus.New && j.PreconditionsMet).SelectMany(j => LaneCells(j.Pickup.CellIdx).Concat(LaneCells(j.Dropoff.CellIdx))).ToHashSet();
        var aside = snap.Vehicles.Where(v => lanes.Contains(v.Pose.CellIdx) && CanMoveAside(v)).Select(v => v.RmsId).ToHashSet();
        return aside.Count == 0 ? snap : snap with { Occupancy = snap.Occupancy.Where(o => !aside.Contains(o.RmsId) || o.To != Tick.Forever).ToList() };
    }
}
