using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 规划 → 提交 → 下发：
/// 规划依据 MakePlanBasis（不可变 PlanningView 快照）→ 规划 PlanRoute → 提交复查 CheckCommit（代次 / 起点 / 拍 / 跨车冲突）→
/// 提交 CommitAndDispatch（软预约 + 路线 + 续程 / 排队新值，内存马上生效、不回滚）→ 写进库 → 下发 SendRoute（返回标 Dispatched，抛异常进下发结果未知）；
/// 没有当场写成的，写成后由 SendSaved 接着发；覆盖式重发 ReplaceRoute（旧路线已许可未走完的部分转残余占用）；下发结果未知同号重发 ServiceDispatchUnknown。
/// 失败只丢规划结果，不碰任何执行期占用；已许可不可撤回。
/// 只在循环线程上调用（PlanRoute 也可在线程池上对不可变快照执行）；只依赖执行跟踪、车辆 / 路线状态机、段许可、请求记账、资源租约、
/// 货位有货判据、冻结与等待标记、内核 IO / 日志 / 拍号，不回调上层领域服务。
/// 提交入口 SubmitMove 三段式链路（SubmitBegin / PlanDetached / SubmitFinish）仍在 SiteRuntime。
/// </summary>
internal sealed class RouteDispatcher(RuntimeContext ctx, VehicleFlags flags, GoodsState goods, PermitService permits, RequestTracker requests, RouteLifecycle routes, ExecutionTracker exec)
{
    private readonly SiteMap _map = ctx.Map;
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly IVehicleCommandPort _cmd = ctx.Cmd;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly ReservationTable _table = ctx.Table;
    private readonly ResourceLedger _ledger = ctx.Ledger;
    private readonly DistanceCache _dist = ctx.Dist;
    private readonly PathPlanner _planner = ctx.Planner;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelIo _io = ctx.Io;
    private readonly StoreQueue _saves = ctx.Saves;
    private readonly KernelJournal _journal = ctx.Journal;
    private readonly StepGuard _guard = ctx.Guard;
    private readonly VehicleFlags _flags = flags;
    private readonly GoodsState _goods = goods;
    private readonly PermitService _permits = permits;
    private readonly RequestTracker _requests = requests;
    private readonly RouteLifecycle _routes = routes;
    private readonly ExecutionTracker _exec = exec;
    private readonly LiftZone _lifts = ctx.Lifts;
    private readonly EvasionConfig _evasion = ctx.EvasionCfg;

    public static IReadOnlyCollection<int>? MergeObstacles(IReadOnlyCollection<int>? obs, IReadOnlyCollection<int>? extra) {
        if (extra == null || extra.Count == 0) return obs;
        if (obs == null || obs.Count == 0) return extra;
        var merged = new HashSet<int>(obs);
        merged.UnionWith(extra);
        return merged;
    }

    /// <summary>规划失败的空路线（规划器自检失败 / 异常时按"搜索截断"处理，可重试）</summary>
    public static Route FailedRoute(string routeId) =>
        new(routeId, Array.Empty<Pose>(), Array.Empty<MoveAction?>(), Array.Empty<CellWindow>(), Array.Empty<ResourceNeed>(),
            0, 0, false, RouteFailReason.SearchLimitExceeded);

    /// <summary>
    /// 能否覆盖当前 Route：没有残余占用，或者有残余但新 Route 放行的都走完了（只放行过原地步的也算）。
    /// 后一种情况直接替换当前 Route、保留原残余，不会出现"残余套残余"。
    /// </summary>
    public bool CanReplace(VehicleRuntime v) => (v.Residual == null || v.GrantedStep == v.EffectiveConfirmedStep()) && !InLift(v);

    /// <summary>此刻能不能给这台车换一条路线（没有路线的看能不能提交）：可以提交、残余允许替换、没进提升机口，后面还有没放行的步</summary>
    public bool CanReroute(VehicleRuntime v) => CommitBlockedReason(v) is null && CanReplace(v) && (v.Route is not { } r || v.GrantedStep < r.LastStep);

