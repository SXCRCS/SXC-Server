// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Evasion.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 避让模块（方案 v0.7E §11.3 触发、§9.2 临时退让）：避让不独立触发，只在重规划（死锁解除 / 挂起超时）绕行失败时，
// yzc: 作为规划器搜索空间的扩展被调用——按降级链让候选生成器出候选，规划器逐个试算，评分器打分，选评分最低的可行候选下发
// yzc: "不带作业的临时路线"；原终点与原优先序保留为续程请求，临时路线结束后自动重规划到原终点。所有候选都绕不开 → 原路线
// yzc: （等别人走了再说）胜出，车继续等。不往作业表插避让作业（§9.3）。
public sealed partial class SiteRuntime {

    // yzc: 默认降级链（§11.3）：母轨原点半径 → 跳轨点 → 换层口 → 请求作业重排 → 告警等人工；场地配置可改
    private static readonly IReadOnlyList<EvasionStage> DefaultDegradeChain = new[] {
        EvasionStage.MotherRail, EvasionStage.JumpRail, EvasionStage.ChangeLayer,
        EvasionStage.RequestJobResequence, EvasionStage.Alarm,
    };

    /// <summary>yzc: 触发避让的上下文：谁挡住我、冲突格、不能当停点的格（阻塞方 / 环内其他车的剩余路线与占用）</summary>
    private sealed record EvasionTrigger(int? BlockerRmsId, int? ConflictCell, IReadOnlySet<int> AvoidCells);

