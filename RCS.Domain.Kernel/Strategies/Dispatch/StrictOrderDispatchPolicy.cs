using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Dispatch/StrictOrderDispatchPolicy.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Dispatch，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
using System.Diagnostics;

namespace Kean.Domain.Kernel.Strategies.Dispatch;

/// <summary>
/// yzc: 策略规格 §3 —— 默认派车策略 StrictOrder + MinSumCost（纯函数，无 I/O、不读壁钟/随机数）。
///      流程（§3.4）：
///      ① 候选车硬过滤 + 作业准入（本层有车能做的单优先，见 OrderJobs）：按排队顺序一批一批看，车都配上就停；派不了的单不占 MaxJobsScanned；
///      ② 每行按时间下界初筛 K 车 → 两段时空整单试算（PlanJob）→ 电量硬项 → 只把 Ok 对连边；
///      ③ 第一级增广选行（保序），可选一次扩 K（Hall 瓶颈交替可达行集合）；
///      ④ 第二级矩形最小 Σ 代价覆盖 + 平局规范化；同一轮进某层的车超过该层剩余名额时，按作业键序保留、去掉多余的再配一次；
///      ⑤ 输出建议（按统一优先序：优先级降序 → OrderTimeUtc 升序 → RmsId 升序），交执行器逐个认领提交。
/// </summary>
public sealed class StrictOrderDispatchPolicy(StrategyConfig config) : IDispatchPolicy
{
    private readonly StrategyConfig _cfg = config.Validate();

    private sealed class Row
    {
        public required StrategyJob Job;
        public (IReadOnlyList<int> Vehicles, bool Quarantined, string? Text) Held = (Array.Empty<int>(), false, null);   // 起终点被谁占住
        public readonly List<(int Col, long Lb)> Ranked = new();   // yzc: 按 (LB, RmsId) 排好的可试候选
        public SkipReason? FilterReason;                            // yzc: 无候选时的原因
        public int Tried;                                           // yzc: Ranked 中已安排试算的前缀长度
        public bool AnyUnknown, AnyEnergyFail, AnyUntriedBudget, AnyInfeasible;
        public string? FullText;                                    // 有车能做但要去的层车数已到上限
    }

    private sealed record Trial(int Row, int Col);