    /// <summary>进了层间线或轿厢的不换路线。掉线、重启后预约没了的要重新算一次去原终点的路，不算换路</summary>
    private bool InLift(VehicleRuntime v) => v.Route is { } r && _table.HasRoute(r.RouteId) && _lifts.Inside(v);

    /// <summary>已放行进轿厢、还没放行开出来：下一步就要乘梯，或刚乘到、还在轿厢里</summary>
    private static bool InCabin(VehicleRuntime v) => v.Route is { } r
        && (r.Actions[v.GrantedStep]?.Kind == MoveKind.ChangeLayer || v.GrantedStep < r.LastStep && r.Actions[v.GrantedStep + 1]?.Kind == MoveKind.ChangeLayer);

    /// <summary>新路线从轿厢里起步，第一次开动就是乘梯</summary>
    private static bool RidesFirst(Route r) => r.Actions[Enumerable.Range(1, r.LastStep).FirstOrDefault(s => r.Poses[s].CellIdx != r.Poses[0].CellIdx)]?.Kind == MoveKind.ChangeLayer;

    /// <summary>沿用当前路线用途、续程与排队不变的提交意图（重规划 / 晚点重排 / 死锁解除用）</summary>
    public static CommitIntent KeepIntent(VehicleRuntime v, string label) =>
        new(v.Route?.Purpose ?? RoutePurpose.BusinessMove, v.Continuation, RequestTracker.PendingAfterReroute(v), label);

    /// <summary>执行排队请求的提交意图。排队的是新请求：旧请求让完路要回的地方作废，不然车到了新终点还会被叫回去</summary>
    public static CommitIntent PendingIntent(VehicleRuntime v, PendingRecord p, string label) =>
        new(p.Purpose, v.Continuation?.Job.RequestId == p.Job.RequestId ? v.Continuation : null, null, label);

    /// <summary>
    /// 规划 → 提交软预约 → 写库 → 下发。失败只丢规划结果，不碰任何执行期占用。
    /// 作业中的车从 GrantedStep 起重规划（已许可不可撤回），旧 Route 已许可未走完的部分转为残余占用。
    /// intent 给出路线用途与提交后续程 / 排队的新值
    /// </summary>
    public async Task<MoveResult> PlanAndDispatchAsync(VehicleRuntime v, int goalCell, JobContext job, bool dryRun, IEnumerable<int>? obstacles, bool isReplan,
                                       IReadOnlySet<int>? excludeSoft = null, CommitIntent? intent = null) {
        // 冻结 / 收尾中的车不提交新路线（排队、重规划、晚点重排、死锁解除各入口统一在这里兜住）
        if (!dryRun && CommitBlockedReason(v) is string blocked) return MoveResult.Refuse(blocked);
        var basis = MakePlanBasis(v, obstacles, excludeSoft, goalCell);
        if (NewRouteId(v) is not string routeId)
            return MoveResult.Refuse(NoIdYet, outcome: CommitOutcome.InProgress);
        var route = PlanRoute(v, basis, goalCell, routeId) with { Job = job };
        MoveResult res;
        if (!route.Success) res = new MoveResult(false, null, route.FailReason, $"规划失败：{route.FailReason}");
        else if (dryRun) return new MoveResult(true, null, RouteFailReason.None, $"试算成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s（未提交）");
        else res = await CommitAndDispatchAsync(v, route, basis, intent ?? KeepIntent(v, isReplan ? "重规划" : "派车")).ConfigureAwait(false);
        // 防抖②：作业车规划失败 / 提交被拒后立即重评估许可（规划期间冻结的是新增许可，不能让它等到下一拍）
        if (!res.Accepted && v.Route != null) _permits.Reevaluate();
        return res;
    }

