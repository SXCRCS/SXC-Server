using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 定时拍里的检测：停滞 DetectStalls、完成滞留 ScanFinishing、待重评估滞留 ScanPendingReeval；
/// 排队请求重试 RetryPendingMoves（场地变化版本号变化才重试）、在线不变量检查 CheckInvariants。堵车由 JamResolver 处理。
/// RetriedVersion = 上次重试排队请求时的场地变化版本号。只在循环线程上调用。
/// </summary>
internal sealed class LivenessMonitor
{
    private readonly SiteMap _map;
    private readonly KernelConfig _cfg;
    private readonly IVehicleCommandPort _cmd;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ReservationTable _table;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;
    private readonly PermitService _permits;
    private readonly RequestTracker _requests;
    private readonly VehicleLifecycle _life;
    private readonly RouteDispatcher _dispatch;
    private readonly EvasionService _evasion;
    private readonly LiftZone _lifts;
    /// <summary>上次重试排队请求时的场地变化版本号（原 SiteRuntime._retriedVersion）</summary>
    public long RetriedVersion = -1;

    public LivenessMonitor(RuntimeContext ctx, PermitService permits, RequestTracker requests, VehicleLifecycle life, RouteDispatcher dispatch, EvasionService evasion)
    {
        _map = ctx.Map;
        _cfg = ctx.Cfg;
        _cmd = ctx.Cmd;
        _vehicles = ctx.Vehicles;
        _table = ctx.Table;
        _state = ctx.State;
        _ticks = ctx.Ticks;
        _io = ctx.Io;
        _journal = ctx.Journal;
        _permits = permits;
        _requests = requests;
        _life = life;
        _dispatch = dispatch;
        _evasion = evasion;
        _lifts = ctx.Lifts;
    }

    /// <summary>
    /// yzc: 段许可更新 §8.9 开发规格 3.6-五：待重评估超时告警。在清单里 + 已停在许可末端 + 超过 PendingReevalTimeoutTicks 拍 → 告警一次；
    /// yzc: 限流：每个超时周期最多一次。没有对端，不算堵车。
    /// </summary>
    public void ScanPendingReeval(int now) {
        foreach (var v in _vehicles.Values) {
            if (!IsPendingLinger(v, now) || now - v.PendingAlarmTick <= _cfg.PendingReevalTimeoutTicks) continue;
            v.PendingAlarmTick = now;
            _journal.Raise(AlarmLevel.Info, AlarmKind.NoBlockerLinger, v.RmsId,
                $"车{v.RmsId} 无阻塞方滞留：在待重评估清单里（{v.PendingCause}），停在第 {v.GrantedStep} 步已 {now - PendingWaitingSince(v)} 拍（阈值 {_cfg.PendingReevalTimeoutTicks}）");
        }
    }

    /// <summary>待重评估且已停在许可末端、超过固定超时（#30）</summary>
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
            if (_cfg.AutoRecoverOnReconnect) {   // 只提示不报警（用户定）、占用不动：车继续走就自动消除，停着且有空闲证据则按实际位置自动恢复
                if (v.IsStalled) continue;
                v.StallMark = v.ProgressMark;
                _state.ChangeVersion++;
                _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleStalled, v.RmsId,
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

    /// <summary>
    /// yzc: 【章节9.4-Shk-死锁与活性】L5：完成滞留扫描（与 ScanClosing 同构）。到了末步迟迟没有终态：
    /// yzc: 超告警阈值 → 只写日志（用户定）+ 向适配层要一次终态（每条路线只要一次）；再超 ClosingFaultTicks（附录 A #30）→ 经迁移入口转故障（FinishTimeout）、
    /// yzc: 占用冻结不缩（只能人工登记），Critical 告警。超时只告警 / 转状态，从不缩小占用（§8.4 推论一）
    /// </summary>
    public async Task ScanFinishingAsync(int now) {
        foreach (var v in _vehicles.Values.Where(x => !x.IsFrozen && IsFinishCandidate(x)).ToList()) {
            var r = v.Route!;
            int since = FinishSince(v), warn = FinishWarnTicks(v);
            if (now - since <= warn) continue;
            if (v.FinishEvidenceRouteId != r.RouteId) {
                v.FinishEvidenceRouteId = r.RouteId;
                _journal.Raise(AlarmLevel.Info, AlarmKind.VehicleStalled, v.RmsId,
                      $"车{v.RmsId} 完成滞留：路线 {r.RouteId} 已到末步 {r.LastStep}，{now - since} 拍没有终态（阈值 {warn}），要求适配层补报");
                AuditLiveness(LivenessEventKind.FinishLinger, new[] { v.RmsId }, v.RmsId,
                              $"路线 {r.RouteId} 已到末步 {now - since} 拍无终态（阈值 {warn}，计时起点 {since}），要求适配层补报终态");
                await _io.TryDeviceAsync(ct => _cmd.RequestStatusReportAsync(v.RmsId, ct), "补报状态", AlarmKind.ReplanFailed, v.RmsId, ex => $"车{v.RmsId} 完成滞留要终态的调用失败：{ex.Message}").ConfigureAwait(false);   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
                continue;   // yzc: 调用里同线程重入的终态事件可能已经结束了路线，下一拍再看
            }
            if (now - since <= warn + _cfg.ClosingFaultTicks) continue;
            await _life.EnterFaultAsync(v, VehicleStateCause.FinishTimeout, "完成滞留超时").ConfigureAwait(false);   // yzc: 唯一迁移入口
            _journal.Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                  $"车{v.RmsId} 完成滞留超时：路线 {r.RouteId} 已到末步 {now - since} 拍仍无终态（阈值 {warn}+{_cfg.ClosingFaultTicks}），转故障，占用冻结不释放，需人工确认后登记");
            AuditLiveness(LivenessEventKind.FinishTimeout, new[] { v.RmsId }, v.RmsId,
                          $"路线 {r.RouteId} 已到末步 {now - since} 拍仍无终态（阈值 {warn}+{_cfg.ClosingFaultTicks}），转故障，占用冻结");
        }
    }

