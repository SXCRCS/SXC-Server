using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>空闲车的移动：让位、离开轨道、换层均衡，以及它们的到位收尾</summary>
public sealed partial class DispatchCoordinator
{
    private long _parkSeq;
    private readonly Dictionary<(int RmsId, string Why), (int Cell, int Scene, bool Gone)> _yielded = new();   // 空闲车为这个原因叫过让位：当时停在哪格、场上什么样、有没有出发
    private readonly Dictionary<int, (int Cell, string Code, string? JobId)> _cannotYield = new();   // 该让位却让不开的车：停在哪格、为什么（TaskWait 代码）、挡着哪一单

    // 层均衡：策略 + 防抖记忆（内存）+ 作业号序号 + 下次评估时刻（评估周期 EvalPeriodSeconds，按壁钟 UTC，与快照取数时钟同源）
    private readonly ILayerRebalancePolicy _layer;
    private readonly LayerRebalanceMemory _layerMemory = new();
    private long _layerSeq;
    private DateTime _layerNextEvalUtc = DateTime.MinValue;

    /// <summary>该层是否配了自由避让点（人工按层移车用，与层均衡同一配置）</summary>
    public bool LayerParkingConfigured(int layer) => LayerParking.Configured(_cfg.Layer, layer);

    /// <summary>人工按层移车选停车格：取一次策略快照，按层均衡同一规则（LayerParking.Pick）选；没有可用格返回 null</summary>
    public async Task<PoseGoal?> LayerParkingGoalAsync(int layer) =>
        LayerParking.Pick(await _builder.BuildAsync().ConfigureAwait(false), _map, _cfg.Layer, layer);

    /// <summary>可让出的移位：空闲车让位、离桩途中接到新单就直接去做，不必先到停点</summary>
    private IEnumerable<JobRecord> InterruptibleMoves() => _store.All().Where(j => (IsYieldJob(j) || IsParkJob(j)) && j.Status == JobStatus.Dispatched && j.ClaimedBy is not null);

    /// <summary>车被作业叫走：放掉它手上的让位、离桩移动或闲时充电，写成后做 then。手上没有这类作业的直接做；不可让出、没写成的不做</summary>
    private async Task ReleaseIdleJobAsync(int rms, int now, string forJob, List<string> notes, Func<Task> then)
    {
        if (InterruptibleMoves().FirstOrDefault(x => x.ClaimedBy == rms) is not { } move) { await _charging.YieldAsync(rms, now, forJob, notes, then).ConfigureAwait(false); return; }
        notes.Add($"车{rms} 不再去停点（{move.JobId}），直接去做 {forJob}");
        await SavedAsync(move.JobId, "让车去做 " + forJob, _store.ReleaseToPoolAsync(move.JobId, move.ClaimVersion, now, $"被 {forJob} 叫走"), () =>
        {
            _closeLater.Add((rms, move.JobId, move.ClaimVersion, move.RequestId!));
            return then();
        }).ConfigureAwait(false);
    }

    private readonly Dictionary<int, string> _starting = new();   // 车 → 最近一次给它建的移位、充电作业

    /// <summary>正在给这台车建移位、充电作业，还没写完库：先不再给它建别的</summary>
    internal bool Starting(int rms) => _starting.TryGetValue(rms, out var id) && _later.Busy(id);