    /// <summary>
    /// 换一条路线，返回有没有换成。closed = 不能走的格（堵车时对方挡住的格）；ignore = 不看谁的预约（它们正停着等，计划已失真）。
    /// 给了 closed 就直接去原终点（正在让路的也不再回去让）；没给就保持现在这条路线的终点和用途（货物、载货变化，晚点重排）。
    /// 没有路线、在排队的车按排队的目标算
    /// </summary>
    public async Task<bool> ReplanAsync(VehicleRuntime v, IReadOnlyCollection<int>? closed, string why, IReadOnlySet<int>? ignore = null) {
        if (EvasionService.GoalOf(v) is null || !CanReroute(v)) return false;
        if ((v.Route is null ? EvasionService.JobOf(v) : v.ActiveJob) is not { } job) {   // 缺作业键不能提交（不退化为车号序）
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {why}：当前路线缺少作业上下文，不能重规划，需人工处理");
            return false;
        }
        bool home = v.Continuation is not null && (v.Route is null ? v.Pending is null : closed is not null);
        var (goal, intent) = home ? (v.Continuation!.GoalCell, new CommitIntent(RoutePurpose.BusinessMove, null, RequestTracker.PendingAfterReroute(v), why))
            : v.Route is { } r ? (r.Poses[r.LastStep].CellIdx, KeepIntent(v, why)) : (v.Pending!.GoalCell, PendingIntent(v, v.Pending, why));
        var res = await PlanAndDispatchAsync(v, goal, job, false, closed, isReplan: true, ignore, intent).ConfigureAwait(false);
        if (res.Accepted) v.ReplanCount++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {why}：{res.Message}");
        return res.Accepted;
    }

    /// <summary>新路线号；号用完了、新的还没取到返回 null（先不规划，取到了再试）</summary>
    public string? NewRouteId(VehicleRuntime v) => _saves.NewId('R', v.RmsId);
    public const string NoIdYet = "路线号还没从库里取到，取到后再算路";

    /// <summary>
    /// 此刻不能给该车提交新路线的原因（null = 可以提交）。
    /// ① 新增许可冻结（下发结果未知 / 写库没写成）；② 收尾中（路线已失败 / 取消，还没有有效停稳证据）、正在取消；③ 有路线或放行还没写进库，车还不知道
    /// </summary>
    public static string? CommitBlockedReason(VehicleRuntime v) {
        if (v.Freeze is { } f) return f == StoreFreeze.DispatchUnknown ? "上一条路线下发结果未知，正在按同一路线号重发" : "写库没写成，正在重写";
        if (v.IsClosing) return "当前路线收尾中，等待停稳证据";
        if (v.CancelRequested) return "正在取消当前路线";   // 换了路线，取消就跟着旧路线丢了
        if (v.AwaitsIdle) return "重启前的路线不续跑，等车空闲后按实际位置恢复";
        if (v.PositionUnsure) return $"车报的位置 Cell{v.LastReportedCell} 不在放行范围内，等它下次上报";
        if (v.RouteUnsent || v.GrantUnsaved) return "上一条路线或放行正在写库，写成后再换";
        return null;
    }

    /// <summary>软单向：逆向的一步 → 多算几秒；没有启用为 null</summary>
    public IReadOnlyDictionary<(int From, int To), double>? Against { get; set; }

    /// <summary>规划依据。gone = 当作已经开走的车（向外扩散时试算用，这样的依据不能拿去提交）</summary>
    public PlanBasis MakePlanBasis(VehicleRuntime v, IEnumerable<int>? obstacles, IReadOnlySet<int>? excludeSoft = null, int? goalCell = null, IReadOnlySet<int>? gone = null) {
        int now = _ticks.Now;
        if (_lifts.OutBehind(v) is { Count: > 0 } behind) { if (excludeSoft is not null) behind.UnionWith(excludeSoft); excludeSoft = behind; }
        _exec.UpdateDelays(now);   // 规划前先刷新各车顺延量（不等到下一拍），投影按当前实际进度
        Pose start; int startTick;
        if (v.Route == null) { start = v.LastConfirmed; startTick = now; }
        else {
            var r = v.Route;
            start = r.Poses[v.GrantedStep];
            // 预计走到 GrantedStep 的拍 = 当前拍 + 更早那条旧路线剩下的时长 + 计划里从已确认步到已许可步的时长
            startTick = now + v.ResidualTicks + Math.Max(0, VehicleRuntime.PlannedArrival(r, v.GrantedStep) - VehicleRuntime.PlannedArrival(r, v.ConfirmedStep));
        }
        var obs = obstacles as IReadOnlyCollection<int> ?? obstacles?.ToList();
        var goodsBlocked = _goods.ComputeLoadedGoodsBlocked(start.CellIdx, goalCell, v.Load);
        var others = gone is { Count: > 0 } ? _vehicles.Where(x => !gone.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value) : _vehicles;
        var view = new PlanningView(others, _table, _ledger, _cfg, now, v.RmsId, MergeObstacles(obs, goodsBlocked), excludeSoft, start.CellIdx) { Against = Against, SpreadSeconds = _evasion.SpreadRatio * EvasionService.CellSeconds(v) };
        return new PlanBasis(start, startTick, view, v.Generation, v.Route?.RouteId, v.Route != null ? v.GrantedStep : -1,
                             v.Height, v.Load, obs, excludeSoft, now, goalCell, _goods.Version, goodsBlocked);
    }