    public AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget)
    {
        string hash = InputHasher.Hash(snap, _cfg);
        // yzc: Budget 与调用参数必须一致，否则拒绝该轮（§2）；配置版本不符同样整轮作废
        if (budget != snap.Budget) return Reject(hash, "快照 Budget 与调用参数不一致");
        if (snap.ConfigVersion != _cfg.Version) return Reject(hash, $"ConfigVersion 不符：快照 {snap.ConfigVersion} / 策略 {_cfg.Version}");
        if (snap.RunState != SiteRunState.Running) return Reject(hash, $"场地 {snap.RunState}，不派车");

        var d = _cfg.Dispatch;
        var sw = Stopwatch.StartNew();
        bool deterministic = true;

        // ---------- ① 候选车硬过滤（§3.2，任一不满足即不进矩阵，不是罚分）----------
        var vehicles = snap.Vehicles.Where(IsCandidate).OrderBy(v => v.RmsId).ToList();
        var energy = vehicles.ToDictionary(v => v.RmsId, v => EnergyEstimator.Of(v, snap, _cfg.Charging));

        // ---------- ① 作业准入（按作业键：优先级降序 → OrderTimeUtc 升序 → JobId）----------
        var endpoints = new EndpointOccupancy(snap);
        var capacity = new LayerCapacity(snap, _cfg.Layer);
        var (ordered, last) = OrderJobs(snap, vehicles, energy, endpoints);
        if (d.InOutRatio is { } ratio) ordered = InOutTurn.Order(ordered, ratio, snap.InOut, last);
        var skipped = new List<SkippedJob>();
        var rows = new List<Row>();
        var scannedIds = new List<string>();
        var spSeen = new HashSet<string>(StringComparer.Ordinal);
        // yzc: 已有活动认领的服务点键（同货物双取拒绝，ST-18）
        foreach (var j in snap.Jobs)
            if (j.ServicePointKey is not null && j.Status is not (JobStatus.New or JobStatus.Completed or JobStatus.Cancelled))
                spSeen.Add(j.ServicePointKey);
        var portUsed = new Dictionary<string, int>(StringComparer.Ordinal);
        var lanes = snap.Lanes.ToDictionary(l => l.LaneId);
        bool scanTruncated = false;
        int trialsUsed = 0, cursor = 0, evaluated = 0;

        // 取下一批有车可试的单（粗筛过的行下标）。派不了的单（起终点被占、该层已满、前置没满足等）只记原因、不占名额，
        // 免得排在前面的一串派不了的单把后面的全堵住；MaxJobsScanned 只限制真正要试算的单数
        List<int> Admit(int want)
        {
            var added = new List<int>();
            while (added.Count < want && cursor < ordered.Count)
            {
                if (evaluated >= budget.MaxJobsScanned || trialsUsed >= budget.MaxTrialsPerRound) { scanTruncated = true; break; }
                var job = ordered[cursor++];
                scannedIds.Add(job.JobId);
                if (!job.PreconditionsMet) { skipped.Add(new SkippedJob(job.JobId, SkipReason.PreconditionNotMet)); continue; }
                if (job.ServicePointKey is not null && spSeen.Contains(job.ServicePointKey))
                { skipped.Add(new SkippedJob(job.JobId, SkipReason.ServicePointBusy, job.ServicePointKey)); continue; }
                if (job.PortKey is not null)
                {
                    int remain = snap.PortRemaining.TryGetValue(job.PortKey, out var left) ? left : int.MaxValue;
                    if (portUsed.GetValueOrDefault(job.PortKey) >= remain)
                    { skipped.Add(new SkippedJob(job.JobId, SkipReason.PortFull, job.PortKey)); continue; }
                }
                // yzc: 【章节12-Shk-策略模块】§3.2 巷道准入不做派车期容量限制：同一巷道可同时准入多单，冲突交执行期方向锁 / 判据①（ST-25）

                // yzc: 准入不刷新 OrderTimeUtc；被跳过的作业保持原位置下一轮按原键参与
                if (job.ServicePointKey is not null) spSeen.Add(job.ServicePointKey);
                if (job.PortKey is not null) portUsed[job.PortKey] = portUsed.GetValueOrDefault(job.PortKey) + 1;

                // ---------- ② 边级过滤 + 时间下界排序（粗筛）----------
                var row = new Row { Job = job, Held = endpoints.Of(job.Pickup, job.Dropoff) };
                rows.Add(row);
                var reasons = new List<SkipReason>();
                for (int ci = 0; ci < vehicles.Count; ci++)
                {
                    var v = vehicles[ci];
                    var why = EdgeFilter(job, v, energy[v.RmsId]);
                    if (why is not null) { reasons.Add(why.Value); continue; }
                    if (capacity.FullLayer(v.RmsId, LayersOf(job)) is int full) { reasons.Add(SkipReason.LayerFull); row.FullText = capacity.Text(full); continue; }
                    // 起终点被别的车占住：除占位车自己外谁去都不可行，不进试算（占位车自己能接就由它接）
                    if (row.Held.Quarantined || row.Held.Vehicles.Any(r => r != v.RmsId)) { reasons.Add(SkipReason.EndpointOccupied); continue; }
                    var lb = planner.JobLowerBoundTicks(Request(snap, job, v));
                    if (lb is null) { reasons.Add(SkipReason.Infeasible); continue; }   // yzc: 拓扑确定不可达
                    row.Ranked.Add((ci, lb.Value));
                }
                if (row.Ranked.Count == 0) { row.FilterReason = MostSpecific(reasons); continue; }
                // yzc: 平局 RmsId（列下标即 RmsId 升序）
                row.Ranked.Sort((a, b) => a.Lb != b.Lb ? a.Lb.CompareTo(b.Lb) : a.Col.CompareTo(b.Col));
                evaluated++;
                added.Add(rows.Count - 1);
            }
            return added;
        }

        // ---------- ② 两段时空试算（预算：试算次数 / 单次节点 / 轮内展开总量）----------
        long expansionsUsed = 0;
        var edges = new List<MatchEdge>();
        var edgeInfo = new Dictionary<(int, int), (JobTrialResult Trial, AssignmentCost Cost)>();

        void RunTrials(List<Trial> plan)
        {
            if (plan.Count == 0) return;
            // yzc: 确定性配额：先按行键/车号划定每次试算的节点上限再启动，结果与并行度无关（ST-5）
            long remainingExp = budget.MaxPlanningExpansions - expansionsUsed;
            int quota = (int)Math.Min(budget.SearchNodeLimit, Math.Max(0, remainingExp / plan.Count));
            var results = new JobTrialResult[plan.Count];
            var po = new ParallelOptions { MaxDegreeOfParallelism = d.Parallelism };
            Parallel.For(0, plan.Count, po, i =>
            {
                var t = plan[i];
                // yzc: ms 急停：只作急停并标"非确定"（§3 边界 3）
                if (budget.EmergencyStopMs > 0 && sw.ElapsedMilliseconds > budget.EmergencyStopMs)
                {
                    results[i] = new JobTrialResult(TrialStatus.Unknown, 0, 0, 0, 0, 0, vehicles[t.Col].Pose, 0, 0, "急停");
                    return;
                }
                results[i] = TrialOne(snap, planner, rows[t.Row].Job, vehicles[t.Col], quota);
            });
            for (int i = 0; i < plan.Count; i++)
            {
                var t = plan[i];
                var res = results[i];
                trialsUsed++;
                expansionsUsed += res.NodesUsed;
                var row = rows[t.Row];
                if (res.Reason == "急停") deterministic = false;
                switch (res.Status)
                {
                    case TrialStatus.Unknown: row.AnyUnknown = true; continue;   // yzc: Unknown 不入图，也不得用估算冒充
                    case TrialStatus.Infeasible: row.AnyInfeasible = true; continue;
                }
                var v = vehicles[t.Col];
                // yzc: 电量硬项（§3.3）：Eavail ≥ k×(Ejob + E终点到桩 + E排队上界) + E保底；否则不连边
                if (!EnergyOk(snap, planner, v, energy[v.RmsId], res, out _)) { row.AnyEnergyFail = true; continue; }
                var cost = Cost(snap, row.Job, v, energy[v.RmsId], res, lanes);
                edges.Add(new MatchEdge(t.Row, t.Col, cost.Total));
                edgeInfo[(t.Row, t.Col)] = (res, cost);
            }
        }

        // ---------- ③ 第一级：增广选行 ----------
        // 选行按行序贪心：车都配上以后，后面的单不可能再入选，也不影响前面的结果，所以不用看完所有单
        var ops = new OperationCounter(budget.MaxMatchingOperations);
        var sel = new RowSelectionResult(Array.Empty<int>(), new Dictionary<int, int>(), true, null);
        var colOrder = Enumerable.Range(0, vehicles.Count).ToList();   // yzc: 列已按 RmsId 升序
        bool expandedK = false;
        CostAssignmentResult level2;
        while (true)
        {
            while (sel.SelectionComplete && sel.SelectedRows.Count < vehicles.Count)
            {
                var added = Admit(Math.Max(4, 2 * (vehicles.Count - sel.SelectedRows.Count)));
                if (added.Count == 0) break;
                var first = new List<Trial>();
                foreach (int ri in added)
                    foreach (var (col, _) in rows[ri].Ranked.Take(d.K))
                    {
                        if (trialsUsed + first.Count >= budget.MaxTrialsPerRound) { rows[ri].AnyUntriedBudget = true; break; }
                        first.Add(new Trial(ri, col));
                        rows[ri].Tried++;
                    }
                RunTrials(first);
                sel = RowSelector.Select(rows.Count, vehicles.Count, edges, ops);
            }

            // yzc: 扩 K（KMax>K 才启用，默认关闭）：从失败行的交替可达行集合 H 补试，增边后从首行重跑第一级；最多一次扩展轮
            if (!expandedK && d.KMax > d.K && sel.SelectionComplete && vehicles.Count > sel.Matching.Count)
            {
                var selectedSet = sel.SelectedRows.ToHashSet();
                var failed = Enumerable.Range(0, rows.Count).Where(r => !selectedSet.Contains(r) && rows[r].Ranked.Count > rows[r].Tried).ToList();
                if (failed.Count > 0)
                {
                    expandedK = true;
                    var h = RowSelector.AlternatingReachableRows(rows.Count, edges, sel.Matching, failed);
                    var extra = new List<Trial>();
                    foreach (int ri in h.OrderBy(x => x))
                    {
                        var row = rows[ri];
                        while (row.Tried < Math.Min(d.KMax, row.Ranked.Count))
                        {
                            if (trialsUsed + extra.Count >= budget.MaxTrialsPerRound) { row.AnyUntriedBudget = true; break; }
                            extra.Add(new Trial(ri, row.Ranked[row.Tried].Col));
                            row.Tried++;
                        }
                    }
                    RunTrials(extra);
                    if (extra.Count > 0) sel = RowSelector.Select(rows.Count, vehicles.Count, edges, ops);
                }
            }

            // ---------- ④ 第二级：矩形最小 Σ 代价覆盖 ----------
            level2 = sel.SelectedRows.Count == 0
                ? new CostAssignmentResult(new Dictionary<int, int>(), 0, true, true)
                : MinCostAssigner.Solve(sel.SelectedRows, colOrder, edges, sel.Matching, ops);
            // 超员时每次至少去掉一条边，去掉后空出来的车接着往后看单，所以循环必定结束
            if (!TrimOverfull(level2.Assignment)) break;
            sel = RowSelector.Select(rows.Count, vehicles.Count, edges, ops);
        }

        // 这一轮进某层的车超过剩余名额：按作业键序留下名额以内的，该层其余进层的边去掉；有超员返回 true
        bool TrimOverfull(IReadOnlyDictionary<int, int> assignment)
        {
            var cap = new LayerCapacity(snap, _cfg.Layer);
            var kept = new HashSet<(int Row, int Col)>();
            var over = new HashSet<int>();
            foreach (var (r, c) in assignment.OrderBy(x => x.Key))
            {
                var layers = LayersOf(rows[r].Job);
                if (cap.FullLayer(vehicles[c].RmsId, layers) is int full) { over.Add(full); rows[r].FullText = cap.Text(full); }
                else { cap.Enter(vehicles[c].RmsId, layers); kept.Add((r, c)); }
            }
            if (over.Count == 0) return false;
            edges.RemoveAll(e => !kept.Contains((e.Row, e.Col)) && LayersOf(rows[e.Row].Job).Any(l => over.Contains(l) && vehicles[e.Col].Pose.Layer != l));
            return true;
        }

        // ---------- ⑤ 输出 ----------
        var assignments = new List<Assignment>();
        foreach (var (ri, ci) in level2.Assignment)
        {
            var (trial, cost) = edgeInfo[(ri, ci)];
            var job = rows[ri].Job;
            var v = vehicles[ci];
            assignments.Add(new Assignment(job.JobId, job.Segment, v.RmsId, cost.Total, trial.CompletionTick, cost,
                new AssignmentBasis(snap.BuildId, snap.ConfigVersion, v.Generation, job.Version),
                job.Priority, job.OrderTimeUtc, trial.EnergyWh));
        }
        // yzc: 提交/让行/牺牲车统一用（优先级降序、OrderTimeUtc 升序、RmsId 升序）
        assignments = assignments.OrderByDescending(a => a.Priority).ThenBy(a => a.OrderTimeUtc).ThenBy(a => a.RmsId).ToList();

        var assignedRows = level2.Assignment.Keys.ToHashSet();
        bool anyIncompleteRow = false;
        var rowsWithEdge = edges.Select(e => e.Row).ToHashSet();
        for (int ri = 0; ri < rows.Count; ri++)
        {
            if (assignedRows.Contains(ri)) continue;
            var row = rows[ri];
            bool hasEdge = rowsWithEdge.Contains(ri);
            bool untriedBeyondK = row.Ranked.Count > row.Tried;   // yzc: 粗筛外未查
            if (row.AnyUnknown || row.AnyUntriedBudget || untriedBeyondK) anyIncompleteRow = true;
            SkipReason reason =
                row.FilterReason is SkipReason fr ? fr
                : !hasEdge && row.FullText is not null ? SkipReason.LayerFull
                : hasEdge ? (sel.StoppedAtRow is int stop && ri >= stop ? SkipReason.MatchingBudgetExhausted : SkipReason.NotSelected)
                : row.AnyUntriedBudget ? SkipReason.TrialBudgetExhausted
                : row.AnyUnknown ? SkipReason.TrialUnknown
                : row.AnyEnergyFail ? SkipReason.EnergyInsufficient
                : SkipReason.Infeasible;
            var detail = new[] { row.Held.Text, reason == SkipReason.LayerFull ? row.FullText : null, untriedBeyondK ? $"K 外未查 {row.Ranked.Count - row.Tried} 车" : null }.Where(x => x is not null).ToList();
            skipped.Add(new SkippedJob(row.Job.JobId, reason, detail.Count == 0 ? null : string.Join("；", detail), row.Held.Text is null ? null : row.Held.Vehicles));
        }

        bool selectionComplete = sel.SelectionComplete;
        bool isComplete = !scanTruncated && !anyIncompleteRow && selectionComplete && deterministic;
        var graphHash = InputHasher.Sha(string.Join(";", edges.OrderBy(e => e.Row).ThenBy(e => e.Col).Select(e => $"{e.Row}-{e.Col}:{e.Cost}")));
        var scope = new MatchingScope(scannedIds, sel.SelectedRows.Select(r => rows[r].Job.JobId).ToList(),
            vehicles.Select(v => v.RmsId).ToList(), graphHash);
        return new AssignmentResult(assignments, skipped, isComplete, selectionComplete,
            selectionComplete && level2.CostOptimal, scope, trialsUsed, expansionsUsed, ops.Used, hash, deterministic, NotReached: ordered.Count - cursor);
    }

    #region 过滤 / 试算 / 代价

    /// <summary>yzc: 候选车硬过滤（§3.2）：场地 Running 已在入口判；车 Idle、无路线/排队/续程/取消/下发未知；无活动认领。</summary>
    // yzc: 【章节12-Shk-策略模块】E-12：候选口径唯一映射（与快照 Blocks / 置脏签名同源）
    private static bool IsCandidate(StrategyVehicle v) => Rules.DispatchEligibility.IsCandidate(v);

    private static int[] LayersOf(StrategyJob job) =>
        job.Pickup.Layer == job.Dropoff.Layer ? new[] { job.Pickup.Layer } : new[] { job.Pickup.Layer, job.Dropoff.Layer };

    /// <summary>
    /// 新作业的排队顺序：优先级降序 → 通道里有车在忙的往后放 → 下单时间升序 → JobId；Last = 往后放的单。
    /// 层多车少时，严格按下单时间会让车做一单换一层，时间都花在提升机上。所以同优先级内，本层正好有车能做的单按原时间排，
    /// 要别层的车过来做的单按晚下单 CrossLayerOrderDelaySec 秒排：车先做完本层的活再走，而别层的单最多被晚这么久的单插到前面，不会一直等。
    /// 一层有几台能接单的车，就有几单算"本层能做"，起点通道里已有车在忙的最后才算：后到的车只能停在口上等。
    /// 通道在忙、本层又没有多余的车的，等别的单都派完再派，不让车闲着
    /// </summary>
    private (List<StrategyJob> Jobs, IReadOnlySet<string> Last) OrderJobs(StrategySnapshot snap, List<StrategyVehicle> vehicles, IReadOnlyDictionary<int, EnergyEstimator.Available> energy, EndpointOccupancy endpoints)
    {
        var ordered = snap.Jobs
            .Where(j => j.Status == JobStatus.New && j.Segment == 1)   // yzc: 段2续派不是新作业，不重新指派
            .OrderByDescending(j => j.Priority).ThenBy(j => j.OrderTimeUtc).ThenBy(j => j.JobId, StringComparer.Ordinal)
            .ToList();
        int delay = _cfg.Layer.AllowChangeLayer ? _cfg.Layer.CrossLayerOrderDelaySec : 0;
        var free = vehicles.GroupBy(v => v.Pose.Layer).ToDictionary(g => g.Key, g => g.ToList());
        var busy = snap.Lanes.Where(l => l.Busy).Select(l => l.LaneId).ToHashSet();
        var at = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var last = new HashSet<string>(StringComparer.Ordinal);
        bool Can(StrategyJob j, StrategyVehicle v) => EdgeFilter(j, v, energy[v.RmsId]) is null && endpoints.Of(j.Pickup, j.Dropoff) is { Quarantined: false } held && held.Vehicles.All(r => r == v.RmsId);
        bool Take(StrategyJob j)
        {
            var own = j.PreconditionsMet && free.TryGetValue(j.Pickup.Layer, out var here) ? here.FirstOrDefault(v => Can(j, v)) : null;
            at[j.JobId] = own is null ? j.OrderTimeUtc.AddSeconds(delay) : j.OrderTimeUtc;
            return own is not null && free[j.Pickup.Layer].Remove(own);
        }
        var later = new List<StrategyJob>();
        foreach (var j in ordered)
        {
            if (j.PickupLane is int lane && busy.Contains(lane)) later.Add(j);
            else if (Take(j) && j.PickupLane is int entered) busy.Add(entered);   // 这一轮前面已有一单要进去
        }
        foreach (var j in later) if (!Take(j)) last.Add(j.JobId);
        return (ordered.OrderByDescending(j => j.Priority).ThenBy(j => last.Contains(j.JobId)).ThenBy(j => at[j.JobId]).ThenBy(j => j.JobId, StringComparer.Ordinal).ToList(), last);
    }

    private SkipReason? EdgeFilter(StrategyJob job, StrategyVehicle v, EnergyEstimator.Available e)
    {
        if (job.Barred?.Contains(v.RmsId) == true) return SkipReason.Jammed;
        var cap = v.Capability;
        if (job.Requirement.LoadKg > cap.MaxLoadKg) return SkipReason.CapabilityMismatch;
        if (job.Requirement.ForkKind is not null && cap.ForkKind is not null && job.Requirement.ForkKind != cap.ForkKind) return SkipReason.CapabilityMismatch;
        if (cap.ReachableLayers is not null && (!cap.ReachableLayers.Contains(job.Pickup.Layer) || !cap.ReachableLayers.Contains(job.Dropoff.Layer)))
            return SkipReason.CapabilityMismatch;
        // yzc: AllowChangeLayer=false 是展开硬过滤（§5.3）；跨层偏好绝不降级成硬过滤，但开关本身是硬的
        if (!_cfg.Layer.AllowChangeLayer && (v.Pose.Layer != job.Pickup.Layer || job.Pickup.Layer != job.Dropoff.Layer))
            return SkipReason.LayerChangeForbidden;
        if (_cfg.Charging.Enabled && e.Wh is null) return SkipReason.EnergyUnknown;   // yzc: 遥测未知生产默认不派新单
        if (_cfg.Charging.Enabled && e.SocPercent < _cfg.Charging.ChargeThreshold) return SkipReason.EnergyInsufficient;   // 低电量线以下不派新任务，等充电
        // yzc: 【章节12-Shk-策略模块】巷道不是边级硬过滤（§3.2/ST-25），只在 Cost 里加 LaneCongestionPenalty 软项
        return null;
    }

    private static SkipReason MostSpecific(List<SkipReason> reasons)
    {
        // yzc: 多车各自原因不同时，取"最接近可行"的原因，便于业务判断留池等待
        foreach (var r in new[] { SkipReason.EndpointOccupied, SkipReason.LayerFull, SkipReason.EnergyUnknown, SkipReason.EnergyInsufficient, SkipReason.Jammed, SkipReason.Infeasible,
                     SkipReason.LayerChangeForbidden, SkipReason.CapabilityMismatch })
            if (reasons.Contains(r)) return r;
        return SkipReason.NoCandidateVehicle;
    }

    internal static JobTrialRequest Request(StrategySnapshot snap, StrategyJob job, StrategyVehicle v)
    {
        // yzc: 真实上下文：段1 用车当前 Height/Load；段2 用取货后的上下文（Load=Loaded）
        var before = v.Context with { Axis = v.Pose.Axis, FromStandstill = true, TimingMultiplier = v.TimingMultiplier };
        var after = before with { Load = LoadState.Loaded };
        var afterDrop = before with { Load = LoadState.Empty };
        return new JobTrialRequest(v.RmsId, v.Pose, snap.NowTick, job.Pickup, job.Dropoff, before, after, afterDrop);
    }

    private JobTrialResult TrialOne(StrategySnapshot snap, ITrialPlanner planner, StrategyJob job, StrategyVehicle v, int quota)
    {
        var req = Request(snap, job, v);
        if (_cfg.Dispatch.Segment2 == Segment2Mode.SpatioTemporal) return planner.PlanJob(req, new SearchLimit(quota));
        // yzc: Static 段2 仅另期实验模式（§3.3【偏离】）：段1 时空 + 段2 静态估算；不承诺误差抵消
        var s1 = planner.Plan(v.RmsId, v.Pose, job.Pickup, req.BeforePickup, snap.NowTick, new SearchLimit(quota));
        if (s1.Status != TrialStatus.Ok) return new JobTrialResult(s1.Status, 0, 0, 0, 0, 0, v.Pose, 0, s1.NodesUsed, s1.Reason);
        var s2 = planner.StaticDuration(v.ModelId, v.TimingMultiplier, s1.EndPose, job.Dropoff, req.AfterPickup, new SearchLimit(Math.Max(0, quota - s1.NodesUsed)));
        int nodes = s1.NodesUsed + s2.NodesUsed;
        if (s2.Status != TrialStatus.Ok) return new JobTrialResult(s2.Status, s1.DurationTicks, 0, 0, 0, 0, s1.EndPose, 0, nodes, s2.Reason);
        return new JobTrialResult(TrialStatus.Ok, s1.DurationTicks, 0, s2.DurationTicks, 0,
            s1.ArrivalTick + s2.DurationTicks, s2.EndPose, s1.EnergyWh + s2.EnergyWh, nodes);
    }

    /// <summary>yzc: 电量硬项（§3.3 / §4.3）：全部 Wh；到桩能耗用静态最短 × 拥堵系数作估算上界（demo 声明：需现场标定）。</summary>
    private bool EnergyOk(StrategySnapshot snap, ITrialPlanner planner, StrategyVehicle v, EnergyEstimator.Available e, JobTrialResult res, out string note)
    {
        note = "";
        var c = _cfg.Charging;
        if (!c.Enabled) return true;
        if (e.Wh is null) { note = e.Note; return false; }
        var toCharger = ChargerReach.MinEnergyToCharger(snap, planner, v, res.EndPose, c);
        // 充电位全停用或都到不了：电量到工作电量的车照常派（用户 2026-12-22 定）
        if (toCharger is null && !(e.SocPercent >= c.WorkSoc)) { note = "作业终点无可达正常充电位"; return false; }
        double need = c.SafetyFactor * (res.EnergyWh + (toCharger ?? 0)) + c.ReserveWh;
        note = $"Eavail={e.Wh:F1} need={need:F1}";
        return e.Wh.Value >= need;
    }

    private AssignmentCost Cost(StrategySnapshot snap, StrategyJob job, StrategyVehicle v, EnergyEstimator.Available e, JobTrialResult res,
        IReadOnlyDictionary<int, LaneView> lanes)
    {
        var d = _cfg.Dispatch;
        // yzc: 代价单位统一为拍，全部非负（§3.3）；Duration = 预计完成拍 − 当前拍（T1+Tpick+T2+Tdrop，ETA 口径）
        long duration = checked((long)res.CompletionTick - snap.NowTick);
        long cross = v.Pose.Layer != job.Pickup.Layer ? checked(d.Wcross + _cfg.Layer.CrossLayerPreferencePenalty) : 0;
        long late = job.DeadlineTick is int dl ? checked(d.Wlate * Math.Max(0, (long)res.CompletionTick - dl)) : 0;
        long soc = 0;
        if (d.Wsoc > 0 && e.Wh is double wh)
        {
            double socAfter = (wh - res.EnergyWh) / _cfg.Charging.EffectiveCapacityWh * 100.0;
            // yzc: 钳位后再转 long：极端权重 / 异常电量不会溢出成负代价（负代价边会让匹配器抛异常）
            double pen = Math.Ceiling(d.Wsoc * Math.Max(0, d.SocSoftPercent - socAfter));
            soc = double.IsFinite(pen) ? (long)Math.Min(pen, long.MaxValue / 8) : long.MaxValue / 8;
        }
        // yzc: 【章节12-Shk-策略模块】巷道拥堵软项（§3.3）：LaneCongestionPenalty × LaneLoad(目标巷道)，默认 0，只改代价不改可行性（ST-25）。
        //      注意：LaneLoad 只与作业相关 → 对同一行所有车是同一常数，按 ST-12 在第二级（行集合已定）不改指派；
        //      它只在代价分解/ETA 诊断里可见。要真正改变排序需映射进作业优先级或做成车相关项（规格评审意见，见工作存档）。
        long lanePen = 0;
        if (d.LaneCongestionPenalty > 0 && job.Lane is not null && lanes.TryGetValue(job.Lane.LaneId, out var lane))
            lanePen = checked(d.LaneCongestionPenalty * lane.Load);
        return new AssignmentCost(duration, cross, late, soc, lanePen);
    }

    #endregion

    private static AssignmentResult Reject(string hash, string reason) =>
        new(Array.Empty<Assignment>(), Array.Empty<SkippedJob>(), false, false, false,
            new MatchingScope(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<int>(), ""), 0, 0, 0, hash, true, reason);
}

