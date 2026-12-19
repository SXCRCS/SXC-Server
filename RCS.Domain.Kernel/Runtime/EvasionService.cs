using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 避让模块（方案 §11；避让规格 §6 / §9 / §16）：挂起超时 / 死锁时为本车找临时退让停点（降级链 DefaultDegradeChain，
/// 评分器 IEvasionScorer 可替换），最终临时停靠检查 FinalStopReject，提交临时路线并记续程；临时路线结束后续程回原终点 RetryContinuations；
/// 避让决策日志按场地配置等级过滤。
/// 只在循环线程上调用；只依赖规划提交、请求记账、资源账本 / 目录、内核日志 / 拍号，不回调上层领域服务（由活性模块调用）。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 12 步）自 SiteRuntime.Evasion 抽出，方法体原样搬移，逻辑不变；
/// 触发记录 EvasionTrigger 改为同文件顶层 internal record。
/// </summary>
internal sealed class EvasionService
{
    private readonly SiteMap _map;
    private readonly KernelConfig _cfg;
    private readonly IClock _clock;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly ResourceCatalog _catalog;
    private readonly ResourceLedger _ledger;
    private readonly DistanceCache _dist;
    private readonly IEvasionScorer _evasionScorer;
    private readonly EvasionConfig _evasionCfg;
    private readonly IReadOnlySet<int> _keyCells;
    private readonly HashSet<int> _liftCells;
    private readonly SiteTicks _ticks;
    private readonly KernelJournal _journal;
    private readonly RequestTracker _requests;
    private readonly RouteDispatcher _dispatch;

    public EvasionService(RuntimeContext ctx, RequestTracker requests, RouteDispatcher dispatch)
    {
        _map = ctx.Map;
        _cfg = ctx.Cfg;
        _clock = ctx.Clock;
        _vehicles = ctx.Vehicles;
        _catalog = ctx.Catalog;
        _ledger = ctx.Ledger;
        _dist = ctx.Dist;
        _evasionScorer = ctx.EvasionScorer;
        _evasionCfg = ctx.EvasionCfg;
        _keyCells = ctx.KeyCells;
        _liftCells = ctx.Map.LiftCells();
        _ticks = ctx.Ticks;
        _journal = ctx.Journal;
        _requests = requests;
        _dispatch = dispatch;
    }

    // yzc: 默认降级链（§11.3）：母轨原点半径 → 跳轨点 → 换层口 → 请求作业重排 → 告警等人工；场地配置可改
    private static readonly IReadOnlyList<EvasionStage> DefaultDegradeChain = new[] {
        EvasionStage.MotherRail, EvasionStage.JumpRail, EvasionStage.ChangeLayer,
        EvasionStage.RequestJobResequence, EvasionStage.Alarm,
    };