    public Route PlanRoute(VehicleRuntime v, PlanBasis basis, int goalCell, string routeId, TravelAxis? goalAxis = null) {
        // Defer 条件 1：规划在途期间该车的许可请求一律 Defer。
        // 这里是循环线程内的同步规划（换路 / 排队重试 / 避让等决策链需要当场拿结果），外部观察不到在途；
        // 业务提交的线程池规划在 SubmitBegin / SubmitFinish 之间真实置位（见 SubmitMoveAsync）
        v.PlanningInFlightCount++;   // 循环内同步规划同样计数
        // 本次搜索固定使用规划依据里的高度 / 载货
        try { return _planner.Plan(_map, v.Model, v.TimingMultiplier, basis.Start, basis.StartTick, basis.Height, basis.Load,
                                   goalCell, basis.View, _cfg, _dist, routeId, goalAxis); }   // 临时退让传目标轴
        catch (PlannerInvariantException ex) {
            // 规划器自检失败是程序缺陷——告警并按"搜索截断"处理（可重试，不当作可证不可达），不让异常冲出写入口
            _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 规划器自检失败，丢弃本次规划结果：{ex.Message}");
            return FailedRoute(routeId);
        }
        finally { v.PlanningInFlightCount = Math.Max(0, v.PlanningInFlightCount - 1); }   // 与上面的加一成对
    }

    /// <summary>
    /// 提交校验。① 规划依据：本车代次、旧路线号、起点步、高度 / 载货与规划时一致（任一不符 = 基于过期状态的结果，丢弃重算）；
    /// ② 用同样的障碍 / 牺牲车豁免重建"当前完整投影"，新路线每一步窗口（含第 0 步脚下格）都必须空闲——软预约（含顺延、跟车间隔）、
    /// 执行占用含车尾、收尾 / 冻结永久占用、残余、隔离都在里面。返回拒绝原因，null = 通过。只判不写，通过后才 Commit
    /// </summary>
    public string? CheckCommit(VehicleRuntime v, Route route, PlanBasis basis, int now) {
        if (InLift(v)) return "车进了层间线或轿厢，开出来以前不换路线";
        if (v.GrantUnsaved) return "上一次放行还没写进库，写成前不换路线";   // 新路线从已放行的那一步接着走，那一步要先写进库
        // 执行器只有乘梯前才等提升机允许，换成直接开出来的路线会从轿厢里闯出来
        if (InCabin(v) && !RidesFirst(route)) return "车在轿厢里还没乘梯，重新算的路线不能从原来那层开出来";
        if (_lifts.Ring(v, route) is int by) return $"车{by} 停在要去的那一层提升机口里，正等本车占着的提升机，换成这条会互相等死";
        if (v.Generation != basis.Generation || v.Route?.RouteId != basis.OldRouteId
            || (v.Route != null && v.GrantedStep != basis.StartStep) || v.Height != basis.Height || v.Load != basis.Load)
            return "规划依据已过期（车辆状态 / 路线 / 已许可步 / 高度载货有变化），丢弃重算";
        if (now != basis.BuiltAtTick)   // 起点拍与窗口按构造时的拍算，拍变了必须重规划，不能平移
            return $"规划依据构造于第 {basis.BuiltAtTick} 拍，当前已是第 {now} 拍，丢弃重算";
        var goodsBlocked = _goods.Version == basis.GoodsVersion
            ? basis.GoodsBlocked
            : _goods.ComputeLoadedGoodsBlocked(route.Poses[0].CellIdx, basis.GoalCell, v.Load);
        var current = new PlanningView(_vehicles, _table, _ledger, _cfg, now, v.RmsId, MergeObstacles(basis.Obstacles, goodsBlocked), basis.ExcludeSoft, route.Poses[0].CellIdx);
        bool atStart = true;   // 首次离开起点格之前的各步按起点豁免口径复查（只对牺牲车生效）
        for (int s = 0; s < route.Reservations.Count; s++) {
            var w = route.Reservations[s];
            atStart &= w.CellIdx == route.Poses[0].CellIdx;
            bool free = atStart ? current.IsFreeFromStart(w.CellIdx, w.FromTick, w.ToTick, out _) : current.IsFree(w.CellIdx, w.FromTick, w.ToTick, out _);
            if (!free)
                return $"提交复查：第 {s} 步 Cell{w.CellIdx} [{w.FromTick},{(w.ToTick == Tick.Forever ? "∞" : w.ToTick.ToString())}) 与当前占用投影冲突，丢弃草稿";
        }
        return null;
    }