    /// <summary>移位、充电共用：建意图作业 → 认领 → then，每一步写成了才做下一步，等写库时不占着锁</summary>
    internal async Task ClaimNewAsync(JobRecord job, int rms, int now, string what, Func<JobRecord, Task> then)
    {
        _starting[rms] = job.JobId;
        var add = _store.AddAsync(job);
        await AfterAsync(job.JobId, what, add, async () =>
        {
            await add.ConfigureAwait(false);
            var save = _store.TryClaimAsync(job.JobId, 1, rms, now);
            await AfterAsync(job.JobId, what, save, async () =>
            {
                var claim = await save.ConfigureAwait(false);
                if (!claim.Success) AddAlarm($"[{now}] {what}：车{rms} 认领失败：{claim.Reason}");
                else if (_store.Get(job.JobId) is { Status: JobStatus.Claimed } j) await then(j).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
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
    /// ③ 堵死过别的单、去充电等移动的空闲车，每台都叫。
    /// 同一台车为同一单只让一次；没让成的，场上变了再试，出发了又没走开的再叫。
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
        // 堵死过别的单（键 = 作业号）、去充电等移动（键 = “车N”）的空闲车：当时让不开的，场上变了再叫它让。停点避开被堵的那段路，不然挪了还是堵着
        bool Waiting(string key) => _store.Get(key) is { Status: JobStatus.New } || key.StartsWith(CarKeyPrefix, StringComparison.Ordinal) && _putBack.Barred(key) is not null;
        var jammed = _putBack.Blocking().Where(x => Waiting(x.Key) && idle.Contains(x.RmsId)).ToLookup(x => x.RmsId);
        foreach (var g in jammed) want.TryAdd(g.Key, $"{g.First().Key} 要走的路被它堵住");
        if (!IsDirty || had is not null)
            foreach (var v in ks.Vehicles.Where(v => idle.Contains(v.RmsId) && had?.Contains(v.RmsId) != false && !_traffic.Reserved.Contains(v.LastConfirmed.CellIdx)
                && (_map.Cells[v.LastConfirmed.CellIdx].Type is not (CellType.Cell or CellType.Charger) || _map.Cells[v.LastConfirmed.CellIdx].NoStop)))
                if (want.TryAdd(v.RmsId, OnTrack)) leaving.Add(v.RmsId);

        if (!IsDirty || had is not null) foreach (int r in _cannotYield.Keys.Where(r => want.GetValueOrDefault(r) is null or OnTrack).ToList()) _cannotYield.Remove(r);   // 不挡着了
        foreach (var k in _yielded.Keys.Where(k => k.Why != OnTrack && !Waiting(k.Why.Split(' ')[0])).ToList()) _yielded.Remove(k);
        int CellOf(int r) => ks.Vehicles.First(v => v.RmsId == r).LastConfirmed.CellIdx;
        // 出发了却还停在那一格的（路上出错、被撤回）、又停到轨道上的，再叫。没让成的、出发了又被堵死放回的，场上变了再叫；
        // 出发了、停在别的格又挡着同一单的（走到一半停下），也算没让成
        foreach (var (r, why) in want.ToList())
            if (_yielded.TryGetValue((r, why), out var at))
            {
                if (at.Gone && at.Cell != CellOf(r) && why != OnTrack) _yielded[(r, why)] = at = (CellOf(r), LayerScene(ks, r), false);
                if ((!at.Gone || JammedIdle(r)) && at.Scene == LayerScene(ks, r)) want.Remove(r);
            }
        if (want.Count == 0) return;

        var snap = await BuildAsync().ConfigureAwait(false);
        foreach (var (r, why) in want.Where(x => !Starting(x.Key)).OrderBy(x => x.Key)) await GuardCarAsync(r, "让位", async () =>
        {
            var v = snap.Vehicles.FirstOrDefault(x => x.RmsId == r);
            if (v is null || !DispatchEligibility.IsCandidate(v) || _map.Cells[v.Pose.CellIdx].Type == CellType.Charger) return;   // 已有任务 / 去充电的车自己会离开；桩上的车归充电管
            if (!CanMoveAside(v)) { NoteCannotYield(v, why, TaskWait.LowPower, now); return; }
            // 低电量又挡路：先去充电；充电评估说现在没有桩，才短距离挪开
            if (_cfg.Charging.Enabled && _builder.SocOf(r) < _cfg.Charging.ProtectSoc && !_charging.RecentlyUnreachable(r, now)) return;
            // 停在通道里的要让出整条通道；让过一次还挡着的，这一单的两条通道都不停，免得在两头来回让
            var (cell, scene) = (CellOf(r), LayerScene(ks, r));
            var both = _yielded.ContainsKey((r, why)) && _store.Get(why.Split(' ')[0]) is { } job ? LaneCells(job.Pickup.CellIdx).Concat(LaneCells(job.Dropoff.CellIdx)) : [];
            await MoveAsideAsync(v, why, leaving.Contains(r) ? null : LaneCells(v.Pose.CellIdx).Concat(both).Concat(jammed[r].SelectMany(x => x.Area)).ToHashSet(), now, gone => _yielded[(r, why)] = (cell, scene, gone)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private const string OnTrack = "停在轨道 / 站台上";

    /// <summary>这台车所在层的样子：各车的位置和状态、货、隔离和停用、任务占用。没变就不用再找一次停点</summary>
    private int LayerScene(SiteSnapshot ks, int rms)
    {
        var h = new HashCode();
        int layer = ks.Vehicles.First(v => v.RmsId == rms).LastConfirmed.Layer;
        foreach (var v in ks.Vehicles.Where(v => v.LastConfirmed.Layer == layer)) h.Add((v.RmsId, v.LastConfirmed.CellIdx, v.State));
        h.Add((WayScene(ks), _traffic));
        return h.ToHashCode();
    }

    /// <summary>能自己让开的空闲车：没有任务、不在桩上、电量够动</summary>
    private bool CanMoveAside(StrategyVehicle v) => DispatchEligibility.IsCandidate(v) && _map.Cells[v.Pose.CellIdx].Type != CellType.Charger && !_charging.TooLowToMove(v.RmsId);

    /// <summary>提前清通道：来车提交路线之前，先让它要去的通道里没有任务的空闲车离开，两台车同时走。选不出点不拦派车，之后照常排队、让位、报警。返回的任务 = 它们都提交了（不能拿着锁等）</summary>
    private async Task<Task> ClearLaneAsync(string jobId, int cell, IReadOnlySet<int> chosen, int now)
    {
        var lane = LaneCells(cell).ToList();
        if (!_cfg.Dispatch.YieldIdleBlockers || lane.Count == 0) return Task.CompletedTask;
        var snap = await BuildAsync().ConfigureAwait(false);
        var cars = snap.Vehicles.Where(v => !chosen.Contains(v.RmsId) && lane.Contains(v.Pose.CellIdx) && CanMoveAside(v) && !Starting(v.RmsId)).OrderBy(v => Math.Min(lane.IndexOf(v.Pose.CellIdx), lane.Count - 1 - lane.IndexOf(v.Pose.CellIdx))).ToList();
        if (cars.Count == 0) return Task.CompletedTask;
        await SendTrafficPlanAsync().ConfigureAwait(false);   // 刚认领的单也算进去，停点不会又选到它的通道里
        foreach (var v in cars) await GuardCarAsync(v.RmsId, "让位", () => MoveAsideAsync(v, $"停在 {jobId} 的通道里", lane.ToHashSet(), now)).ConfigureAwait(false);
        return Task.WhenAll(cars.Where(v => Starting(v.RmsId)).Select(v => _later.WhenDoneAsync(_starting[v.RmsId])));
    }

    /// <summary>让空闲车离开：请内核选停点并提交。avoid = 要让出来的格，null = 主动离开（选不出点不告警）；gone = 有了结论告诉它走没走成，出错、没写进库的不说，下一拍再来</summary>
    private async Task MoveAsideAsync(StrategyVehicle v, string why, IReadOnlySet<int>? avoid, int now, Action<bool>? gone = null)
    {
        if (await ParkingGoalAsync(v.RmsId, avoid: avoid).ConfigureAwait(false) is not { } goal)
        {
            if (avoid is not null) NoteCannotYield(v, why, TaskWait.NoSpot, now);
            gone?.Invoke(false);
            return;
        }
        string id = $"{YieldJobPrefix}{v.RmsId}-{JobStamp}-{++_parkSeq}";
        await StartIdleMoveAsync(v.RmsId, id, goal, DispatchPurpose.Relocation, "让位", now, async o =>
        {
            gone?.Invoke(o.Status is not (SubmitStatus.Queued or SubmitStatus.Rejected));
            if (o.Status == SubmitStatus.Queued && _store.Get(id) is { RequestId: { } rid } q)
            {
                // 内核暂时规划不出来（还有别的车挡着）：立即撤回，不占着认领
                await _gateway.CancelRequestAsync(rid).ConfigureAwait(false);
                await CloseAndReleaseAsync(q.JobId, q.ClaimVersion, now, "让位路线暂不可行，撤回").ConfigureAwait(false);
                if (avoid is not null) NoteCannotYield(v, why, TaskWait.NoPath, now);
                return true;
            }
            AddAlarm($"[{now}] 让位：车{v.RmsId} {why}，移到格 {goal.CellIdx}：{o.Status}{(o.Status == SubmitStatus.Rejected ? " " + o.Reason : "")}");
            return false;
        }).ConfigureAwait(false);
    }

    /// <summary>空闲车该让位却让不开：记下原因，任务上提示（HintCannotYield），场上变了会再试。同一格、同一个原因日志只记一条</summary>
    private void NoteCannotYield(StrategyVehicle v, string why, string code, int now)
    {
        bool known = _cannotYield.TryGetValue(v.RmsId, out var old) && (old.Cell, old.Code) == (v.Pose.CellIdx, code);
        _cannotYield[v.RmsId] = (v.Pose.CellIdx, code, _store.Get(why.Split(' ')[0])?.JobId);
        if (!known) AddAlarm($"[{now}] {why}：{Describe(new TaskWait(code, RmsId: v.RmsId))}");
    }

    /// <summary>挡着任务的空闲车让不开：任务上直接写是哪台车、为什么让不开，只提示不报警</summary>
    private void HintCannotYield(Dictionary<string, TaskWait> waits, SiteSnapshot ks)
    {
        foreach (var (r, x) in _cannotYield)
        {
            if (!ks.Vehicles.Any(v => v.RmsId == r && v.LastConfirmed.CellIdx == x.Cell)) continue;
            foreach (var (id, w) in waits.Where(w => w.Value.RmsId == r && w.Value.Code is TaskWait.Endpoint or TaskWait.Traffic).ToList()) waits[id] = w with { Code = x.Code };
            if (x.JobId is { } job && _store.Get(job) is { Status: JobStatus.New }) waits.TryAdd(job, new TaskWait(x.Code, RmsId: r));
        }
    }

    /// <summary>请内核选停点（空闲让位、主动离开、驮货等待、满电离桩共用）；选不出返回 null</summary>
    internal async Task<PoseGoal?> ParkingGoalAsync(int rms, int? goal = null, IReadOnlySet<int>? avoid = null, bool clearWay = false) =>
        await _gateway.PickParkingAsync(rms, goal, avoid, clearWay).ConfigureAwait(false) is int cell ? new PoseGoal(_map.LayerOf(cell), cell) : null;

    // 作业号前缀：层均衡意图 = IntentKind.Relocation + "LYR-" 前缀（与业务作业 RMS-、充电 CHG- 区分；业务桥接只认 RMS- / 充电，会跳过它）
    private const string LayerJobPrefix = "LYR-";
    // 满电离桩的移位作业号前缀（与层均衡共用 Relocation 意图和到位收尾）
    internal const string ParkJobPrefix = "PRK-";
    internal string NewParkJobId(int rms) => $"{ParkJobPrefix}{rms}-{JobStamp}-{++_parkSeq}";
    // 空闲占位车让位的移位作业号前缀
    private const string YieldJobPrefix = "YLD-";
    private static bool IsYieldJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(YieldJobPrefix, StringComparison.Ordinal);
    private static bool IsParkJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(ParkJobPrefix, StringComparison.Ordinal);
    private static bool IsLayerJob(JobRecord j) => j.Kind == IntentKind.Relocation && j.JobId.StartsWith(LayerJobPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 每拍调用（派车轮之后；到位收尾见 FinishIdleMovesAsync）：每 EvalPeriodSeconds 评估一次，策略给出的每台车都按充电同样的"建意图作业 → 认领 → 经 KernelMoveGateway 提交"发出。
    /// 与真实作业不冲突：认领后该车 ActiveClaimJobId 非空，派车策略不再选它；意图来源 LayerRebalance 优先级最低，由 IntentArbiter 在"仍然空闲的车"里裁决；
    /// 途中的自动调车数到 MaxConcurrentMoves 时不再发新的。dirty 且本拍没跑派车轮时让位（避免抢在待派作业之前挑走空闲车）。
    /// </summary>
    private async Task RebalanceLayersAsync(int nowTick, bool roundRan)
    {
        if (!_cfg.Layer.LayerRebalanceEnabled) return;
        if (IsDirty && !roundRan) return;
        var nowUtc = _nowUtc();
        if (nowUtc < _layerNextEvalUtc) return;
        if (_starting.Values.Any(_later.Busy)) return;   // 有车正在建移位、充电作业，还看不出它要去哪层：等它建好再算，不然会超每层上限、把保留层调空
        _layerNextEvalUtc = nowUtc.AddSeconds(Math.Max(1, _cfg.Layer.EvalPeriodSeconds));
        if (!_recovered) return;   // 重启对账完成前不派
        var snap = await BuildAsync().ConfigureAwait(false);
        if (snap.RunState != SiteRunState.Running) return;
        snap = _charging.WithInterruptible(snap);   // 闲充可让出的车也能被调去缺车的层
        int inFlight = _store.All().Count(j => IsLayerJob(j) && JobRules.IsActive(j.Status));
        var res = _layer.Advise(snap, _layerMemory, inFlight);
        foreach (var w in res.Warnings) AddAlarm($"[{snap.NowTick}] 层均衡：{w}");
        if (res.Advices.Count == 0) return;
        var locked = snap.Vehicles.Where(v => v.ActiveClaimJobId is not null || v.RouteId is not null || v.Blocks != VehicleBlock.None || JammedIdle(v.RmsId) || Starting(v.RmsId))
            .Select(v => v.RmsId).ToHashSet();
        var byVehicle = res.Advices.ToDictionary(a => a.RmsId);
        foreach (var w in IntentArbiter.Arbitrate(res.Advices.Select(a => new IntentCandidate(a.RmsId, IntentSource.LayerRebalance, $"{a.FromLayer}>{a.ToLayer}")), locked))
            await GuardCarAsync(w.RmsId, "调车", () => StartLayerRebalanceAsync(snap, byVehicle[w.RmsId])).ConfigureAwait(false);
    }

    /// <summary>发出层均衡移动：建意图作业 → 条件认领 → 经 KernelMoveGateway 提交（Purpose = LayerRebalance，跨层路线由内核运行时规划经提升机完成）；被拒则关闭认领作废</summary>
    private async Task StartLayerRebalanceAsync(StrategySnapshot snap, LayerRebalanceAdvice a)
    {
        await ReleaseIdleJobAsync(a.RmsId, snap.NowTick, "层均衡", new List<string>(), () =>
            StartIdleMoveAsync(a.RmsId, $"{LayerJobPrefix}{a.RmsId}-{JobStamp}-{++_layerSeq}", a.Goal, DispatchPurpose.LayerRebalance, "层均衡", snap.NowTick, o =>
            {
                AddAlarm($"[{snap.NowTick}] 层均衡：车{a.RmsId} 第 {a.FromLayer} 层 → 第 {a.ToLayer} 层（停车格 {a.Goal.CellIdx}）{a.Reason}：{o.Status}{(o.Status == SubmitStatus.Rejected ? " " + o.Reason : "")}");
                return Task.FromResult(false);
            })).ConfigureAwait(false);
    }

    /// <summary>空闲车移位（让位 / 层均衡 / 离桩共用）：建意图作业 → 条件认领 → 提交移动，每一步写成了才做下一步。settled 见 SubmitAsync；认领失败的不会调到它</summary>
    internal Task StartIdleMoveAsync(int rms, string jobId, PoseGoal goal, DispatchPurpose purpose, string what, int now, Func<SubmitOutcome, Task<bool>> settled) =>
        ClaimNewAsync(new JobRecord
        {
            JobId = jobId, Kind = IntentKind.Relocation, Pickup = goal, Dropoff = goal,
            Priority = -1, OrderTimeUtc = _nowUtc(), Abortable = true,   // Priority = -1：与真实作业抢路时最后让路
        }, rms, now, what, j => SubmitNewAsync(j, purpose, what, now, settled));

    /// <summary>提交刚认领的移位、充电；被拒的关闭认领、作废</summary>
    internal async Task SubmitNewAsync(JobRecord job, DispatchPurpose purpose, string what, int now, Func<SubmitOutcome, Task<bool>> settled)
    {
        var snap = await BuildAsync().ConfigureAwait(false);
        var req = new MoveRequest(_siteId, job.RequestId!, job.ClaimedBy!.Value, job.JobId, 1, job.Pickup, job.Priority, job.OrderTimeUtc, purpose,
            job.Abortable, job.ClaimVersion, snap.BuildId, snap.ConfigVersion, snap.Vehicles.First(x => x.RmsId == job.ClaimedBy).Generation, new RemainingIntentSpec(null, null, what));
        await SubmitAsync(req, now, async o =>
        {
            bool handled = await settled(o).ConfigureAwait(false);
            if (o.Status == SubmitStatus.Rejected) await CloseAndReleaseAsync(job.JobId, job.ClaimVersion, now, what + "提交被拒：" + o.Reason).ConfigureAwait(false);
            return handled;
        }).ConfigureAwait(false);
    }

    /// <summary>到位收尾：已下发的层均衡请求在内核侧完成（车到停车格）→ 作业完成 + 关闭认领；被拒 / 失败 / 排队超时由 Reconcile 统一收尾（移位意图不回池，作废）</summary>
    private async Task FinishIdleMovesAsync(int now)
    {
        await CloseReplacedClaimsAsync().ConfigureAwait(false);
        foreach (var j in _store.All().Where(j => j.Kind != IntentKind.Transport && j.Status == JobStatus.New && !Busy(j.JobId)))   // 建好了没认领成的充电、移位作业：作废；写库失败的下一拍再来
            await GuardAsync(j, "作废没认领成的移动", () => SavedAsync(j.JobId, "作废", _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.New, JobStatus.Cancelled, now))).ConfigureAwait(false);
        var moving = _store.All().Where(j => (IsLayerJob(j) || IsParkJob(j) || IsYieldJob(j)) && j.Status == JobStatus.Dispatched && j.RequestId is not null && !Busy(j.JobId)).ToList();
        if (moving.Count == 0) return;
        var states = await _gateway.QueryRequestsAsync(moving.Select(j => j.RequestId!)).ConfigureAwait(false);
        foreach (var j in moving) await GuardAsync(j, "到位收尾", async () =>
        {
            if (!states.TryGetValue(j.RequestId!, out var st) || st != RequestState.Completed) return;
            await SavedAsync(j.JobId, "到位收尾", _store.CompleteAsync(j.JobId, j.ClaimVersion, now), async () =>
            {
                await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false);
                AddAlarm($"[{now}] {(IsParkJob(j) ? "离桩" : IsYieldJob(j) ? "让位" : "层均衡")}：车{j.ClaimedBy} 已到位（{j.JobId}，停车格 {j.Pickup.CellIdx}）");
                IsDirty = true;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
