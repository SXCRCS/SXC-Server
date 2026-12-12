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
///      ① 候选车硬过滤 + 作业准入（按作业键序最多 MaxJobsScanned 行）；
///      ② 每行按时间下界初筛 K 车 → 两段时空整单试算（PlanJob）→ 电量硬项 → 只把 Ok 对连边；
///      ③ 第一级增广选行（保序），可选一次扩 K（Hall 瓶颈交替可达行集合）；
///      ④ 第二级矩形最小 Σ 代价覆盖 + 平局规范化；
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
        var ordered = snap.Jobs
            .Where(j => j.Status == JobStatus.New && j.Segment == 1)   // yzc: 段2续派不是新作业，不重新指派
            .OrderByDescending(j => j.Priority).ThenBy(j => j.OrderTimeUtc).ThenBy(j => j.JobId, StringComparer.Ordinal)
            .ToList();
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
        foreach (var job in ordered)
        {
            if (scannedIds.Count >= budget.MaxJobsScanned)
            {
                scanTruncated = true;
                skipped.Add(new SkippedJob(job.JobId, SkipReason.NotScanned));
                continue;
            }
            scannedIds.Add(job.JobId);
            if (!job.PreconditionsMet) { skipped.Add(new SkippedJob(job.JobId, SkipReason.PreconditionNotMet)); continue; }
            if (job.ServicePointKey is not null && spSeen.Contains(job.ServicePointKey))
            { skipped.Add(new SkippedJob(job.JobId, SkipReason.ServicePointBusy, job.ServicePointKey)); continue; }
            if (job.PortKey is not null)
            {
                int remain = snap.PortRemaining.TryGetValue(job.PortKey, out var r) ? r : int.MaxValue;
                if (portUsed.GetValueOrDefault(job.PortKey) >= remain)
                { skipped.Add(new SkippedJob(job.JobId, SkipReason.PortFull, job.PortKey)); continue; }
            }
            // yzc: 【章节12-Shk-策略模块】§3.2 巷道准入不做派车期容量限制：同一巷道可同时准入多单，冲突交执行期方向锁 / 判据①（ST-25）

            // yzc: 准入不刷新 OrderTimeUtc；被跳过的作业保持原位置下一轮按原键参与
            if (job.ServicePointKey is not null) spSeen.Add(job.ServicePointKey);
            if (job.PortKey is not null) portUsed[job.PortKey] = portUsed.GetValueOrDefault(job.PortKey) + 1;
            rows.Add(new Row { Job = job });
        }

        // ---------- ② 边级过滤 + 时间下界排序（粗筛）----------
        var endpoints = new EndpointOccupancy(snap);
        for (int ri = 0; ri < rows.Count; ri++)
        {
            var row = rows[ri];
            var reasons = new List<SkipReason>();
            row.Held = endpoints.Of(row.Job.Pickup, row.Job.Dropoff);
            for (int ci = 0; ci < vehicles.Count; ci++)
            {
                var v = vehicles[ci];
                var why = EdgeFilter(row.Job, v, energy[v.RmsId]);
                if (why is not null) { reasons.Add(why.Value); continue; }
                // 起终点被别的车占住：除占位车自己外谁去都不可行，不进试算（占位车自己能接就由它接）
                if (row.Held.Quarantined || row.Held.Vehicles.Any(r => r != v.RmsId)) { reasons.Add(SkipReason.EndpointOccupied); continue; }
                var lb = planner.JobLowerBoundTicks(Request(snap, row.Job, v));
                if (lb is null) { reasons.Add(SkipReason.Infeasible); continue; }   // yzc: 拓扑确定不可达
                row.Ranked.Add((ci, lb.Value));
            }
            // yzc: 平局 RmsId（列下标即 RmsId 升序）
            row.Ranked.Sort((a, b) => a.Lb != b.Lb ? a.Lb.CompareTo(b.Lb) : a.Col.CompareTo(b.Col));
            if (row.Ranked.Count == 0)
                row.FilterReason = vehicles.Count == 0 ? SkipReason.NoCandidateVehicle : MostSpecific(reasons);
        }

        // ---------- ② 两段时空试算（预算：试算次数 / 单次节点 / 轮内展开总量）----------
        int trialsUsed = 0;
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

        var first = new List<Trial>();
        foreach (var (row, ri) in rows.Select((r, i) => (r, i)))
        {
            foreach (var (col, _) in row.Ranked.Take(d.K))
            {
                if (trialsUsed + first.Count >= budget.MaxTrialsPerRound) { row.AnyUntriedBudget = true; break; }
                first.Add(new Trial(ri, col));
                row.Tried++;
            }
        }
        RunTrials(first);

        // ---------- ③ 第一级：增广选行 ----------
        var ops = new OperationCounter(budget.MaxMatchingOperations);
        var sel = RowSelector.Select(rows.Count, vehicles.Count, edges, ops);

        // yzc: 扩 K（KMax>K 才启用，默认关闭）：从失败行的交替可达行集合 H 补试，增边后从首行重跑第一级；最多一次扩展轮
        if (d.KMax > d.K && sel.SelectionComplete)
        {
            var selectedSet = sel.SelectedRows.ToHashSet();
            var failed = Enumerable.Range(0, rows.Count).Where(r => !selectedSet.Contains(r) && rows[r].Ranked.Count > rows[r].Tried).ToList();
            bool freeCol = vehicles.Count > sel.Matching.Count;
            if (failed.Count > 0 && freeCol)
            {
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
        var colOrder = Enumerable.Range(0, vehicles.Count).ToList();   // yzc: 列已按 RmsId 升序
        CostAssignmentResult level2 = sel.SelectedRows.Count == 0
            ? new CostAssignmentResult(new Dictionary<int, int>(), 0, true, true)
            : MinCostAssigner.Solve(sel.SelectedRows, colOrder, edges, sel.Matching, ops);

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
        for (int ri = 0; ri < rows.Count; ri++)
        {
            if (assignedRows.Contains(ri)) continue;
            var row = rows[ri];
            bool hasEdge = edges.Any(e => e.Row == ri);
            bool untriedBeyondK = row.Ranked.Count > row.Tried;   // yzc: 粗筛外未查
            if (row.AnyUnknown || row.AnyUntriedBudget || untriedBeyondK) anyIncompleteRow = true;
            SkipReason reason =
                row.FilterReason is SkipReason fr ? fr
                : hasEdge ? (sel.StoppedAtRow is int stop && ri >= stop ? SkipReason.MatchingBudgetExhausted : SkipReason.NotSelected)
                : row.AnyUntriedBudget ? SkipReason.TrialBudgetExhausted
                : row.AnyUnknown ? SkipReason.TrialUnknown
                : row.AnyEnergyFail ? SkipReason.EnergyInsufficient
                : SkipReason.Infeasible;
            var detail = new[] { row.Held.Text, untriedBeyondK ? $"K 外未查 {row.Ranked.Count - row.Tried} 车" : null }.Where(x => x is not null).ToList();
            skipped.Add(new SkippedJob(row.Job.JobId, reason, detail.Count == 0 ? null : string.Join("；", detail), row.Held.Text is null ? null : row.Held.Vehicles));
        }

        bool selectionComplete = sel.SelectionComplete;
        bool isComplete = !scanTruncated && !anyIncompleteRow && selectionComplete && deterministic;
        var graphHash = InputHasher.Sha(string.Join(";", edges.OrderBy(e => e.Row).ThenBy(e => e.Col).Select(e => $"{e.Row}-{e.Col}:{e.Cost}")));
        var scope = new MatchingScope(scannedIds, sel.SelectedRows.Select(r => rows[r].Job.JobId).ToList(),
            vehicles.Select(v => v.RmsId).ToList(), graphHash);
        return new AssignmentResult(assignments, skipped, isComplete, selectionComplete,
            selectionComplete && level2.CostOptimal, scope, trialsUsed, expansionsUsed, ops.Used, hash, deterministic);
    }

    #region 过滤 / 试算 / 代价

    /// <summary>yzc: 候选车硬过滤（§3.2）：场地 Running 已在入口判；车 Idle、无路线/排队/续程/取消/下发未知；无活动认领。</summary>
    // yzc: 【章节12-Shk-策略模块】E-12：候选口径唯一映射（与快照 Blocks / 置脏签名同源）
    private static bool IsCandidate(StrategyVehicle v) => Rules.DispatchEligibility.IsCandidate(v);

    private SkipReason? EdgeFilter(StrategyJob job, StrategyVehicle v, EnergyEstimator.Available e)
    {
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
        foreach (var r in new[] { SkipReason.EndpointOccupied, SkipReason.EnergyUnknown, SkipReason.EnergyInsufficient, SkipReason.Infeasible,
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
        if (toCharger is null) { note = "作业终点无可达正常充电位"; return false; }
        double need = c.SafetyFactor * (res.EnergyWh + toCharger.Value) + c.ReserveWh;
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

/// <summary>yzc: 到桩能耗估算（派车电量硬项与充电策略共用同一安全口径，§4.2）。</summary>
public static class ChargerReach
{
    /// <summary>yzc: 从 from 到任一正常可达桩的最小 (静态能耗×拥堵系数 + 排队能耗上界)；无可达桩返回 null。</summary>
    public static double? MinEnergyToCharger(StrategySnapshot snap, ITrialPlanner planner, StrategyVehicle v, Pose from, ChargingConfig c)
    {
        double? best = null;
        foreach (var ch in Usable(snap, c, v.RmsId))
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

    public static double QueueWh(ChargerView ch, ChargingConfig c) =>
        ch.OccupiedByRmsId is null && ch.QueueLength == 0 ? 0 : c.EffectivePower.WaitW * c.MaxQueueWaitSec / 3600.0;
}