    /// <summary>
    /// 提交软预约 → 写库 → 下发（临时退让也走这里）。
    /// 新 Route（用途 / 请求 / 续程身份 / 提交版本）、G=0、续程 / 排队 / 请求进展新值、状态、待发命令一起改，内存马上生效、不回滚。
    /// 写进库以后才发给车：当场写成的当场发；没写成的返回 Accepted + InProgress（内部算换成了，对外算还在写），写成后由 SendSaved 发。
    /// 返回 Outcome 分型，调用方只有在"确定无副作用"时才能换候选
    /// </summary>
    public async Task<MoveResult> CommitAndDispatchAsync(VehicleRuntime v, Route route, PlanBasis basis, CommitIntent intent) {
        int now = _ticks.Now;
        // 提交前复查规划依据与当前完整投影，失败丢草稿，不碰任何车辆状态与执行期占用
        if (CheckCommit(v, route, basis, now) is string reject)
            return MoveResult.Refuse(reject, outcome: CommitOutcome.ConflictNoSideEffect);
        // 最终临时停靠按最新状态再查一次（无末步豁免）
        if (intent.FinalStop?.Invoke(route) is string stopReject)
            return MoveResult.Refuse($"最终停靠检查不通过：{stopReject}", outcome: CommitOutcome.ConflictNoSideEffect);

        long version = v.CommitVersion + 1;
        // 临时退让路线绑定续程链身份；续程记录的当前临时路线号随新路线原子更新（嵌套退让 / 普通重规划临时路线都一样）
        var cont = intent.Continuation;
        if (intent.Purpose == RoutePurpose.TemporaryEvasion && cont != null)
            cont = cont with { TempRouteId = route.RouteId, ContinuationId = cont.ContinuationId ?? $"C-{route.RouteId}" };
        // 合法停点表：按内核同一套规则（禁停格 + 车尾 Entry）算好，随路线下发，适配层选段尾直接查表，与内核签发一致
        route = route with {
            LegalStops = _permits.ComputeLegalStops(v, route),
            Purpose = intent.Purpose, CommitVersion = version,
            ContinuationId = intent.Purpose == RoutePurpose.TemporaryEvasion ? cont?.ContinuationId : null,
            // 每步动作占格快照与合法停点表同处算好随路线携带，运行期不读
            Footprints = Enumerable.Range(0, route.Poses.Count).Select(s => (IReadOnlyList<int>)v.FootprintOf(route, s)).ToList(),
        };
        // 请求进展沿用同一请求号的记账（临时退让 / 续程 / 重规划不新建基准），新请求才新建
        string? reqId = route.Job?.RequestId;
        var progress = reqId == null ? v.ReqProgress
                     : v.ReqProgress?.RequestId == reqId ? v.ReqProgress
                     : _requests.NewProgress(v, reqId, intent.Purpose == RoutePurpose.TemporaryEvasion && cont != null ? cont.GoalCell : route.Poses[route.LastStep].CellIdx);
        var command = new DispatchCommandRecord($"CMD-{route.RouteId}", route.RouteId, version, DispatchStatus.Prepared);

        var old = (v.Route, v.RouteState, v.ConfirmedStep, v.GrantedStep);
        string label = intent.Label;

        // 可调度的车有了路线即作业中（派生）。前提由 SubmitMove 等入口保证，
        // 这里在任何改动之前做不变量校验（冻结车不能被提交路线；开发阶段直接抛异常暴露调用方缺陷）
        if (v.Life != VehicleLife.Schedulable || !v.Online)
            throw new InvalidOperationException($"车{v.RmsId} 处于 {v.State}（生命周期 {v.Life}，在线 {v.Online}），不能提交路线");

        // 复查已通过：整条路线的软预约一次写入（全成或全败）；窗口带作业定序键副本
        // 本次提交之后不再留在执行槽里的其他请求 = 被同车新请求覆盖（仍在槽里的声明随操作收尾丢弃）
        foreach (var heldRid in RequestTracker.SlotRequestIds(v).Where(x => x != reqId).ToList())
            RequestTracker.DeclareEnd(v, heldRid, RequestOutcome.Superseded, v.Route?.Job?.RequestId == heldRid ? v.Route.RouteId : null, $"被同车新请求 {reqId ?? "（无请求号）"} 覆盖（{label}）");
        _table.Commit(v.RmsId, route);

        // ---------- 换路线（旧路线已许可未走完的部分转残余）、状态、续程 / 排队 / 进展 / 待发命令 ----------
        ReplaceRoute(v, route, now);
        v.ApplyRouteState(_routes.NewRouteState(route), now);   // 新路线初始化为已规划
        v.Generation++;                // 换了路线
        // 死锁环的牺牲车——豁免绑定这条新路线
        v.YieldExempt = basis.ExcludeSoft is { Count: > 0 } exSoft ? (route.RouteId, exSoft) : null;
        _flags.SetHold(v, null);
        v.DelayTicks = 0;
        VehicleFlags.ClearPendingReeval(v);   // 换了新路线，旧的待重评估记账作废
        v.Continuation = cont; v.Pending = intent.Pending; v.ReqProgress = progress; v.Command = command;
        v.CommitVersion = version;
        v.UnsentRouteId = route.RouteId;
        // Defer 条件 2：到适配层确认收到（Accepted / Executing / 新路线的位置确认）之前，许可一律 Defer。
        // 模拟适配层在 DispatchRouteAsync 里同步回 Accepted（同线程重入门锁），所以下发返回时通常已确认
        v.DispatchUnconfirmed = true;
        _state.ChangeVersion++;   // 换了路线，排队的请求可能可以重试了
        if (old.Route is { } replaced) {
            _exec.OnRouteReplacedCommitted(v, replaced, old.ConfirmedStep, old.GrantedStep, route, label);
            _routes.AuditRouteSuperseded(v, replaced, old.RouteState, route);   // 旧路线 → 失败（被覆盖），与 RouteReplaced 配对
        }
        _routes.OnRouteCommitted(v, route, label);
        if (!_saves.Save(v))
            return new MoveResult(true, route.RouteId, RouteFailReason.None, $"{label}已定（{route.Poses.Count} 步），正在写库，写成后下发", Outcome: CommitOutcome.InProgress);
        return await SendRouteAsync(v, route, label).ConfigureAwait(false);
    }