    /// <summary>yzc: 【章节9.4-Shk-死锁与活性】结构化活性审计（L8 / L10）：不进业务写组，只进审计环</summary>
    public void AuditLiveness(LivenessEventKind kind, IReadOnlyList<int> members, int? victim, string detail) =>
        _journal.Audit((seq, tick, utc) => new LivenessEvent(seq, tick, utc, kind, members, victim, detail));

    /// <summary>
    /// yzc: 排队请求重试（方案 §13，业务评审 §4.8 事件唤醒）：按统一优先序（请求自带的完整定序键：原优先级、作业创建 / 首次提交 UTC、车号，编排层 #7/#12）依次尝试；
    /// yzc: 成功即下发并清除排队（避让规格 §16.4：随新路线的原子写组一起清），失败继续排队。
    /// yzc: 避让规格 §16.3：触发 = 场地有变化（事件唤醒），或到了定时重试拍（场地没变也按 RetryEveryTicks 重试，最多 MaxRetryAttempts 次）；
    /// yzc: 同一请求同一拍最多试一次；资格不满足（冻结 / 收尾 / 残余）不消耗次数；待人工的请求不再自动试。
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
            if (v.State is not (VehicleState.Idle or VehicleState.Working) || v.CancelRequested || !_dispatch.CanReplace(v)) continue;
            if (RouteDispatcher.CommitBlockedReason(v) != null) continue;   // yzc: 编排层：冻结 / 收尾中先不重试，解除时场地版本号会变，再按序重试
            // yzc: 【章节9.2】§13 防抖④：非例外的普通排队请求，车还在作业中且手里有没走完的许可 / 还能签发新许可时不触发规划，
            // yzc: 【章节9.2】等它停到许可末端且签不出新许可再试（不占本拍试次、不消耗定时重试次数）；先判例外，例外请求不做 TryGrantNow 探测
            if (!IsDebounceExemptPending(v, p) && await IsStillProgressingAsync(v).ConfigureAwait(false)) continue;
            // shk：【P0-A】排队请求所属认领已关闭 / 请求已撤销（如停稳合法化或重启续跑重新排进来的）：不再规划，撤销排队、按已取消结束
            // 停在轿厢里的先照常算路开出来，再取消（RunHeldCancelsAsync）
            if (!_lifts.CancelWaits(v) && _requests.Revoked(p.Job.RequestId, p.Job) is string revoked) {
                RequestTracker.DeclareEnd(v, p.Job.RequestId, RequestOutcome.Cancelled, null, revoked);
                await _requests.SetPendingAsync(v, null).ConfigureAwait(false);
                if (v.ReqProgress?.RequestId == p.Job.RequestId) await _requests.SetReqProgressAsync(v, null).ConfigureAwait(false);
                _journal.Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 排队的移动请求 {p.Job.RequestId} 已撤销（{revoked}），不再重试");
                continue;
            }
            v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
            // 排队的是新请求：旧请求让完路要回的地方作废，不然车到了新终点还会被叫回去
            var back = v.Continuation?.Job.RequestId == p.Job.RequestId ? v.Continuation : null;
            var res = await _dispatch.PlanAndDispatchAsync(v, p.GoalCell, p.Job, false, null, isReplan: false,
                                      intent: new CommitIntent(p.Purpose, back, null, "排队重试")).ConfigureAwait(false);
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
        v.State == VehicleState.Working && v.Route != null && (v.HasUnwalkedGrant || await _permits.ReevaluateAsync(v).ConfigureAwait(false));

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