/// <summary>一个能去的桩；EtoWh = 预计到桩耗能</summary>
public sealed record ChargerOption(ChargerView Charger, double EtoWh);

/// <summary>yzc: 到桩能耗估算（派车电量硬项与充电策略共用同一安全口径，§4.2）。</summary>
public static class ChargerReach
{
    /// <summary>yzc: 从 from 到任一正常可达桩的最小 (静态能耗×拥堵系数 + 排队能耗上界)；无可达桩返回 null。
    /// 只算做完这单还够不够开到桩：现在桩上有没有车不管，做完时多半已经换了，占着的按排队多算能耗</summary>
    public static double? MinEnergyToCharger(StrategySnapshot snap, ITrialPlanner planner, StrategyVehicle v, Pose from, ChargingConfig c)
    {
        double? best = null;
        foreach (var ch in snap.Chargers.Where(ch => ch.Healthy))
        {
            var r = planner.StaticDuration(v.ModelId, v.TimingMultiplier, from, new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }),
                new MotionContext(from.Axis, v.Context.Height, LoadState.Empty, true, v.TimingMultiplier), new SearchLimit(snap.Budget.SearchNodeLimit));
            if (r.Status != TrialStatus.Ok) continue;
            double e = r.EnergyWh * c.ChargerReachCongestionFactor + QueueWh(ch, c);
            if (best is null || e < best) best = e;
        }
        return best;
    }

    /// <summary>yzc: 正常可用桩：健康，且空闲或排队未超上界（有界排队）。
    /// yzc: 评审修正：桩上停着一台没有充电意图的车（充完电 / 被派到桩格后空闲）时，它不会自己离开，排队永远轮不到——视为不可用；
    /// yzc: 停着的正是本车（forRms）时可原地充电，照常可用</summary>
    public static IEnumerable<ChargerView> Usable(StrategySnapshot snap, ChargingConfig c, int? forRms = null) =>
        snap.Chargers.Where(ch => ch.Healthy && (!ch.ParkedBlocked || ch.OccupiedByRmsId == forRms)
                                  && (ch.OccupiedByRmsId is null || ch.OccupiedByRmsId == forRms || ch.QueueLength < c.MaxQueueLength))
            .OrderBy(ch => ch.Code, StringComparer.Ordinal);

    /// <summary>一辆车能去的桩，按优先顺序排好（自动充电、人工去充电共用）；cross = 可以跨层</summary>
    public static List<ChargerOption> Options(StrategySnapshot snap, ITrialPlanner planner, StrategyVehicle v, ChargingConfig c, LayerCapacity capacity, bool cross)
    {
        var options = new List<ChargerOption>();
        foreach (var ch in Usable(snap, c, v.RmsId))
        {
            if (!cross && ch.Layer != v.Pose.Layer) continue;
            if (capacity.FullLayer(v.RmsId, ch.Layer) is not null) continue;
            var r = planner.StaticDuration(v.ModelId, v.TimingMultiplier, v.Pose, new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }),
                new MotionContext(v.Pose.Axis, v.Context.Height, LoadState.Empty, true, v.TimingMultiplier), new SearchLimit(snap.Budget.SearchNodeLimit));
            if (ch.OccupiedByRmsId == v.RmsId) options.Add(new ChargerOption(ch, 0));
            else if (r.Status == TrialStatus.Ok) options.Add(new ChargerOption(ch, r.EnergyWh * c.ChargerReachCongestionFactor));
        }
        // yzc: 选位顺序（§4.4）：本车所在桩 → 当前层 → 空闲 → 排队最少；平局按预计到桩耗能、Code
        return options
            .OrderBy(o => o.Charger.OccupiedByRmsId == v.RmsId ? 0 : 1)
            .ThenBy(o => o.Charger.Layer == v.Pose.Layer ? 0 : 1)
            .ThenBy(o => o.Charger.OccupiedByRmsId is null ? 0 : 1)
            .ThenBy(o => o.Charger.QueueLength)
            .ThenBy(o => o.EtoWh)
            .ThenBy(o => o.Charger.Code, StringComparer.Ordinal)
            .ToList();
    }

    public static double QueueWh(ChargerView ch, ChargingConfig c) =>
        ch.OccupiedByRmsId is null && ch.QueueLength == 0 ? 0 : c.EffectivePower.WaitW * c.MaxQueueWaitSec / 3600.0;
}
