using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 活性（方案 §7.3、§9、§1.3.5；【章节9-Shk-死锁与活性】）：定时拍里的检测与处置——
/// 停滞检测 DetectStalls、完成滞留 ScanFinishing、待重评估滞留 ScanPendingReeval；
/// 活性闭环 Liveness：等待图判环（WaitGraph）→ 牺牲车选择 → 重规划 / 临时避让，挂起超时绕行，晚点阻塞方重排 ResequenceLateBlockers；
/// 排队请求重试 RetryPendingMoves（场地变化版本号变化才重试）、重规划 TryReplan / ReplanWithOutcome、在线不变量检查 CheckInvariants。
/// 纯策略函数在 LivenessPolicy / LivenessRules，这里只做编排（收集输入 → 调策略 → 执行动作）。
/// LastEdges = 最近一次等待图的边（快照用，重建 / 重置时清空）；RetriedVersion = 上次重试排队请求时的场地变化版本号。
/// 只在循环线程上调用；只依赖避让、规划提交、执行跟踪、车辆 / 路线状态机、段许可、请求记账、资源租约、冻结与等待标记、内核 IO / 日志 / 拍号。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 13 步）自 SiteRuntime.Liveness 抽出，方法体原样搬移（_lastEdges → LastEdges，_retriedVersion → RetriedVersion），
/// 逻辑不变；定时拍入口 Pump 仍在 SiteRuntime。
/// </summary>
internal sealed class LivenessMonitor
{
    private readonly SiteMap _map;
    private readonly LaneIndex _lanes;
    private readonly KernelConfig _cfg;
    private readonly IVehicleCommandPort _cmd;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ReservationTable _table;
    private readonly CycleRegistry _cycleRegistry;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;
    private readonly VehicleFlags _flags;
    private readonly LeaseService _leases;
    private readonly PermitService _permits;
    private readonly RequestTracker _requests;
    private readonly RouteLifecycle _routes;
    private readonly VehicleLifecycle _life;
    private readonly ExecutionTracker _exec;
    private readonly RouteDispatcher _dispatch;
    private readonly EvasionService _evasion;
    private readonly List<PermitPush> _pushes;
    /// <summary>最近一次等待图的边（原 SiteRuntime._lastEdges）：判环时整体替换，快照拷贝，重建 / 重置时清空</summary>
    public List<WaitEdgeView> LastEdges = new();
    /// <summary>上次重试排队请求时的场地变化版本号（原 SiteRuntime._retriedVersion）</summary>
    public long RetriedVersion = -1;

    public LivenessMonitor(RuntimeContext ctx, VehicleFlags flags, LeaseService leases, PermitService permits, RequestTracker requests, RouteLifecycle routes, VehicleLifecycle life, ExecutionTracker exec, RouteDispatcher dispatch, EvasionService evasion)
    {
        _map = ctx.Map;
        _lanes = ctx.Lanes;
        _cfg = ctx.Cfg;
        _cmd = ctx.Cmd;
        _vehicles = ctx.Vehicles;
        _table = ctx.Table;
        _cycleRegistry = ctx.CycleRegistry;
        _state = ctx.State;
        _ticks = ctx.Ticks;
        _io = ctx.Io;
        _journal = ctx.Journal;
        _flags = flags;
        _leases = leases;
        _permits = permits;
        _requests = requests;
        _routes = routes;
        _life = life;
        _exec = exec;
        _dispatch = dispatch;
        _evasion = evasion;
        _pushes = ctx.Pushes;
    }

    /// <summary>
    /// yzc: 段许可更新 §8.9 开发规格 3.6-五：待重评估超时告警。在清单里 + 已停在许可末端 + 超过 PendingReevalTimeoutTicks 拍 → 告警一次；
    /// yzc: 限流：每个超时周期最多一次。不触发本车的挂起超时绕行（没有对端，绕也没用）。
    /// </summary>
    public void ScanPendingReeval(int now) {
        foreach (var v in _vehicles.Values) {
            if (!IsPendingLinger(v, now) || now - v.PendingAlarmTick <= _cfg.PendingReevalTimeoutTicks) continue;
            v.PendingAlarmTick = now;
            _journal.Raise(AlarmLevel.Warning, AlarmKind.NoBlockerLinger, v.RmsId,
                $"车{v.RmsId} 无阻塞方滞留：在待重评估清单里（{v.PendingCause}），停在第 {v.GrantedStep} 步已 {now - PendingWaitingSince(v)} 拍（阈值 {_cfg.PendingReevalTimeoutTicks}）");
        }
    }

    /// <summary>yzc: 段许可更新 待重评估且已停在许可末端、超过固定超时（#30）。对后车判"阻塞方是否卡住"时视同挂起超时（§8.9 开发规格 3.6-五）</summary>
    public bool IsPendingLinger(VehicleRuntime v, int now) =>
        v.PendingReeval && v.State == VehicleState.Working && v.Route != null && !v.HasUnwalkedResidual   // yzc: 【章节9.1-Shk-死锁与活性】L2：待重评估滞留按 c* 口径（原 Residual == null / g == c）
        && !v.HasUnwalkedGrant && now - PendingWaitingSince(v) > _cfg.PendingReevalTimeoutTicks;

    /// <summary>yzc: 段许可更新 待重评估车从哪一拍开始真正停着：进入清单时刻与到达许可末端时刻取较晚者</summary>
    public static int PendingWaitingSince(VehicleRuntime v) => Math.Max(v.PendingSinceTick, v.ConfirmedAtTick);

    private HashSet<int>? _liftCells;