    /// <summary>写进库的都发给车：先发路线，再发取消，再推放行。返回有没有发出东西</summary>
    public async Task<bool> SendSavedAsync(VehicleRuntime v) {
        bool sent = false;
        if (v.RouteUnsent && v.Route is { } r && v.Saved?.Route?.RouteId == r.RouteId) { await SendRouteAsync(v, r, "写库后下发").ConfigureAwait(false); sent = true; }
        sent |= await _routes.SendCancelAsync(v).ConfigureAwait(false);
        if (_permits.PushSaved(v)) { sent = true; _permits.Reevaluate(v); }   // 写库这会儿没放新的，接着看还能不能往前放
        return sent;
    }

    /// <summary>
    /// 把已经写进库的路线发给车。抛异常 = 结果未知（可能已送达，甚至已经重入拿到了新路线的许可）：
    /// 保留新路线与残余，冻结新增许可，Pump 按同一路线号幂等重发；超时转收尾
    /// </summary>
    private async Task<MoveResult> SendRouteAsync(VehicleRuntime v, Route route, string label) {
        v.UnsentRouteId = null;
        try {
            await _io.WaitDeviceAsync(ct => _cmd.DispatchRouteAsync(v.RmsId, route, ct), "下发路线").ConfigureAwait(false);
        } catch (Exception ex) {
            // 下发调用里同线程重入可能已经结束了这条路线（如单步路线回了 Completed），那就没有要重发的了
            if (v.Route?.RouteId == route.RouteId) {
                MarkDispatched(v, route.RouteId);
                // 已有本路线的接收证据（命令已接受）→ 按已送达处理，不进"结果未知"（与证据和异常谁先处理无关）；
                // 路线已不在可重发状态（重入里已转收尾 / 已请求取消）也不进；否则进结果未知、同号重发
                if (v.Command is { Status: DispatchStatus.Accepted } acc && acc.RouteId == route.RouteId)
                    _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                          $"车{v.RmsId} 路线 {route.RouteId} 下发调用抛异常（{ex.Message}），但已收到本路线的接收证据，按已送达处理，不重发");
                else if (v.RouteRunning) {
                    _flags.EnterDispatchUnknown(v, ex);
                    _exec.SetCommandStatus(v, route.RouteId, DispatchStatus.Unknown);   // 记下来，重启后先对账
                }
            }
            return new MoveResult(true, route.RouteId, RouteFailReason.None,
                $"{label}已提交（{route.Poses.Count} 步），下发结果未知：{ex.Message}；新增许可已冻结，内核按同一路线号重发",
                Outcome: CommitOutcome.DispatchUnknown);
        }
        MarkDispatched(v, route.RouteId);
        _exec.SetCommandStatus(v, route.RouteId, DispatchStatus.Sent);
        return new MoveResult(true, route.RouteId, RouteFailReason.None,
            $"{label}成功：{route.Poses.Count} 步 / {route.TotalDuration:F1}s", Outcome: CommitOutcome.Committed);
    }

    /// <summary>
    /// 下发返回后把路线标为 Dispatched——只在路线没变、状态还是 Planned 时回写。
    /// 下发调用里适配层同线程重入回的 Executing / Completed / Rejected 已经推进或结束了路线，不能被 Dispatched 覆盖成"未执行"。
    /// </summary>
    private void MarkDispatched(VehicleRuntime v, string routeId) {
        // 经唯一入口：已规划 → 已下发（原因 = 下发调用返回）
        if (v.Route?.RouteId == routeId && v.RouteStatus == RouteStatus.Planned)
            _routes.ChangeRouteState(v, RouteStatus.Dispatched, RouteStateCause.DispatchReturned, "下发调用返回");
    }

    /// <summary>
    /// 定时拍里处理"下发结果未知"（恢复期也处理）：只有路线仍可重发（活跃且未请求取消，RouteRunning）才每 DispatchRetryIntervalTicks 拍按同一路线号重发，
    /// 成功解除（是否收到仍按 Accepted / Executing / 位置确认判定）；收尾中的路线停止重发（重发 = 把已作废的命令再发给设备）；
    /// 已请求取消的路线不重发，等停稳证据；超过 DispatchRetryTimeoutTicks 仍无结论 → 转收尾（意图：取消中 = 已取消，否则失败），占用保持，等停稳证据 / 人工
    /// </summary>
    public async Task ServiceDispatchUnknownAsync(int now) {
        foreach (var v in _vehicles.Values.Where(x => x.DispatchUnknown).ToList())
            await _guard.RunAsync("重发路线", v.RmsId, () => ServiceDispatchUnknownAsync(v, now)).ConfigureAwait(false);
    }

    private async Task ServiceDispatchUnknownAsync(VehicleRuntime v, int now) {
        if (!v.DispatchUnknown || now < v.DispatchRetryTick) return;
        if (v.Route is not { } r) { _flags.ClearDispatchUnknown(v, "路线已结束，无需重发，解除下发结果未知冻结"); return; }
        if (v.AwaitsIdle) return;   // 重启前的路线不再重发，等空闲证据收尾
        if (v.IsClosing) { _flags.ClearDispatchUnknown(v, $"路线 {r.RouteId} 已进收尾中，停止同号重发"); return; }
        bool cancel = v.CancelPending;
        if (now - v.DispatchUnknownSinceTick >= _cfg.DispatchRetryTimeoutTicks) {
            _exec.EnterClosing(v, RouteStateCause.DispatchTimeout, null,
                         cancel ? $"路线 {r.RouteId} 已请求取消、下发结果 {_cfg.DispatchRetryTimeoutTicks} 拍仍无结论"
                                : $"路线 {r.RouteId} 重发 {_cfg.DispatchRetryTimeoutTicks} 拍仍未成功");
            return;
        }
        if (!v.RouteRunning) {   // 已请求取消：不重发，只等停稳证据或超时
            v.RetryDispatchAt(now + _cfg.DispatchRetryIntervalTicks);
            return;
        }
        try {
            await _io.WaitDeviceAsync(ct => _cmd.DispatchRouteAsync(v.RmsId, r, ct), "下发路线").ConfigureAwait(false);
            // 重发期间重入的进度事件可能已结束或替换了路线；仍是同一路线且仍冻结才解冻
            if (v.DispatchUnknown && v.Route?.RouteId == r.RouteId) {
                _exec.SetCommandStatus(v, r.RouteId, DispatchStatus.Sent);   // 同号重发返回，命令记为已发送
                _flags.ClearDispatchUnknown(v, $"路线 {r.RouteId} 同号重发成功，解除下发结果未知冻结");
            }
        } catch {
            v.RetryDispatchAt(now + _cfg.DispatchRetryIntervalTicks);
        }
    }

    /// <summary>
    /// 换上新路线。覆盖式重发时旧 Route 已许可未走完的格转为残余占用，之后的窗口作废（覆盖时序）。
    /// 已有残余时只允许在当前 Route 还停在第 0 步时替换（CanReplace），此时直接删当前 Route、保留原残余。
    /// </summary>
    public void ReplaceRoute(VehicleRuntime v, Route newRoute, int now) {
        // 生成残余时立即按 c* 判一次——c* == g（许可末端只差原地步）即视为已走完，不生成残余
        // （新路线第 0 步 = 旧 g 的格 = 当前格，占用不变）
        bool keepOld = v.HasUnwalkedGrant;
        if (keepOld) _table.RemoveStepsAfter(v.Route!.RouteId, v.GrantedStep);
        else if (v.Route != null) _table.RemoveRoute(v.Route.RouteId);
        v.StartRoute(newRoute, keepOld, now);
    }

}