    /// <summary>
    /// yzc: 临时退让（§9.2 b、§11.3）：绕行已失败后调用；预算由调用方 TryReplan 计过一次（"重规划含临时退让"，不重复计）。
    /// yzc: 起点始终是本车第 已许可步 步（与绕行同一份 PlanBasis），障碍与绕行相同。成功返回 true（临时路线已提交）。
    /// yzc: 避让规格批次 A：
    /// yzc: · §16.1 三关——① 候选生成（真实 Height / Load）；② 时空试算到候选位姿（含轴）；③ 最终临时停靠检查（实际到达姿态的驶入占格 ∪ 停点格），提交前再查一次；
    /// yzc: · §16.5 只有"确定无副作用"的提交失败才换候选；落库失败 / 结果不明停止本轮，下发结果未知按已提交处理（不换候选）；
    /// yzc: · §15.4 临时退让全程期限在接受时固定，写进续程记录
    /// </summary>
    private bool TryEvade(VehicleRuntime v, IEnumerable<int> obstacles, EvasionTrigger trig, string why, IReadOnlySet<int>? excludeSoft = null) {
        var cfg = _evasionCfg;
        var weights = cfg.Weights ?? new EvasionScoringWeights();
        // yzc: 原终点：已经在临时退让中（续程未完成）就沿用最初的原终点，避免"退让的终点"被当成原终点
        int origGoal = v.Continuation?.GoalCell ?? v.ReqProgress?.GoalCell ?? v.Route!.Poses[v.Route.LastStep].CellIdx;
        var obstacleSet = obstacles.ToHashSet();
        var basis = MakePlanBasis(v, obstacleSet, excludeSoft);   // yzc: 编排层 #25：死锁环牺牲车的软窗豁免同样作用于退让候选
        var ctx = BuildEvasionContext(v, basis.Start, trig.ConflictCell, origGoal);
        var othersOcc = new HashSet<int>(ctx.OtherOccupied);
        othersOcc.UnionWith(obstacleSet);
        othersOcc.UnionWith(_ledger.QuarantinedCells());
        // yzc: §16.1 第三关的起点驶入占格：新路线第 0 步 = 旧路线已许可步，起点 Entry 取旧路线进入该步的占格（与合法停点表同一口径）
        IReadOnlyCollection<int>? startEntry = v.Route != null && v.GrantedStep >= 0 ? EntryCells(v, v.Route, v.GrantedStep).ToList() : null;
        string head = $"车{v.RmsId} {why}（阻塞方 {(trig.BlockerRmsId is int b ? "车" + b : "无")}，冲突格 {(trig.ConflictCell is int cc ? "Cell" + cc : "无")}，原终点 Cell{origGoal}）";
        EvasionLog(EvasionLogDetail.Full, v, $"{head}：绕行失败，开始临时退让，降级链 {string.Join(" → ", cfg.DegradeChain ?? DefaultDegradeChain)}");

        int level = 0;
        foreach (var stage in cfg.DegradeChain ?? DefaultDegradeChain) {
            level++;
            switch (stage) {
                case EvasionStage.RequestJobResequence:
                    // yzc: 内核不自行取消作业（§9.2 级别 3/4）：请业务层取消低优先级作业腾出路线，然后继续走降级链
                    Raise(AlarmLevel.Warning, AlarmKind.JobResequenceRequested, v.RmsId,
                          $"{head}：避让候选都不可行，请求作业重排——请业务层取消低优先级作业为车{v.RmsId} 腾出路线（请求 {CurrentRequestId(v) ?? "-"}）");
                    continue;
                case EvasionStage.Alarm:
                    Raise(AlarmLevel.Critical, AlarmKind.EvasionFailed, v.RmsId, $"{head}：降级链走完仍无法避让，继续等待，需人工处理");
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
                var r = PlanRoute(v, basis, c.Pose.CellIdx, $"EV-V{v.RmsId}", c.Pose.Axis);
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
                if (Now != basis.BuiltAtTick) {
                    basis = MakePlanBasis(v, obstacleSet, excludeSoft);
                    var r2 = PlanRoute(v, basis, c.Pose.CellIdx, $"EV-V{v.RmsId}", c.Pose.Axis);
                    if (!r2.Success || FinalStopReject(v, r2, req, startEntry) != null) {
                        EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis} 跨拍重算后不可行，放弃");
                        continue;
                    }
                    r = r2;
                }
                if (NewRouteId(v) is not string newId) return false;   // yzc: 编排层 #17：路线号取自持久序列，取号失败本次不避让
                var route = r with { RouteId = newId };
                if (v.ActiveJob is not { } job) return false;   // yzc: 编排层 #8：缺作业键不提交（不退化为车号序）
                // yzc: 避让规格 §15.4：临时退让全程期限 = max(预计时长 × 系数, 最小拍数)，接受时固定；嵌套退让是新的临时路线，期限重新固定
                double tripTicks = Math.Max(route.TotalDuration * 1000.0 / _map.TickMs * _cfg.EvasionTripFactor, _cfg.EvasionTripMinTicks);
                var cont = (v.Continuation ?? new ContinuationRecord(origGoal, job, route.RouteId))
                           // yzc: 嵌套退让保留续程上已有的待人工标记（只有人工 ResumeRequest 才能清），不在这里静默清掉
                           with { TripDeadlineUtc = _clock.UtcNow + TicksToSpan(tripTicks), ManualRequired = v.Continuation?.ManualRequired ?? false };
                // yzc: 编排层 #8/#12：临时路线沿用原作业的上下文（同一个定序键、同一个请求号），续程请求也带它；提交复查用同一份规划依据（#4）
                var intent = new CommitIntent(RoutePurpose.TemporaryEvasion, cont, v.Pending, "临时退让",
                                              FinalStop: rt => FinalStopReject(v, rt, req, startEntry));
                var res = CommitAndDispatch(v, route with { Job = job }, basis, intent);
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
                        Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, v.RmsId, $"{head}：候选 Cell{c.Pose.CellIdx} 落库失败，停止本轮避让：{res.Message}");
                        return false;
                    default:
                        EvasionLog(EvasionLogDetail.Full, v, $"{head}：候选 Cell{c.Pose.CellIdx}/{c.Pose.Axis} 放弃——{res.Message}");
                        break;
                }
            }
            EvasionLog(EvasionLogDetail.Full, v, $"{head}：第 {level} 级 {stage} 的可行候选提交都冲突（无副作用），降级");
        }
        // yzc: 降级链里没有配"告警"这一级也要告警：无法避让必须让人知道（§11.1 关闭级别也输出）
        Raise(AlarmLevel.Warning, AlarmKind.EvasionFailed, v.RmsId, $"{head}：降级链走完仍无法避让，继续等待");
        return false;
    }

    /// <summary>
    /// yzc: 避让规格 §16.1 第三关：最终临时停靠检查，无末步豁免。按路线实际末步姿态与驶入动作求停靠占格 ParkingFootprint：
    /// yzc: #28=否（车尾 AlwaysOn）= 末步驶入占格 ∪ 停点格（同格换向沿用进入该格那一步的占格）；#28=是 / 仅货位轴行进算车尾 = 只有停点格。
    /// yzc: 停靠占格里不得有禁停格、关键格、回避格（Key/Avoid 扩到整车是规格新增的保守策略）、他车占用；
    /// yzc: 停点格还要满足候选的可停规则（不是起点 / 冲突格 / 原终点，格类型可停）。返回拒绝原因，null = 通过
    /// </summary>
    private string? FinalStopReject(VehicleRuntime v, Route r, EvasionRequest req, IReadOnlyCollection<int>? startEntry) {
        if (r.Poses.Count < 2) return "路线没有换格";
        var last = r.Poses[r.LastStep];
        int stop = last.CellIdx;
        if (stop == req.SelfPose.CellIdx || stop == req.ConflictCell || stop == req.GoalCell) return $"停点 Cell{stop} 是起点 / 冲突格 / 原终点";
        var meta = _map.Cells[stop];
        bool preferred = req.Config.PreferredCells?.Contains(stop) == true;
        // yzc: 【章节12-Shk-策略模块】策略规格 C5 / ST-19：充电位只允许 Charging 末步，退让最终停靠一律拒绝充电位（即便在 PreferredCells 里）
        bool typeOk = preferred ? meta.Type is not (CellType.Wall or CellType.Charger)
                    : meta.Type is CellType.Road or CellType.Lane || meta.Type == CellType.Cell && req.Config.AllowStorageCells;
        if (!typeOk) return $"停点 Cell{stop} 类型 {meta.Type} 不能当临时停点";
        var footprint = new HashSet<int> { stop };
        if (_cfg.TailCells == TailCellMode.AlwaysOn) footprint.UnionWith(EntryCells(v, r, r.LastStep, startEntry));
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
    private EvasionContext BuildEvasionContext(VehicleRuntime v, Pose origin, int? conflictCell, int goalCell) {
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

    /// <summary>yzc: 一台车还会经过的格：当前路线已确认步 ~ 终点 ∪ 残余段未走完部分 ∪ 执行期占用（避让候选不能停在这些格上）</summary>
    private static HashSet<int> RemainingCells(VehicleRuntime u) {
        var set = u.OccupiedCells();
        if (u.Route is { } r)
            for (int s = Math.Max(0, u.ConfirmedStep); s <= r.LastStep; s++) set.Add(r.Poses[s].CellIdx);
        if (u.Residual is { } res)
            for (int s = res.Confirmed; s <= res.Route.LastStep && s <= res.Granted; s++) set.Add(res.Route.Poses[s].CellIdx);
        return set;
    }

    /// <summary>yzc: 挂起车被挡的那一格（等待图边上的步）；没有挂起或越界返回 null</summary>
    private static int? ConflictCellOf(VehicleRuntime v) =>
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
    private void RetryContinuations(int now, bool changed) {
        var list = _vehicles.Values.Where(v => v.Continuation != null)
            .OrderBy(v => v.Continuation!.Job.Key).ToList();   // yzc: 编排层 #12：按续程请求自带的完整定序键
        foreach (var v in list) {
            var c = v.Continuation!;
            if (c.ManualRequired || !ContinuationEligible(v)) continue;
            if (v.LastConfirmed.CellIdx == c.GoalCell) {
                if (ClearContinuation(v, null) && c.Job.RequestId is string rid) FinishRequest(v, rid);
                continue;
            }
            if (!changed && now < v.NextRetryTick) continue;
            if (v.LastTrialTick == now) continue;
            if (v.ReqProgress is { Exhausted: true }) continue;   // yzc: §16.2：自动恢复已停止（预算 / 时限），续程也是自动恢复，等人工
            v.LastTrialTick = now; v.NextRetryTick = now + _cfg.RetryEveryTicks;
            var res = PlanAndDispatch(v, c.GoalCell, c.Job, false, null, isReplan: false,
                                      intent: new CommitIntent(RoutePurpose.BusinessMove, null, v.Pending, "续程"));
            if (res.Outcome is CommitOutcome.Committed or CommitOutcome.DispatchUnknown) {
                CountRecovery(v);
                Raise(AlarmLevel.Info, AlarmKind.EvasionContinuation, v.RmsId,
                      $"车{v.RmsId} 临时退让结束，续程到原终点 Cell{c.GoalCell}（请求 {c.Job.RequestId}）：{res.Message}");
            } else if (res.FailReason == RouteFailReason.NoPath) {
                DeclareEnd(v, c.Job.RequestId, RequestOutcome.Unreachable, null, $"续程原终点 Cell{c.GoalCell} 在车型静态图上不可达");   // yzc: 【章节12-Shk-策略模块】E-13
                if (ClearContinuation(v, "原终点在车型静态动作图上不可达，终止续程") && v.ReqProgress != null) SetReqProgress(v, null);
            }
        }
    }

    /// <summary>
    /// yzc: 清除续程请求：避让规格 §6.4——先同步落库再改内存，写失败保留内存里的续程（不先清空后继续派车），告警并返回 false；
    /// yzc: why 非空时记一条撤销日志
    /// </summary>
    private bool ClearContinuation(VehicleRuntime v, string? why) {
        if (v.Continuation is not { } c) return true;
        try { WaitStore(SaveVehicleTask(v, VehicleWriteKind.Continuation, s => s with { Continuation = null }), "SaveContinuationAsync"); }   // shk：线 B 整行快照写【迁移方案§2.3.8】   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        catch (Exception ex) {
            Raise(AlarmLevel.Critical, AlarmKind.EvasionContinuation, v.RmsId, $"车{v.RmsId} 清除续程（原终点 Cell{c.GoalCell}）落库失败，续程保留：{ex.Message}");
            return false;
        }
        v.Continuation = null;
        if (why != null)
            Raise(AlarmLevel.Warning, AlarmKind.EvasionContinuation, v.RmsId, $"车{v.RmsId} 临时退让续程（原终点 Cell{c.GoalCell}）已撤销：{why}");
        return true;
    }

    /// <summary>yzc: 避让决策日志（§11.1）：按场地配置的等级过滤；摘要级 = Info，完整级 = Debug</summary>
    private void EvasionLog(EvasionLogDetail detail, VehicleRuntime v, string msg) {
        if (_evasionCfg.LogDetail < detail) return;
        Raise(detail == EvasionLogDetail.Full ? AlarmLevel.Debug : AlarmLevel.Info, AlarmKind.EvasionDecision, v.RmsId, msg);
    }
}