    /// <summary>
    /// yzc: 临时退让（§9.2 b、§11.3）：绕行已失败后调用；预算由调用方 TryReplan 计过一次（"重规划含临时退让"，不重复计）。
    /// yzc: 起点始终是本车第 已许可步 步（与绕行同一份 PlanBasis），障碍与绕行相同。成功返回 true（临时路线已提交）。
    /// yzc: 避让规格批次 A：
    /// yzc: · §16.1 三关——① 候选生成（真实 Height / Load）；② 时空试算到候选位姿（含轴）；③ 最终临时停靠检查（实际到达姿态的驶入占格 ∪ 停点格），提交前再查一次；
    /// yzc: · §16.5 只有"确定无副作用"的提交失败才换候选；落库失败 / 结果不明停止本轮，下发结果未知按已提交处理（不换候选）；
    /// yzc: · §15.4 临时退让全程期限在接受时固定，写进续程记录
    /// </summary>
    public async Task<bool> TryEvadeAsync(VehicleRuntime v, IEnumerable<int> obstacles, EvasionTrigger trig, string why, IReadOnlySet<int>? excludeSoft = null) {
        var cfg = _evasionCfg;
        var weights = cfg.Weights ?? new EvasionScoringWeights();
        // yzc: 原终点：已经在临时退让中（续程未完成）就沿用最初的原终点，避免"退让的终点"被当成原终点
        int origGoal = v.Route == null ? RequestTracker.WaitingGoal(v)!.Value : v.Continuation?.GoalCell ?? v.ReqProgress?.GoalCell ?? v.Route.Poses[v.Route.LastStep].CellIdx;
        var obstacleSet = obstacles.ToHashSet();
        var basis = _dispatch.MakePlanBasis(v, obstacleSet, excludeSoft, goalCell: null);   // yzc: 编排层 #25：临时退让不豁免原业务终点组，只豁免起点所在组，确保与执行期 LoadBlocksCell 一致
        var ctx = BuildEvasionContext(v, basis.Start, trig.ConflictCell, origGoal);
        var othersOcc = new HashSet<int>(ctx.OtherOccupied);
        othersOcc.UnionWith(obstacleSet);
        othersOcc.UnionWith(_ledger.QuarantinedCells());
        othersOcc.UnionWith(_liftCells);   // 不许躲进提升机格：轿厢不一定在这一层
        if (basis.GoodsBlocked is { Count: > 0 } goodsBlocked)
            othersOcc.UnionWith(goodsBlocked);
        // yzc: §16.1 第三关的起点驶入占格：新路线第 0 步 = 旧路线已许可步，起点 Entry 取旧路线进入该步的占格（与合法停点表同一口径）
        IReadOnlyCollection<int>? startEntry = v.Route != null && v.GrantedStep >= 0 ? PermitService.EntryCells(v, v.Route, v.GrantedStep).ToList() : null;
        string head = $"车{v.RmsId} {why}（阻塞方 {(trig.BlockerRmsId is int b ? "车" + b : "无")}，冲突格 {(trig.ConflictCell is int cc ? "Cell" + cc : "无")}，原终点 Cell{origGoal}）";
        EvasionLog(EvasionLogDetail.Full, v, $"{head}：绕行失败，开始临时退让，降级链 {string.Join(" → ", cfg.DegradeChain ?? DefaultDegradeChain)}");

        int level = 0;
        foreach (var stage in cfg.DegradeChain ?? DefaultDegradeChain) {
            level++;
            switch (stage) {
                case EvasionStage.RequestJobResequence:
                    // yzc: 内核不自行取消作业（§9.2 级别 3/4）：请业务层取消低优先级作业腾出路线，然后继续走降级链
                    _journal.Raise(AlarmLevel.Warning, AlarmKind.JobResequenceRequested, v.RmsId,
                          $"{head}：避让候选都不可行，请求作业重排——请业务层取消低优先级作业为车{v.RmsId} 腾出路线（请求 {RequestTracker.CurrentRequestId(v) ?? "-"}）");
                    continue;
                case EvasionStage.Alarm:
                    _journal.Raise(AlarmLevel.Critical, AlarmKind.EvasionFailed, v.RmsId, $"{head}：降级链走完仍无法避让，继续等待，需人工处理");
                    return false;
            }

            // yzc: 编排层 #28 / 避让规格 §1.1：候选生成按本车真实载货与顶升高度
            var req = new EvasionRequest(v.RmsId, basis.Start, v.Load, stage, trig.BlockerRmsId, trig.ConflictCell, origGoal,
                                         othersOcc, trig.AvoidCells, _keyCells, cfg, v.Height);
            var candidates = v.Model.GenerateEvasionCandidates(_map, req);
            if (candidates.Count == 0) {
                EvasionLog(EvasionLogDetail.Full, v, $"{head}：第 {level} 级 {stage} 无候选，降级");
                continue;
            }

            // yzc: 逐个试算（规划器只用于判可行与求代价，不提交），过第三关的才打分
            var feasible = new List<(EvasionCandidate C, Route R, EvasionScoreBreakdown S)>();
            foreach (var c in candidates) {
                if (c.Pose.Layer != basis.Start.Layer) {
                    EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 L{c.Pose.Layer}/Cell{c.Pose.CellIdx} 放弃——跨层候选，demo 规划器单层");
                    continue;
                }
                // yzc: 避让规格 §16.1 第二关：规划目标是完整位姿（格 + 轴），不丢轴
                var r = _dispatch.PlanRoute(v, basis, c.Pose.CellIdx, $"EV-V{v.RmsId}", c.Pose.Axis);
                if (!r.Success) {
                    EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis} 放弃——无可行路径（{r.FailReason}）");
                    continue;
                }
                // yzc: 避让规格 §16.1 第三关：最终临时停靠（实际到达姿态 + 驶入占格），确定不合法即放弃，无任何提交副作用
                if (FinalStopReject(v, r, req, startEntry) is string bad) {
                    EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis} 放弃——最终停靠不合法：{bad}");
                    continue;
                }
                var s = _evasionScorer.Explain(r, weights, ctx);
                feasible.Add((c, r, s));
                EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis}（{stage}，{c.Hops} 跳）可行，{s.Describe()}");
            }
            if (feasible.Count == 0) {
                EvasionLog(EvasionLogDetail.Full, v, $"{head}：第 {level} 级 {stage} 的 {candidates.Count} 个候选都不可达或停靠不合法，降级");
                continue;
            }

            // yzc: 评分最低者优先；同分按层 / 格 / 轴（可回放）。只有确定无副作用的提交失败才换下一个
            var ranked = feasible.OrderBy(x => x.S.Total).ThenBy(x => x.C.Pose.Layer).ThenBy(x => x.C.Pose.CellIdx).ThenBy(x => x.C.Pose.Axis).ToList();
            for (int i = 0; i < ranked.Count; i++) {
                var (c, r, s) = ranked[i];
                // yzc: 真实时钟下候选试算可能跨拍，CheckCommit 要求规划依据与提交同拍（不能平移旧路线）：
                // yzc: 跨拍则刷新规划依据并按新依据重算本候选（仍过第三关），否则后面所有候选都会被复查拒绝
                if (_ticks.Now != basis.BuiltAtTick) {
                    basis = _dispatch.MakePlanBasis(v, obstacleSet, excludeSoft, goalCell: null);
                    var r2 = _dispatch.PlanRoute(v, basis, c.Pose.CellIdx, $"EV-V{v.RmsId}", c.Pose.Axis);
                    if (!r2.Success || FinalStopReject(v, r2, req, startEntry) != null) {
                        EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis} 跨拍重算后不可行，放弃");
                        continue;
                    }
                    r = r2;
                }
                if (await _dispatch.NewRouteIdAsync(v).ConfigureAwait(false) is not string newId) return false;   // yzc: 编排层 #17：路线号取自持久序列，取号失败本次不避让
                var route = r with { RouteId = newId };
                if ((v.ActiveJob ?? v.Pending?.Job ?? v.Continuation?.Job) is not { } job) return false;   // yzc: 编排层 #8：缺作业键不提交（不退化为车号序）
                // yzc: 避让规格 §15.4：临时退让全程期限 = max(预计时长 × 系数, 最小拍数)，接受时固定；嵌套退让是新的临时路线，期限重新固定
                double tripTicks = Math.Max(route.TotalDuration * 1000.0 / _map.TickMs * _cfg.EvasionTripFactor, _cfg.EvasionTripMinTicks);
                var cont = (v.Continuation ?? new ContinuationRecord(origGoal, job, route.RouteId))
                           // yzc: 嵌套退让保留续程上已有的待人工标记（只有人工 ResumeRequest 才能清），不在这里静默清掉
                           with { TripDeadlineUtc = _clock.UtcNow + _requests.TicksToSpan(tripTicks), ManualRequired = v.Continuation?.ManualRequired ?? false };
                // yzc: 编排层 #8/#12：临时路线沿用原作业的上下文（同一个定序键、同一个请求号），续程请求也带它；提交复查用同一份规划依据（#4）
                // 没有路线的车：排队请求转成续程，退让结束后接着去原目标
                var intent = new CommitIntent(RoutePurpose.TemporaryEvasion, cont, v.Route == null ? null : v.Pending, "临时退让",
                                              FinalStop: rt => FinalStopReject(v, rt, req, startEntry));
                var res = await _dispatch.CommitAndDispatchAsync(v, route with { Job = job }, basis, intent).ConfigureAwait(false);
                switch (res.Outcome) {
                    case CommitOutcome.Committed:
                    case CommitOutcome.DispatchUnknown:
                        // yzc: §15.3：成功提交只叫"退让已接受"，不叫"死锁已解除"——是否解环由之后的确认水位与真实许可挂起重新派生等待图判断
                        EvasionLog(EvasionLogDetail.Summary, v,
                            $"{head}：临时退让已接受，到 Cell{c.Pose.CellIdx}/{c.Pose.Axis}（第 {level} 级 {stage}，评分 {s.Total:F1}，{route.Poses.Count - 1} 步），"
                            + $"理由：{(i == 0 ? $"{feasible.Count} 个可行候选中评分最低" : $"评分更低的 {i} 个候选提交冲突（无副作用），取下一个")}；"
                            + $"{(res.Outcome == CommitOutcome.DispatchUnknown ? "下发结果未知，按同一路线号重发对账；" : "")}退让完成后续程到 Cell{origGoal}");
                        return true;
                    case CommitOutcome.PersistFailed:
                        // yzc: §16.5：落库失败 / 提交结果不明——停止本轮，不再换候选，也不继续降级链（保护旧执行段，转存储故障 / 对账）
                        _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, v.RmsId, $"{head}：候选 Cell{c.Pose.CellIdx} 落库失败，停止本轮避让：{res.Message}");
                        return false;
                    default:
                        EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis} 放弃——{res.Message}");
                        break;
                }
            }
            EvasionLog(EvasionLogDetail.Full, v, $"{head}：第 {level} 级 {stage} 的可行候选提交都冲突（无副作用），降级");
        }
        // yzc: 降级链里没有配"告警"这一级也要告警：无法避让必须让人知道（§11.1 关闭级别也输出）
        _journal.Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, v.RmsId, $"{head}：降级链走完仍无法避让，继续等待");
        return false;
    }

    /// <summary>
    /// yzc: 避让规格 §16.1 第三关：最终临时停靠检查，无末步豁免。按路线实际末步姿态与驶入动作求停靠占格 ParkingFootprint：
    /// yzc: #28=否（车尾 AlwaysOn）= 末步驶入占格 ∪ 停点格（同格换向沿用进入该格那一步的占格）；#28=是 / 仅货位轴行进算车尾 = 只有停点格。
    /// yzc: 停靠占格里不得有禁停格、关键格、回避格（Key/Avoid 扩到整车是规格新增的保守策略）、他车占用；
    /// yzc: 停点格还要满足候选的可停规则（不是起点 / 冲突格 / 原终点，格类型可停）。返回拒绝原因，null = 通过
    /// </summary>
    public string? FinalStopReject(VehicleRuntime v, Route r, EvasionRequest req, IReadOnlyCollection<int>? startEntry) {
        if (r.Poses.Count < 2) return "路线没有换格";
        var last = r.Poses[r.LastStep];
        int stop = last.CellIdx;
        if (stop == req.SelfPose.CellIdx || stop == req.ConflictCell || stop == req.GoalCell) return $"停点 Cell{stop} 是起点 / 冲突格 / 原终点";
        var meta = _map.Cells[stop];
        bool preferred = req.Config.PreferredCells?.Contains(stop) == true;
        // yzc: 【章节12-Shk-策略模块】策略规格 C5 / ST-19：充电位只允许 Charging 末步，退让最终停靠一律拒绝充电位（即便在 PreferredCells 里）
        bool typeOk = preferred ? meta.Type is not (CellType.Wall or CellType.Charger)
                    : meta.Type == CellType.Road || meta.Type == CellType.Cell && req.Config.AllowStorageCells;
        if (!typeOk) return $"停点 Cell{stop} 类型 {meta.Type} 不能当临时停点";
        if (req.Load == LoadState.Loaded && meta.LoadedNoEntry) return $"停点 Cell{stop} 是载货禁入格（本车载货）";
        if (req.Load == LoadState.Empty && meta.EmptyNoEntry) return $"停点 Cell{stop} 是空载禁入格（本车空载）";
        var footprint = new HashSet<int> { stop };
        if (_cfg.TailCells == TailCellMode.AlwaysOn) footprint.UnionWith(PermitService.EntryCells(v, r, r.LastStep, startEntry));
        foreach (int c in footprint.OrderBy(x => x)) {
            if (_map.Cells[c].NoStop) return $"停靠占格 Cell{c} 是禁停格（末步姿态 {last.Axis}，驶入占格 {string.Join(",", footprint.OrderBy(x => x))}）";
            // yzc: 载货补全：载货车的停靠占格不得落在载货禁停格（与合法停点同一口径）
            if (req.Load == LoadState.Loaded && _map.Cells[c].LoadedNoStop) return $"停靠占格 Cell{c} 是载货禁停格（本车载货）";
            if (req.KeyCells.Contains(c)) return $"停靠占格 Cell{c} 是关键格";
            if (req.AvoidCells.Contains(c)) return $"停靠占格 Cell{c} 在回避集合（他车剩余路线）里";
            if (req.OccupiedByOthers.Contains(c)) return $"停靠占格 Cell{c} 被他车占用 / 隔离";
        }
        return null;
    }

    /// <summary>
    /// yzc: 组装评分上下文（§11.2）：他车执行期占用、他车剩余路线（热度 + 相向判定用的逐步移动）、他车持有方向锁的巷道格、
    /// yzc: 以原终点 / 冲突格为源的 BFS 距离。冻结车没有"剩余路线"，只算占用。
    /// </summary>
    public EvasionContext BuildEvasionContext(VehicleRuntime v, Pose origin, int? conflictCell, int goalCell) {
        var heat = new Dictionary<int, int>();
        var moves = new List<OtherMove>();
        var occ = new HashSet<int>();
        var locked = new Dictionary<int, int>();
        foreach (var u in _vehicles.Values) {
            if (u.RmsId == v.RmsId) continue;
            occ.UnionWith(u.OccupiedCells());
            if (u.Route is { } r && !u.IsFrozen) {
                for (int s = Math.Max(0, u.ConfirmedStep); s <= r.LastStep; s++) {
                    int cell = r.Poses[s].CellIdx;
                    heat[cell] = heat.GetValueOrDefault(cell) + 1;
                    if (s > u.ConfirmedStep && s > 0) {
                        int from = r.Poses[s - 1].CellIdx;
                        var dir = GridDirections.Of(_map, from, cell);
                        if (dir != GridDirection.None) moves.Add(new OtherMove(u.RmsId, from, cell, dir));
                    }
                }
            }
            // yzc: 【章节8.2-Shk-两层占用】他车持有的巷道方向锁从资源账本按持有车读（原 u.LaneLeases 已删除）
            foreach (var l in _ledger.OwnedBy(u.RmsId)) {
                if (l.Resource.Kind != ResourceKind.Lane) continue;
                foreach (var c in _catalog.CellsOf(l.Resource)) locked[c] = l.Resource.Id;
            }
        }
        return new EvasionContext(_map, v.RmsId, origin, conflictCell,
            _dist.Get(_map, goalCell), conflictCell is int cc ? _dist.Get(_map, cc) : null,
            heat, occ, moves, locked, _evasionCfg);
    }

    /// <summary>
    /// yzc: 一台车还会经过的格：当前路线已确认步 ~ 终点 ∪ 残余段未走完部分 ∪ 执行期占用（避让候选不能停在这些格上）。
    /// 没有路线、但有排队 / 续程目标的车（路被挡住还没规划出来，如在层间线上取完货等着出来）按绕开货物、不看别的车的最短路算
    /// </summary>
    public HashSet<int> RemainingCells(VehicleRuntime u) {
        var set = u.OccupiedCells();
        if (u.Route is { } r)
            for (int s = Math.Max(0, u.ConfirmedStep); s <= r.LastStep; s++) set.Add(r.Poses[s].CellIdx);
        else if (RequestTracker.WaitingGoal(u) is int goal) {
            int start = u.LastConfirmed.CellIdx, goalLayer = _map.LayerOf(goal);
            var closed = _dispatch.MakePlanBasis(u, null, goalCell: goal).GoodsBlocked;   // 载货车穿不过有货的格
            var prev = new Dictionary<int, int> { [start] = start };
            var queue = new Queue<int>([start]);
            while (!prev.ContainsKey(goal) && queue.TryDequeue(out int cell))
                foreach (var axis in Enum.GetValues<TravelAxis>())
                    foreach (var o in u.Model.Expand(_map, new Pose(_map.LayerOf(cell), cell, axis), new MotionContext(axis, u.Height, u.Load, true, u.TimingMultiplier)))
                        if ((o.Next.Layer == _map.LayerOf(cell) || o.Next.Layer == goalLayer) && closed?.Contains(o.Next.CellIdx) != true && prev.TryAdd(o.Next.CellIdx, cell)) queue.Enqueue(o.Next.CellIdx);
            for (int c = goal; prev.TryGetValue(c, out int p) && c != start; c = p) set.Add(c);
        }
        if (u.Residual is { } res)
            for (int s = res.Confirmed; s <= res.Route.LastStep && s <= res.Granted; s++) set.Add(res.Route.Poses[s].CellIdx);
        return set;
    }

    /// <summary>yzc: 挂起车被挡的那一格（等待图边上的步）；没有挂起或越界返回 null</summary>
    public static int? ConflictCellOf(VehicleRuntime v) =>
        v.HoldBlocker is { } b && v.Route is { } r && b.Step >= 0 && b.Step <= r.LastStep ? r.Poses[b.Step].CellIdx : null;

    /// <summary>
    /// yzc: 续程（§9.2、§13）：单独一槽、优先于普通排队请求，在 RetryPendingMoves 里先于排队请求执行。
    /// yzc: 临时路线结束（车回到空闲、无残余、无别的排队）后才续程；按原优先序 / 原提交时间规划到原终点。
    /// yzc: 避让规格批次 A：
    /// yzc: · §16.4 内核接受续程 = 原子写组提交新的业务移动路线并同时清除续程槽（转移，不再先提交后单独清）；
    /// yzc: · §16.3 触发 = 场地有变化，或到了定时重试拍（场地没变也重试）；同一请求同一拍最多试一次；待人工的不再自动试；
    /// yzc: · §16.2 续程成功提交计一次自动恢复（退一步→续回来→再退的循环会被预算截住）；
    /// yzc: · 已在原终点：空闲且无路线 / 残余（路线已凭停稳证据结束）= 业务段完成，清续程并记请求完成；
    /// yzc: · 车型静态图确认不可达（NoPath）才终止并记原因；其余失败保留，由期限扫描兜底
    /// </summary>
    public async Task RetryContinuationsAsync(int now, bool changed) {
        var list = _vehicles.Values.Where(v => v.Continuation != null)
            .OrderBy(v => v.Continuation!.Job.Key).ToList();   // yzc: 编排层 #12：按续程请求自带的完整定序键
        foreach (var v in list) {
            var c = v.Continuation!;
            if (c.ManualRequired || !RequestTracker.ContinuationEligible(v)) continue;
            if (v.LastConfirmed.CellIdx == c.GoalCell) {
                if (await _requests.ClearContinuationAsync(v, null).ConfigureAwait(false) && c.Job.RequestId is string rid) await _requests.FinishRequestAsync(v, rid).ConfigureAwait(false);
                continue;
            }
            // 原终点上还停着别的车就先不回去：它可能在等提升机，按它的计划提前开回去只会又把出口堵上，来回几次就把恢复次数用完
            if (_vehicles.Values.Any(u => u != v && u.OccupiedCells().Contains(c.GoalCell))) continue;
            if (!changed && now < v.NextRetryTick) continue;
            if (v.LastTrialTick == now) continue;
            if (v.ReqProgress is { Exhausted: true }) continue;   // yzc: §16.2：自动恢复已停止（预算 / 时限），续程也是自动恢复，等人工
            v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
            var res = await _dispatch.PlanAndDispatchAsync(v, c.GoalCell, c.Job, false, null, isReplan: false,
                                      intent: new CommitIntent(RoutePurpose.BusinessMove, null, v.Pending, "续程")).ConfigureAwait(false);
            if (res.Outcome is CommitOutcome.Committed or CommitOutcome.DispatchUnknown) {
                await _requests.CountRecoveryAsync(v).ConfigureAwait(false);
                _journal.Raise(AlarmLevel.Info, AlarmKind.EvasionContinuation, v.RmsId,
                      $"车{v.RmsId} 临时退让结束，续程到原终点 Cell{c.GoalCell}（请求 {c.Job.RequestId}）：{res.Message}");
            } else if (res.FailReason == RouteFailReason.NoPath) {
                RequestTracker.DeclareEnd(v, c.Job.RequestId, RequestOutcome.Unreachable, null, $"续程原终点 Cell{c.GoalCell} 在车型静态图上不可达");   // yzc: 【章节12-Shk-策略模块】E-13
                if (await _requests.ClearContinuationAsync(v, "原终点在车型静态动作图上不可达，终止续程").ConfigureAwait(false) && v.ReqProgress != null) await _requests.SetReqProgressAsync(v, null).ConfigureAwait(false);
            }
        }
    }

    /// <summary>yzc: 避让决策日志（§11.1）：按场地配置的等级过滤；摘要级 = Info，完整级 = Debug</summary>
    public void EvasionLog(EvasionLogDetail detail, VehicleRuntime v, string msg) {
        if (_evasionCfg.LogDetail < detail) return;
        _journal.Raise(detail == EvasionLogDetail.Full ? AlarmLevel.Debug : AlarmLevel.Info, AlarmKind.EvasionDecision, v.RmsId, msg);
    }
}

/// <summary>yzc: 触发避让的上下文：谁挡住我、冲突格、不能当停点的格（阻塞方 / 环内其他车的剩余路线与占用）</summary>
internal sealed record EvasionTrigger(int? BlockerRmsId, int? ConflictCell, IReadOnlySet<int> AvoidCells);