/// <summary>
/// 一次提交的意图——路线用途，以及提交后该车续程 / 排队请求的完整新值（不是增量：保持原样就把当前值传进来）。
/// FinalStop = 最终临时停靠检查，提交前按最新状态再查一次；Label 只用于日志
/// </summary>
internal sealed record CommitIntent(RoutePurpose Purpose, ContinuationRecord? Continuation, PendingRecord? Pending, string Label,
                                   Func<Route, string?>? FinalStop = null);

/// <summary>
/// 一次规划的依据（同一次避让的多个候选共用一份，搜索起点始终是本车的已许可步）。
/// 除起点、起点拍与规划视图外，还记下本车代次、旧路线号、起点步、高度 / 载货，以及构造视图用的障碍与牺牲车豁免——
/// 提交时任一不符即丢弃重算，并用同样的障碍 / 豁免重建"当前完整投影"复查跨车冲突（同步持锁不能代替这一复查）
/// </summary>
// BuiltAtTick = 构造规划依据的拍；提交时拍已变即视为过期（起点拍与窗口按当时计算，不能跨拍复用）
internal sealed record PlanBasis(Pose Start, int StartTick, PlanningView View, long Generation, string? OldRouteId, int StartStep,
                                HeightState Height, LoadState Load,
                                IReadOnlyCollection<int>? Obstacles, IReadOnlySet<int>? ExcludeSoft, int BuiltAtTick,
                                int? GoalCell, long GoodsVersion, IReadOnlyCollection<int>? GoodsBlocked);