    /// <summary>
    /// yzc: 停滞检测（方案 §6.3 影响二、§9.4）：只有手里有许可（GrantedStep > ConfirmedStep）才计停滞；
    /// yzc: 阈值 = ceil(下一动作拍数 × (1 + 缓冲)) + 观测补偿 ceil(上报周期 / 拍长) + 附加拍。超阈值 → 故障，占用冻结。
    /// </summary>
    public async Task DetectStallsAsync(int now) {
        // yzc: 【章节8.4-Shk-执行期占用】§9.4"仅 g > c* 或残余未走完才计停滞"：原实现只看当前路线，走残余段（多许可车被改路线后）卡住的车
        // yzc: 永远不计停滞、不告警不转故障，占用就一直挂着没人知道。现残余未走完时按残余下一动作计时，否则按当前路线
        foreach (var v in _vehicles.Values.Where(v => v.State == VehicleState.Working && v.Route != null
                     && (v.HasUnwalkedResidual || v.HasUnwalkedGrant)).ToList()) {   // yzc: 【章节8.4-Shk-执行期占用】S1：筛选改用 c* 口径，许可末端是原地步时 c 推不动，用 c 会误判停滞
            bool onResidual = v.HasUnwalkedResidual;
            var r = onResidual ? v.Residual!.Route : v.Route!;
            int c = onResidual ? v.Residual!.Confirmed : v.ConfirmedStep;
            int e = onResidual ? v.EffectiveResidualStep() : v.EffectiveConfirmedStep();   // yzc: 【章节8.4-Shk-执行期占用】S1：有效确认步 c*
            // yzc: 【章节9.4-Shk-死锁与活性】L6：阈值计算抽成 StallThresholdTicks（停滞与完成滞留共用，逐步规则不变；缓冲比例加载货加成），详见该函数注释
            // 下一步是进轿厢或乘梯：在等提升机，等多久都不算停滞（提升机坏了由人在任务中心结束换层）
            if (e + 1 <= r.LastStep && (r.Actions[e + 1]?.Kind == MoveKind.ChangeLayer || (_liftCells ??= _map.LiftCells()).Contains(r.Poses[e + 1].CellIdx))) continue;
            int threshold = StallThresholdTicks(v, r, c, e);
            int since = Math.Max(v.ConfirmedAtTick, v.LastGrantTick);
            if (now - since <= threshold) continue;
            if (_cfg.AutoRecoverOnReconnect) {   // 只告警、占用不动：车继续走就自动消除，停着且有空闲证据则按实际位置自动恢复
                if (v.IsStalled) continue;
                v.StallMark = v.ProgressMark;
                _state.ChangeVersion++;
                _journal.Raise(AlarmLevel.Warning, AlarmKind.VehicleStalled, v.RmsId,
                    $"车{v.RmsId} 停滞：路线 {r.RouteId} 已 {now - since} 拍（阈值 {threshold}）未确认到达第 {e + 1} 步，占用保持，等车继续走或报空闲后自动恢复");
                continue;
            }
            await _life.EnterFaultAsync(v, VehicleStateCause.Stalled, "停滞超时").ConfigureAwait(false);   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口（出待重评估清单、落库、审计）
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                onResidual   // yzc: 【章节8.4-Shk-执行期占用】残余段停滞单独说明：占用含旧路线残余，转故障后只能人工登记
                    ? $"车{v.RmsId} 停滞：旧路线 {r.RouteId} 残余许可到第 {v.Residual!.Granted} 步，但 {now - since} 拍（阈值 {threshold}）未确认到达第 {e + 1} 步且无停稳证据，转故障，占用（含残余）冻结，需人工"
                    : $"车{v.RmsId} 停滞：有许可到第 {v.GrantedStep} 步，但 {now - since} 拍（阈值 {threshold}）未确认到达第 {e + 1} 步，转故障，占用冻结");   // yzc: 【章节8.4-Shk-执行期占用】S1：文案改为有效确认步 +1
        }
    }

    /// <summary>
    /// yzc: 【章节9.1-Shk-死锁与活性】停滞 / 完成滞留共用的阈值（L6）：阈值基准 = (c, e+1] 各步耗时之和：(c, e] 的原地步取 max(车型动作耗时, 计划到达间隔)
    /// yzc: （等待步车型耗时为 0，只能看计划），下一移动步 e+1 只取车型动作耗时（与原口径一致；曾对移动步也取计划间隔，计划含递延等待会让停滞判定变慢，S-2 长跑吞吐回退，已收回）；act 为 null 按 0 计。
    /// yzc: 阈值 = ceil(基准 × (1 + 缓冲)) + 观测补偿 ceil(上报周期 / 拍长) + 附加拍；【章节9.4-Shk-死锁与活性】缓冲 = StallBufferRatio + 载货加成（§9.4，载货车动作波动更大）。
    /// yzc: c = 已确认步，e = 有效确认步 c*，r = 计时所依据的路线（当前路线或残余路线）
    /// </summary>
    public int StallThresholdTicks(VehicleRuntime v, Route r, int c, int e) {
        double baseTicks = 0;
        for (int s = c + 1; s <= e + 1 && s <= r.LastStep; s++) {
            double actTicks = 0;
            if (r.Actions[s] is { } act) {
                var ctx = new MotionContext(r.Poses[s - 1].Axis, v.Height, v.Load, true, v.TimingMultiplier);   // yzc: 编排层 #28
                actTicks = v.Model.GetDuration(act with { StopAtEnd = s == e + 1 }, ctx).TotalMilliseconds / _map.TickMs;
            }
            baseTicks += s <= e ? Math.Max(actTicks, VehicleRuntime.PlannedArrival(r, s) - VehicleRuntime.PlannedArrival(r, s - 1)) : actTicks;
        }
        double buffer = _cfg.StallBufferRatio + (v.Load == LoadState.Loaded ? _cfg.StallLoadedBonus : 0);   // yzc: 【章节9.4-Shk-死锁与活性】L6：载货加成
        return (int)Math.Ceiling(baseTicks * (1 + buffer))
             + (int)Math.Ceiling(v.Model.PositionReporting.ReportPeriodMs / _map.TickMs)
             + _cfg.StallExtraTicks;
    }

    /// <summary>yzc: 【章节9.4-Shk-死锁与活性】完成滞留候选：作业中、非收尾 / 非取消、无残余与附加冻结格、已许可到末步且有效确认步也在末步（c* = g = 末步）——只差一个终态</summary>
    public bool IsFinishCandidate(VehicleRuntime v) =>
        v.State == VehicleState.Working && v.Route is { } r && !v.IsClosing && !v.CancelRequested
        && v.Residual == null && v.ExtraCells.Count == 0
        && v.GrantedStep == r.LastStep && v.EffectiveConfirmedStep() == r.LastStep;

    /// <summary>yzc: 【章节9.4-Shk-死锁与活性】完成滞留告警阈值 = max(末步停滞阈值, ClosingStallTicks)（与收尾滞留同构）</summary>
    public int FinishWarnTicks(VehicleRuntime v) {
        var r = v.Route!;
        return Math.Max(StallThresholdTicks(v, r, v.ConfirmedStep, r.LastStep), _cfg.ClosingStallTicks);
    }

    /// <summary>yzc: 【章节9.4-Shk-死锁与活性】完成滞留从哪一拍起算：最近确认与最近签发取较晚者</summary>
    public static int FinishSince(VehicleRuntime v) => Math.Max(v.ConfirmedAtTick, v.LastGrantTick);

    /// <summary>yzc: 【章节9.4-Shk-死锁与活性】是否处于完成滞留（超告警阈值）：作为"阻塞方异常"的一种，让被它挡住的后车可以绕行</summary>
    public bool IsFinishLinger(VehicleRuntime v, int now) => IsFinishCandidate(v) && now - FinishSince(v) > FinishWarnTicks(v);

    /// <summary>
    /// yzc: 【章节9.4-Shk-死锁与活性】L5：完成滞留扫描（与 ScanClosing 同构）。到了末步迟迟没有终态：
    /// yzc: 超告警阈值 → Warning 告警 + 向适配层要一次终态（每条路线只要一次）；再超 ClosingFaultTicks（附录 A #30）→ 经迁移入口转故障（FinishTimeout）、
    /// yzc: 占用冻结不缩（只能人工登记），Critical 告警。超时只告警 / 转状态，从不缩小占用（§8.4 推论一）
    /// </summary>
    public async Task ScanFinishingAsync(int now) {
        foreach (var v in _vehicles.Values.Where(x => !x.IsFrozen && IsFinishCandidate(x)).ToList()) {
            var r = v.Route!;
            int since = FinishSince(v), warn = FinishWarnTicks(v);
            if (now - since <= warn) continue;
            if (v.FinishEvidenceRouteId != r.RouteId) {
                v.FinishEvidenceRouteId = r.RouteId;
                _journal.Raise(AlarmLevel.Warning, AlarmKind.VehicleStalled, v.RmsId,
                      $"车{v.RmsId} 完成滞留：路线 {r.RouteId} 已到末步 {r.LastStep}，{now - since} 拍没有终态（阈值 {warn}），要求适配层补报");
                AuditLiveness(LivenessEventKind.FinishLinger, new[] { v.RmsId }, v.RmsId, null,
                              $"路线 {r.RouteId} 已到末步 {now - since} 拍无终态（阈值 {warn}，计时起点 {since}），要求适配层补报终态");
                await _io.TryDeviceAsync(ct => _cmd.RequestStatusReportAsync(v.RmsId, ct), "补报状态", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} 完成滞留要终态的调用失败：{ex.Message}").ConfigureAwait(false);   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
                continue;   // yzc: 调用里同线程重入的终态事件可能已经结束了路线，下一拍再看
            }
            if (now - since <= warn + _cfg.ClosingFaultTicks) continue;
            await _life.EnterFaultAsync(v, VehicleStateCause.FinishTimeout, "完成滞留超时").ConfigureAwait(false);   // yzc: 唯一迁移入口
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                  $"车{v.RmsId} 完成滞留超时：路线 {r.RouteId} 已到末步 {now - since} 拍仍无终态（阈值 {warn}+{_cfg.ClosingFaultTicks}），转故障，占用冻结不释放，需人工确认后登记");
            AuditLiveness(LivenessEventKind.FinishTimeout, new[] { v.RmsId }, v.RmsId, null,
                          $"路线 {r.RouteId} 已到末步 {now - since} 拍仍无终态（阈值 {warn}+{_cfg.ClosingFaultTicks}），转故障，占用冻结");
        }
    }

    /// <summary>yzc: 【章节9.4-Shk-死锁与活性】结构化活性审计（L8 / L10）：不进业务写组，只进审计环</summary>
    public void AuditLiveness(LivenessEventKind kind, IReadOnlyList<int> members, int? victim, string? fp, string detail) =>
        _journal.Audit((seq, tick, utc) => new LivenessEvent(seq, tick, utc, kind, members, victim, fp, detail));

    /// <summary>
    /// yzc: 活性闭环（方案 §9.2，对照评审 S1）。两条规则，与阻塞车处于哪种冻结状态无关：
    /// yzc: ① 有环：环内优先序最低的合格车从 GrantedStep 重规划，把环内其他车占用当永久障碍（可同轴倒车退出），失败换下一台；
    /// yzc: ② 无环但挂起超时：阻塞方异常（冻结 / 收尾 / 已请求取消 / 无路线 / 待重评估滞留 / 完成滞留 / 自己也挂起超时）→ 被挡的车绕行；绕不开继续等并告警。
    /// yzc: 【章节9.1-Shk-死锁与活性】等待图改为与 / 或图（WaitGraph.Analyze）；【章节9.2-Shk-死锁与活性】环由环登记簿节流（首见告警一次、按 DeadlockRetryTicks 重试、首次全员失败升级一次）。
    /// </summary>
    public async Task LivenessAsync(int now) {
        // yzc: 等待图每拍由当前 Hold 派生，不单独维护，不会有残留边（§9.1）。只算真正停下来在等的车（IsWaiting）
        // yzc: 【章节9.1-Shk-死锁与活性】L1：节点带全部阻塞车与"全部 / 任一"语义；没有阻塞车的挂起（隔离格等）不入图；快照边每个阻塞车一条
        var nodes = _vehicles.Values.Where(v => IsWaiting(v) && v.HoldBlocker!.Blockers.Count > 0)
            .Select(v => new WaitNode(v.RmsId, v.HoldBlocker!.Blockers, WaitGraph.IsAnyOf(v.HoldBlocker.Reason), v.HoldBlocker.Step, v.HoldBlocker.Reason)).ToList();
        LastEdges = nodes.SelectMany(n => n.Blockers.Select(b => new WaitEdgeView(n.RmsId, b, n.Step, n.Reason))).ToList();
        var analysis = WaitGraph.Analyze(nodes);

        if (analysis.Cycles.Count == 0) _journal.ClearSite(AlarmKind.DeadlockDetected);

        var handled = new HashSet<int>();
        foreach (var (entry, isNew, attempt) in _cycleRegistry.Begin(analysis.Cycles, now)) {
            var members = entry.Cycle.Members; string fp = entry.Cycle.Fingerprint;
            foreach (var id in members) handled.Add(id);
            if (isNew) {
                _journal.Raise(AlarmLevel.Warning, AlarmKind.DeadlockDetected, null, $"检测到等待环：{string.Join(" → ", members.Select(id => "车" + id))}（{fp}）");
                AuditLiveness(LivenessEventKind.CycleDetected, members, null, fp, $"等待环首见，成员 {string.Join(",", members)}");
            }
            if (!attempt) continue;   // yzc: 【章节9.2-Shk-死锁与活性】L3：未到重试间隔，不重复尝试
            // yzc: 编排层 #19 防抖①：启动重规划前先给环内各车重评估一次，能签就不规划（环可能已因别处推进而自然解开）
            // yzc: 【章节9.2】探测顺序按统一优先序（KeyOf 升序 = 高优先先），高优先车先拿到新许可
            bool cycleGranted = false;
            foreach (var id in members.OrderBy(id => PermitService.KeyOf(_vehicles[id]))) {
                if (await TryGrantNowAsync(_vehicles[id]).ConfigureAwait(false)) { cycleGranted = true; break; }
            }
            if (cycleGranted) {
                AuditLiveness(LivenessEventKind.CycleResolved, members, null, fp, "重评估放行：环内有车拿到新许可，环自然解开，未重规划");
                _cycleRegistry.OnResolved(fp);
                continue;
            }
            // 环内别的车占着的格、它们的车号（编排层 #25：牺牲车规划 / 提交时排除环内其他车的软预约，它们的计划已经失真，真实占用仍永久挡）
            HashSet<int> CellsOf(int victim) => members.Where(id => id != victim).SelectMany(id => _vehicles[id].OccupiedCells()).ToHashSet();
            HashSet<int> OthersOf(int victim) => members.Where(id => id != victim).ToHashSet();
            // 按退让负担选谁退；不合格的带原因进审计
            var cands = VictimSelection.Order(members.Select(id => (V: _vehicles[id], Bad: VictimIneligibleReason(_vehicles[id]))).Select(x => new VictimCandidate(x.V.RmsId, PermitService.KeyOf(x.V), x.Bad,
                x.Bad is null ? _evasion.BurdenOf(x.V, CellsOf(x.V.RmsId), EvasionService.ConflictCellOf(x.V), OthersOf(x.V.RmsId)) : double.PositiveInfinity)));
            bool resolved = false;
            foreach (var cand in cands) {
                if (cand.Ineligible != null) continue;
                var victim = _vehicles[cand.RmsId];
                var trig = new EvasionTrigger(victim.HoldBlocker?.BlockedByRmsId, EvasionService.ConflictCellOf(victim));
                if (await TryReplanAsync(victim, CellsOf(victim.RmsId), "死锁解除", trig, OthersOf(victim.RmsId), cycleResolution: true).ConfigureAwait(false)) {
                    resolved = true;
                    AuditLiveness(LivenessEventKind.CycleResolved, members, victim.RmsId, fp, $"牺牲车 车{victim.RmsId} 重规划成功（第 {entry.Attempts + 1} 轮尝试）");
                    _cycleRegistry.OnResolved(fp);
                    break;
                }
            }
            if (resolved) { if (members.Count == 2) _evasion.HeadOn(_vehicles[members[0]]); continue; }
            // 环里的车都退不了：向外让挡住退路的车先走
            if (await _evasion.EvadeOutwardAsync(cands.Where(c => c.Ineligible == null).Select(c => _vehicles[c.RmsId]).ToList(), "死锁解除").ConfigureAwait(false)) { _cycleRegistry.OnResolved(fp); continue; }
            string why = string.Join("；", cands.Where(c => c.Ineligible != null).Select(c => $"车{c.RmsId}：{c.Ineligible}"));
            string detail = $"全员失败（第 {entry.Attempts + 1} 轮）" + (why.Length > 0 ? $"，不合格候选：{why}" : "");
            bool first = _cycleRegistry.OnFailed(entry, now, _cfg.DeadlockRetryTicks);
            if (first) {   // yzc: 【章节9.2-Shk-死锁与活性】L3：Critical 只在首次全员失败时发一次
                _journal.Raise(AlarmLevel.Critical, AlarmKind.DeadlockDetected, null, $"等待环 {string.Join("→", members)} 无法自动解除，需人工处理");
                AuditLiveness(LivenessEventKind.CycleEscalated, members, null, fp, detail);
            } else AuditLiveness(LivenessEventKind.CycleAttemptFailed, members, null, fp, detail);
        }

        await ResequenceLateBlockersAsync(now).ConfigureAwait(false);

        // yzc: 【章节9.2】批量规划先后按统一优先序（KeyOf 升序 = 作业优先级降序、创建时间升序、车号升序），与晚点重排写法一致
        foreach (var v in _vehicles.Values.Where(v => IsWaiting(v) && !handled.Contains(v.RmsId)).OrderBy(PermitService.KeyOf).ToList()) {
            // yzc: 清单是循环前取的，前面车 TryGrantNow / TryReplan 可能经 _flags.SetHold(null) 清掉本车挂起记录，这里重新判，避免空引用
            if (!IsWaiting(v) || v.HoldBlocker is not { } b) continue;
            // yzc: 【章节9.1-Shk-死锁与活性】L1：阻塞车列表 = 全部阻塞车（找不到的当 null：隔离格 / 已不存在）；阈值取各阻塞车阈值的最大值
            var blockers = b.Blockers.Select(id => _vehicles.TryGetValue(id, out var uu) ? uu : null).ToList();
            int threshold = HoldThresholdOf(b);   // yzc: 【章节9.2】抽成 HoldThresholdOf，与 BlockerStatusOf 判"自己也挂起超时"共用同一口径
            if (now - WaitingSince(v) <= threshold) continue;
            // yzc: 【章节9.2-Shk-死锁与活性】L4：阻塞方异常统一判定（LivenessRules.IsAbnormal）。"全部"边任一异常即绕行，"任一"边（区域满额）全部异常才绕行
            // yzc: 段许可更新 §8.9 开发规格 3.6-五：阻塞方在待重评估清单里且滞留超时，视同它自己的挂起也超时 → 本车可以绕行
            var statuses = blockers.Select(u => u is null ? (BlockerStatus?)null : BlockerStatusOf(u, now)).ToList();
            if (!LivenessRules.ShouldDetour(statuses, WaitGraph.IsAnyOf(b.Reason))) continue;
            // yzc: 阻塞方是停着的空闲车：内核不自行移车（移车是业务决策，§11.2C），发 BlockedByParked 告警交给业务层，自己按规则绕行
            // yzc: 避让模块：临时退让结束、等续程的车不是"停驻车"，内核自己会把它开走，不发移车告警
            foreach (var u in blockers)
                if (u != null && u.State == VehicleState.Idle && u.Route == null && u.Continuation == null)
                    _journal.Raise(AlarmLevel.Warning, AlarmKind.BlockedByParked, u.RmsId,
                        $"车{v.RmsId} 被停着的空闲车{u.RmsId}（Cell{u.LastConfirmed.CellIdx}）挡住已超时，请业务层安排移车");
            var found = blockers.Where(u => u != null).Select(u => u!).ToList();
            var obstacles = found.Count > 0 ? found.SelectMany(u => u.OccupiedCells()).ToHashSet() : new HashSet<int> { v.Route!.Poses[b.Step].CellIdx };
            // yzc: 避让模块（§11.3）：只有阻塞方会动、且它的剩余路线要经过本车占着的格时，本车临时退让才有用（让它过去）；
            // yzc: 阻塞方冻结 / 停着不动 / 隔离格，本车退让解不开，只绕行。多个阻塞车时取第一个满足条件的会动的阻塞车。
            // 阻塞方没有路线但有排队 / 续程目标也算会动：它脚下的格被本车的路线预定着，本车不让开它就规划不出来
            // （层间线上一台取完货要出来、一台带货要进去；或前车要进里格、后车预定了外格）。
            // 停着没有目标、又被堵着出不来的车也算（驮着货等终点能放的，充满了要离桩的）：本车不让开它就永远在那里
            var facing = found.FirstOrDefault(u => !u.IsFrozen && (u.Route != null ? _evasion.RemainingCells(u).Overlaps(v.OccupiedCells()) : RequestTracker.WaitingGoal(u) != null || _evasion.ShutInBy(u, v)));
            if (await TryGrantNowAsync(v).ConfigureAwait(false)) continue;   // yzc: 编排层 #19 防抖①：挂起超时启动绕行前先重评估，能签就不规划
            string who = found.Count == 0 ? "隔离格" : string.Join("、", found.Select(u => "车" + u.RmsId));
            // 绕不开、又和对面的车互相堵着：两台里退让负担小的退
            var outcome = await ReplanWithOutcomeAsync(v, obstacles, "挂起超时绕行").ConfigureAwait(false);
            if (outcome == ReplanOutcome.Failed && facing != null && await EvadeByBurdenAsync(v, facing, "挂起超时绕行").ConfigureAwait(false)) outcome = ReplanOutcome.Replanned;
            // yzc: 【章节9.2】闸门拒绝（距上次重规划不足 #19③）不是"绕不开"：不告警、不重置 HoldSinceTick、不写 HoldTimeoutStuck，下拍再判
            if (outcome == ReplanOutcome.Gated) continue;
            if (outcome == ReplanOutcome.Failed) {   // yzc: 【章节9.2】只有真正规划失败才走"绕不开继续等并告警"
                _journal.Raise(AlarmLevel.Warning, AlarmKind.PermitHoldTimeout, v.RmsId,
                    $"车{v.RmsId} 在第 {b.Step} 步挂起超时（{b.Reason}，阻塞方 {who}），绕不开，继续等待");
                v.HoldSinceTick = now;   // yzc: 限流：每个超时周期最多告警一次
                AuditLiveness(LivenessEventKind.HoldTimeoutStuck, b.Blockers, v.RmsId, null, $"第 {b.Step} 步 {b.Reason} 挂起超时（阈值 {threshold}），阻塞方 {who}，绕不开继续等待");
            } else AuditLiveness(LivenessEventKind.HoldTimeoutDetour, b.Blockers, v.RmsId, null, $"第 {b.Step} 步 {b.Reason} 挂起超时（阈值 {threshold}），阻塞方 {who}，绕行成功");
        }
        await BreakParkedStandoffsAsync(now).ConfigureAwait(false);
    }

    /// <summary>两台车互相堵着：退让负担小的一台临时退让，退不成再换另一台。返回有没有退成</summary>
    private async Task<bool> EvadeByBurdenAsync(VehicleRuntime a, VehicleRuntime b, string why) {
        // 停下来在等的车（许可走完）或没有路线在排队的车才能退
        static bool Still(VehicleRuntime v) => v.Route != null ? IsWaiting(v) : v.State == VehicleState.Idle && RequestTracker.WaitingGoal(v) != null;
        string? Bad(VehicleRuntime v) => !Still(v) ? "还在走" : RouteDispatcher.CommitBlockedReason(v) ?? (v.Route != null ? VictimIneligibleReason(v) : null);
        VehicleRuntime Other(VehicleRuntime v) => v == a ? b : a;
        var cands = VictimSelection.Order(new[] { a, b }.Select(v => (V: v, Bad: Bad(v))).Select(x => new VictimCandidate(x.V.RmsId, EvasionService.JobOf(x.V)?.Key ?? PermitService.KeyOf(x.V), x.Bad,
            x.Bad is null ? _evasion.BurdenOf(x.V, Other(x.V).OccupiedCells(), EvasionService.ConflictCellOf(x.V), null) : double.PositiveInfinity)));
        foreach (var c in cands.Where(c => c.Ineligible is null && !double.IsPositiveInfinity(c.Burden))) {
            var v = _vehicles[c.RmsId];
            if (!await _requests.RecoveryAllowedAsync(v, why).ConfigureAwait(false)) continue;
            v.LastReplanTick = _ticks.Now;
            if (!await _evasion.TryEvadeAsync(v, Other(v).OccupiedCells(), new EvasionTrigger(Other(v).RmsId, EvasionService.ConflictCellOf(v)), why).ConfigureAwait(false)) continue;
            await _requests.CountRecoveryAsync(v).ConfigureAwait(false);
            _evasion.HeadOn(v);
            return true;
        }
        return await _evasion.EvadeOutwardAsync(cands.Where(c => c.Ineligible is null).Select(c => _vehicles[c.RmsId]).ToList(), why).ConfigureAwait(false);
    }

    /// <summary>
    /// 停着的车互相堵着，没有挂起记录、等待图看不到：两台都在排队或等续程，各自要走的路被对方占着；或一台在排队，另一台没有目标、被它堵在里面出不来
    /// </summary>
    private async Task BreakParkedStandoffsAsync(int now) {
        var waiting = _vehicles.Values.Where(v => v.State == VehicleState.Idle && v.Route == null && RequestTracker.WaitingGoal(v) != null && RouteDispatcher.CommitBlockedReason(v) == null)
            .OrderBy(v => v.RmsId).ToList();
        if (waiting.Count == 0) return;
        var path = waiting.ToDictionary(v => v, _evasion.RemainingCells);
        // 停着的车挡住的格：脚下，加上它在通道里前后相邻的保护格（两台车在通道里不能挨着）
        HashSet<int> Held(VehicleRuntime v) => v.OccupiedCells().SelectMany(c => _lanes.GuardOf(c).Append(c)).ToHashSet();
        var held = waiting.ToDictionary(v => v, Held);
        var settled = new HashSet<VehicleRuntime>();
        foreach (var v in waiting) {
            if (settled.Contains(v) || !LivenessRules.ReplanGate(now, v.LastReplanTick, _cfg.MinReplanIntervalTicks, false)) continue;
            var u = waiting.FirstOrDefault(u => u != v && path[v].Overlaps(held[u]) && path[u].Overlaps(held[v]))
                ?? _vehicles.Values.FirstOrDefault(u => u != v && u.State == VehicleState.Idle && u.LastConfirmed.Layer == v.LastConfirmed.Layer && !held.ContainsKey(u) && path[v].Overlaps(Held(u)) && _evasion.ShutInBy(u, v));
            if (u == null || settled.Contains(u)) continue;
            settled.Add(v); settled.Add(u);
            await EvadeByBurdenAsync(v, u, "互相堵路").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// yzc: 【章节9.3-Shk-死锁与活性】L8：牺牲车不合格原因（与 TryReplan 开头的检查一致，但不调用有副作用的 RecoveryAllowed）；合格返回 null。
    /// yzc: 现场据此在审计里看出"为什么这台没试"
    /// </summary>
    public string? VictimIneligibleReason(VehicleRuntime v) {
        if (v.Route == null || v.State != VehicleState.Working) return "无活跃路线";
        if (v.IsFrozen) return "车辆冻结";
        if (v.IsClosing) return "收尾中";
        if (v.CancelRequested) return "已请求取消";
        if (!RouteDispatcher.CanReplace(v)) return "残余未走完且新路线已离开第 0 步";
        if (v.GrantedStep >= v.Route.LastStep) return "已许可到末步";
        if (v.ActiveJob == null) return "缺作业上下文";
        return null;
    }

    /// <summary>
    /// yzc: 【章节9.2-Shk-死锁与活性】阻塞方状态摘要（供 LivenessRules.IsAbnormal 统一判定）。HoldTimedOut = 它自己也在等且已超自己的挂起超时（同原来的一层判断，不递归）
    /// </summary>
    public BlockerStatus BlockerStatusOf(VehicleRuntime u, int now) {
        bool holdTimedOut = false;
        // yzc: 【章节9.2】多阻塞方时原来只看第一个阻塞方（BlockedByRmsId）；改为对它全部阻塞方取阈值最大值（HoldThresholdOf），与挂起超时绕行循环口径一致
        if (IsWaiting(u)) holdTimedOut = now - WaitingSince(u) > HoldThresholdOf(u.HoldBlocker!);
        return new BlockerStatus(u.IsFrozen || u.IsStalled || u.AwaitsIdle, u.IsClosing, u.CancelRequested, u.Route != null, IsPendingLinger(u, now), IsFinishLinger(u, now), holdTimedOut);
    }

    /// <summary>
    /// yzc: 【章节9.2】一条挂起记录的超时阈值：全部阻塞方（找不到的按 null = 无阻塞车）各自 HoldTimeoutTicks 取最大值；
    /// yzc: 【章节9.2】没有阻塞车（人工隔离格等）= _permits.HoldTimeoutTicks(null) = #30 固定超时
    /// </summary>
    public int HoldThresholdOf(PermitBlocker b) {
        var blockers = b.Blockers.Select(id => _vehicles.TryGetValue(id, out var uu) ? uu : null).ToList();
        return blockers.Count == 0 ? _permits.HoldTimeoutTicks(null) : blockers.Max(_permits.HoldTimeoutTicks);
    }

    /// <summary>
    /// yzc: 晚点重排（20261202，严格顺序的配套）：后车 v 因判据② 在等 u，u 在冲突格上的原窗口已过期（u 晚点）、v 已等够 ResequenceWaitTicks
    /// yzc: → 让晚点的 u 从 GrantedStep 重新规划。u 的新窗口从现在往后排，规划视图里 v 的窗口起点不变、只往后延，u 只能排到 v 之后，
    /// yzc: 提交后两车先后顺序重新一致，v 先走。不能反过来重规划 v：v 永远排不到 u 的原窗口起点之前。
    /// yzc: 不计入重规划预算（预算用于死锁解除 / 挂起绕行，不能被重排耗光），改为按挂起超时周期限流；重排失败 u 保持原路线，v 继续按顺序等。
    /// </summary>
    public async Task ResequenceLateBlockersAsync(int now) {
        if (!_cfg.StrictPassageOrder) return;
        var tried = new HashSet<int>();
        foreach (var v in _vehicles.Values.Where(IsWaiting).OrderBy(PermitService.KeyOf).ToList()) {
            // yzc: 避让模块联调（S-2 空引用）：清单是循环前取的，前面某台车重排后换了新路线、挂起记录被清空，这里要重新判一次
            if (!IsWaiting(v) || v.HoldBlocker is not { } b) continue;
            if (b.Reason != WaitReason.YieldOrder || b.BlockedByRmsId is not int uid || tried.Contains(uid)) continue;
            if (now - WaitingSince(v) < _cfg.ResequenceWaitTicks) continue;
            if (!_vehicles.TryGetValue(uid, out var u) || u.State != VehicleState.Working || u.Route == null) continue;
            if (now < u.ResequenceRetryTick || !RouteDispatcher.CanReplace(u) || u.GrantedStep >= u.Route.LastStep) continue;
            if (RouteDispatcher.CommitBlockedReason(u) != null || u.ActiveJob is not { } uJob) continue;   // yzc: 编排层：冻结 / 收尾中 / 缺作业键的车不重排
            if (!LivenessRules.ReplanGate(now, u.LastReplanTick, _cfg.MinReplanIntervalTicks, false)) continue;   // yzc: 编排层 #19 防抖③：同车重规划间隔下限；【章节9.2】闸门改名 ReplanGate（与文档同名）
            if (b.Step > v.Route!.LastStep || !HasExpiredWindow(u, v.Route.Poses[b.Step].CellIdx, now)) continue;
            // yzc: 避让规格 §16.2：晚点重排不计入无进展预算（不是退让），但受原请求无进展时限约束；换路线不重置时限
            if (!await _requests.RecoveryAllowedAsync(u, "晚点重排", countsAsRecovery: false).ConfigureAwait(false)) continue;
            await _requests.CountRecoveryAsync(u, increment: false).ConfigureAwait(false);

            tried.Add(uid);
            u.ResequenceRetryTick = now + _permits.HoldTimeoutTicks(u);
            u.LastReplanTick = now;
            int goal = u.Route.Poses[u.Route.LastStep].CellIdx;
            var res = await _dispatch.PlanAndDispatchAsync(u, goal, uJob, false, null, isReplan: true, intent: RouteDispatcher.KeepIntent(u, "晚点重排")).ConfigureAwait(false);   // yzc: 编排层 #8：重排沿用原作业键；避让规格 §16.4：用途 / 续程不变
            if (res.Accepted) u.ReplanCount++;
            _journal.Raise(res.Accepted ? AlarmLevel.Info : AlarmLevel.Warning, AlarmKind.ReplanFailed, u.RmsId,
                  $"车{u.RmsId} 晚点重排（车{v.RmsId} 在第 {b.Step} 步按顺序等它）：{res.Message}");
        }
    }

    /// <summary>yzc: u 当前路线在该格上是否有还没走到、原窗口已过期的窗口（即 u 在这一格上晚点了）</summary>
    public bool HasExpiredWindow(VehicleRuntime u, int cell, int now) {
        foreach (var res in _table.At(_map.LayerOf(cell), cell))   // shk：多层：层号按全局格号求（单层图恒为本层）【迁移方案§2.3.10】
            if (res.RmsId == u.RmsId && res.RouteId == u.Route!.RouteId && res.Step > u.ConfirmedStep && res.ToTick <= now) return true;
        return false;
    }

    /// <summary>
    /// yzc: 车是否真正停下来在等：有挂起原因，并且已经走到许可末端（已许可步 = 已确认步）、没有旧路线残余段要走。
    /// yzc: 被截短但手里还有许可的车仍在行驶，不算在等——否则环线上首尾相接的跟车队列会被误判成死锁、无谓重规划（§9.1 v0.7 补充）。
    /// </summary>
    // yzc: 【章节9.1-Shk-死锁与活性】L2：口径改为 §9.1 的 c*（有效确认步）：未走完的许可 / 残余用 HasUnwalkedGrant / HasUnwalkedResidual 判（许可末端是原地步时 c 推不动，原 g == c 会漏判）；
    // yzc: 收尾中 / 已请求取消的车不是"在等"（残留的挂起记录不进等待图），是"异常阻塞方"
    public static bool IsWaiting(VehicleRuntime v) =>
        v.State == VehicleState.Working && v.HoldBlocker != null && !v.IsClosing && !v.CancelRequested && !v.HasUnwalkedGrant && !v.HasUnwalkedResidual;

    /// <summary>yzc: 从哪一拍开始真正在等：挂起记录时刻与到达许可末端时刻取较晚者，行驶途中的时间不计入挂起超时</summary>
    public static int WaitingSince(VehicleRuntime v) => Math.Max(v.HoldSinceTick, v.ConfirmedAtTick);

    /// <summary>
    /// yzc: 排队请求重试（方案 §13，业务评审 §4.8 事件唤醒）：按统一优先序（请求自带的完整定序键：原优先级、作业创建 / 首次提交 UTC、车号，编排层 #7/#12）依次尝试；
    /// yzc: 成功即下发并清除排队（避让规格 §16.4：随新路线的原子写组一起清），失败继续排队。
    /// yzc: 避让规格 §16.3：触发 = 场地有变化（事件唤醒），或到了定时重试拍（场地没变也按 RetryEveryTicks 重试，最多 MaxRetryAttempts 次）；
    /// yzc: 同一请求同一拍最多试一次；资格不满足（冻结 / 收尾 / 残余）不消耗次数；待人工的请求不再自动试；期限由 ScanRequestDeadlines 独立扫描。
    /// yzc: 编排层 #19 防抖④"普通排队不触发仍有许可 / 还能获许可的作业车规划"：demo 里的排队请求只有两类——业务显式提交（改目的地）
    /// yzc: 与重启恢复续跑，文档明确这两类不受④约束
    /// yzc: 【章节9.2】④改为显式门槛：IsDebounceExemptPending 识别这两类例外，其余来源在车仍在前进（IsStillProgressing）时不触发规划，保证以后新增来源时④生效
    /// </summary>
    public async Task RetryPendingMovesAsync(int now) {
        bool changed = _state.ChangeVersion != RetriedVersion;
        RetriedVersion = _state.ChangeVersion;
        await _evasion.RetryContinuationsAsync(now, changed).ConfigureAwait(false);   // yzc: 避让模块（§9.2、§13）：临时退让的续程单独一槽，优先于普通排队请求
        var queue = _vehicles.Values.Where(v => v.Pending != null).OrderBy(v => v.Pending!.Job.Key).ToList();
        foreach (var v in queue) {
            var p = v.Pending!;
            if (p.ManualRequired) continue;
            bool timer = !changed;
            if (timer && (now < v.NextRetryTick || p.TimerRetries >= _cfg.MaxRetryAttempts)) continue;
            if (v.LastTrialTick == now) continue;
            if (v.State is not (VehicleState.Idle or VehicleState.Working) || v.CancelRequested || !RouteDispatcher.CanReplace(v)) continue;
            if (RouteDispatcher.CommitBlockedReason(v) != null) continue;   // yzc: 编排层：冻结 / 收尾中先不重试，解除时场地版本号会变，再按序重试
            // yzc: 【章节9.2】§13 防抖④：非例外的普通排队请求，车还在作业中且手里有没走完的许可 / 还能签发新许可时不触发规划，
            // yzc: 【章节9.2】等它停到许可末端且签不出新许可再试（不占本拍试次、不消耗定时重试次数）；先判例外，例外请求不做 TryGrantNow 探测
            if (!IsDebounceExemptPending(v, p) && await IsStillProgressingAsync(v).ConfigureAwait(false)) continue;
            // shk：【P0-A】排队请求所属认领已关闭 / 请求已撤销（如停稳合法化或重启续跑重新排进来的）：不再规划，撤销排队、按已取消结束
            if (_requests.Revoked(p.Job.RequestId, p.Job) is string revoked) {
                RequestTracker.DeclareEnd(v, p.Job.RequestId, RequestOutcome.Cancelled, null, revoked);
                await _requests.SetPendingAsync(v, null).ConfigureAwait(false);
                if (v.ReqProgress?.RequestId == p.Job.RequestId) await _requests.SetReqProgressAsync(v, null).ConfigureAwait(false);
                _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 排队的移动请求 {p.Job.RequestId} 已撤销（{revoked}），不再重试");
                continue;
            }
            v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
            var res = await _dispatch.PlanAndDispatchAsync(v, p.GoalCell, p.Job, false, null, isReplan: false,
                                      intent: new CommitIntent(p.Purpose, v.Continuation, null, "排队重试")).ConfigureAwait(false);
            if (res.Accepted) {
                _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 排队的移动请求（目标 Cell{p.GoalCell}）重试成功：{res.Message}");
            } else if (res.FailReason == RouteFailReason.NoPath) {
                RequestTracker.DeclareEnd(v, p.Job.RequestId, RequestOutcome.Unreachable, null, $"排队目标 Cell{p.GoalCell} 在车型静态图上不可达");   // yzc: 【章节12-Shk-策略模块】E-13
                await _requests.SetPendingAsync(v, null).ConfigureAwait(false);   // yzc: 可证不可达（车型静态图不可达，如地图变化，#32），撤销排队并告警
                if (v.ReqProgress?.RequestId == p.Job.RequestId) await _requests.SetReqProgressAsync(v, null).ConfigureAwait(false);
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 排队的移动请求目标 Cell{p.GoalCell} 已不可达，撤销排队（请求 {p.Job.RequestId}）");
            } else if (v.Pending == p && (p.LastReason != res.FailReason || timer)) {
                // yzc: 避让规格 §16.3：记最后失败原因（诊断，不进等待图）与定时重试次数；不刷新接受时间
                await _requests.SetPendingAsync(v, p with { LastReason = res.FailReason, TimerRetries = p.TimerRetries + (timer ? 1 : 0) }).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// yzc: 【章节9.2】§13 防抖④ 的例外判定："恢复续跑"与"业务显式改目的地"两类排队请求不受④约束。PendingRecord 没有来源字段（Purpose 只分业务移动 / 临时退让，
    /// yzc: 【章节9.2】区分不了来源），这里按请求身份显式识别现有两类来源，其余来源（以后新增的内部排队）默认不豁免、受④约束：
    /// yzc: 【章节9.2】① 业务显式提交（SubmitMove 的四处排队）：请求号与当前路线的请求号不同——同号改目标在 SubmitMove 已被拒，同号重复提交幂等不新建排队，
    /// yzc: 【章节9.2】   所以车上有路线时，排队请求号不同 ⇔ 业务提交了新请求（改目的地）；车无路线（空闲）时 ActiveJob 为 null，同样落在这一支，但④本来也不作用于空闲车；
    /// yzc: 【章节9.2】② 恢复续跑（QueueReplanIfNoReservations）：同一请求、续原终点、且当前路线在预约表里没有窗口（重启后软预约为空）。
    /// yzc: 【章节9.2】以后新增排队来源时：若属于这两类例外，须在此补识别条件；否则自动受④约束
    /// </summary>
    public bool IsDebounceExemptPending(VehicleRuntime v, PendingRecord p) {
        if (v.Route is not { } r) return true;   // yzc: 【章节9.2】无路线的车不在作业中，④不适用
        if (p.Job.RequestId != r.Job?.RequestId) return true;   // yzc: 【章节9.2】① 业务显式提交的新请求（改目的地）
        return p.GoalCell == r.Poses[r.LastStep].CellIdx && !_table.HasRoute(r.RouteId);   // yzc: 【章节9.2】② 恢复续跑：同一请求续原终点、路线无软预约
    }

    /// <summary>
    /// yzc: 【章节9.2】§13 防抖④ 的"仍在前进"判定：作业中且有路线，并且手里还有没走完的许可（GrantedStep &gt; 有效确认步），或此刻还能签发新许可
    /// yzc: 【章节9.2】（TryGrantNow 成功即已签发并推送，车继续走，本拍不规划）。到了许可末端且签不出新许可才返回 false
    /// </summary>
    public async Task<bool> IsStillProgressingAsync(VehicleRuntime v) =>
        v.State == VehicleState.Working && v.Route != null && (v.HasUnwalkedGrant || await TryGrantNowAsync(v).ConfigureAwait(false));

    /// <summary>
    /// yzc: 编排层 #19 防抖①：挂起 / 死锁启动重规划前先对该车重评估一次许可（按预放行视野），能签就不规划。返回是否拿到了新增许可
    /// </summary>
    public async Task<bool> TryGrantNowAsync(VehicleRuntime v) {
        if (v.Route is not { } r || v.State != VehicleState.Working || v.GrantedStep >= r.LastStep) return false;
        int before = v.GrantedStep;
        await _permits.EvaluatePermitAsync(v.RmsId, r.RouteId, before + 1, _permits.PreGrantTo(v, r)).ConfigureAwait(false);
        if (v.GrantedStep <= before) return false;
        if (_cfg.PushPermitAvailable) _pushes.Add(new PermitPush(v.RmsId, r.RouteId, v.GrantedStep));
        return true;
    }

    /// <summary>
    /// yzc: 重规划（起点 = GrantedStep，§9.2）；受重规划预算约束，防活锁。
    /// yzc: 避让模块（§11.3）：evade 非空时，绕行失败再走临时退让（候选生成 + 评分）；绕行 + 退让合计只计一次预算（"重规划含临时退让"）
    /// </summary>
    // yzc: 【章节9.2】bool 包装保留给只关心"成没成"的调用方（死锁解除、SiteRuntime.cs 载货变化重规划）；需要区分"闸门拒绝 / 真失败"的用 ReplanWithOutcome
    public async Task<bool> TryReplanAsync(VehicleRuntime v, IEnumerable<int> obstacles, string why, EvasionTrigger? evade = null,
                           IReadOnlySet<int>? excludeSoft = null, bool cycleResolution = false) =>
        await ReplanWithOutcomeAsync(v, obstacles, why, evade, excludeSoft, cycleResolution).ConfigureAwait(false) == ReplanOutcome.Replanned;

    /// <summary>
    /// yzc: 【章节9.2】重规划本体，返回三态结果：Replanned = 已下发；Gated = 被 ReplanGate 拒绝（间隔 &lt; #19③，本次根本没规划）；Failed = 不合格或规划 / 提交失败。
    /// yzc: 【章节9.2】挂起超时绕行据此区分"间隔太短下拍再判"与"真正绕不开继续等并告警"
    /// </summary>
    public async Task<ReplanOutcome> ReplanWithOutcomeAsync(VehicleRuntime v, IEnumerable<int> obstacles, string why, EvasionTrigger? evade = null,
                                            IReadOnlySet<int>? excludeSoft = null, bool cycleResolution = false) {
        // yzc: 有残余占用时，只要新 Route 还停在第 0 步就允许重规划（CanReplace），残余段车也能当牺牲车
        if (v.Route == null || !RouteDispatcher.CanReplace(v) || v.GrantedStep >= v.Route.LastStep) return ReplanOutcome.Failed;
        if (RouteDispatcher.CommitBlockedReason(v) != null) return ReplanOutcome.Failed;   // yzc: 编排层：冻结 / 收尾中的车不当牺牲车、不绕行（不计预算）
        if (v.ActiveJob is not { } job) {                   // yzc: 编排层 #8：缺作业键不能提交（不退化为车号序）
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {why}：当前路线缺少作业上下文，不能重规划，需人工处理");
            return ReplanOutcome.Failed;
        }
        // yzc: 编排层 #19 防抖③：同车两次重规划间隔下限（死锁环解除不受限）
        // yzc: 【章节9.2】改调同名纯函数闸门 ReplanGate；被拒返回 Gated（不是"绕不开"），由调用方下拍再判
        if (!LivenessRules.ReplanGate(_ticks.Now, v.LastReplanTick, _cfg.MinReplanIntervalTicks, cycleResolution)) return ReplanOutcome.Gated;
        // yzc: 避让规格 §16.2：预算按原请求记账——自上次"原目标静态距离创新低"以来的自动恢复次数与时限，不再因任意确认推进清零
        if (!await _requests.RecoveryAllowedAsync(v, why).ConfigureAwait(false)) return ReplanOutcome.Failed;
        v.LastReplanTick = _ticks.Now;
        int goal = v.Route.Poses[v.Route.LastStep].CellIdx;
        v.ReplanCount++;
        var obstacleList = obstacles as IReadOnlyCollection<int> ?? obstacles.ToList();
        var res = await _dispatch.PlanAndDispatchAsync(v, goal, job, false, obstacleList, isReplan: true, excludeSoft, RouteDispatcher.KeepIntent(v, why)).ConfigureAwait(false);
        _journal.Raise(res.Accepted ? AlarmLevel.Info : AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} {why}：{res.Message}");
        // yzc: 【章节9.2】以下各分支映射为三态：成功 = Replanned，其余（规划失败 / 落库失败 / 退让失败）= Failed
        // yzc: 避让规格 §16.5：绕行落库失败 / 结果不明时本轮停止，不再尝试退让
        if (!res.Accepted && (evade == null || res.Outcome == CommitOutcome.PersistFailed
            || !await _evasion.TryEvadeAsync(v, obstacleList, evade, why, excludeSoft).ConfigureAwait(false))) return ReplanOutcome.Failed;
        // yzc: 绕行 + 退让一轮只计一次。只有真的换了路线才计：预算防的是来回折腾，没规划出来就计次会在原地等待中耗光，等真有路可退时反而不许动了
        await _requests.CountRecoveryAsync(v).ConfigureAwait(false);
        return ReplanOutcome.Replanned;
    }

    /// <summary>
    /// yzc: 在线不变量（方案 §1.3.5 第 6 条）：任意两车的水位占用不相交。被破坏 → 场地暂停（不再签发许可，车自然停在段尾）；
    /// yzc: 恢复成立后自动转回运行。越界冻结格是"怀疑区"，不参与此检查。
    /// </summary>
    public void CheckInvariants() {
        var owner = new Dictionary<int, int>();
        string? violation = null;
        foreach (var v in _vehicles.Values) {
            var cells = v.OccupiedCells(); cells.ExceptWith(v.ExtraCells);
            foreach (var c in cells) {
                if (owner.TryGetValue(c, out var o) && o != v.RmsId) { violation = $"车{o} 与车{v.RmsId} 的占用在 Cell{c} 相交"; break; }
                owner[c] = v.RmsId;
            }
            if (violation != null) break;
        }
        if (violation != null && _state.RunState != SiteRunState.Paused) {
            _state.RunState = SiteRunState.Paused;
            _journal.Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"不变量被破坏：{violation}，场地暂停签发许可");
        } else if (violation == null && _state.RunState == SiteRunState.Paused) {
            _state.RunState = SiteRunState.Running;
            _journal.ClearSite(AlarmKind.InvariantViolated);
            _journal.Raise(AlarmLevel.Info, AlarmKind.InvariantViolated, null, "不变量恢复成立，场地恢复运行");
        }
    }
}
