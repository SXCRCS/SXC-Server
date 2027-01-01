using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Dispatch;

/// <summary>
/// 默认派车策略 StrictOrder + MinSumCost（纯函数，无 I/O、不读壁钟/随机数）。
///      流程：
///      ① 候选车硬过滤 + 作业准入（本层有车能做的单优先，见 OrderJobs）：按排队顺序一批一批看，车都配上就停；派不了的、试算走不通的单不占试算名额（MaxTrialsPerRound）；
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
        public readonly List<(int Col, long Lb)> Ranked = new();   // 按 (LB, RmsId) 排好的可试候选
        public SkipReason? FilterReason;                            // 无候选时的原因
        public int Tried;                                           // Ranked 中已安排试算的前缀长度
        public bool AnyUnknown, AnyEnergyFail, AnyUntriedBudget, AnyInfeasible;
        public string? FullText;                                    // 有车能做但要去的层车数已到上限
        public string? KeepText;                                    // 有车能做但它是保留层最后 1 台，不能叫走
        public (int Col, long Lb)? Spare;                           // 人工解绑前的车：能做，但先不用它
        public List<int>? InWay;                                    // 走不通时挡在路上的车，没有车挡着为空；没试过为 null
        public bool OthersBusy;                                     // … 本层还有别的能做这张单的车在忙，等它
        public int Untried => Ranked.Count - Tried;                 // 粗筛 K 之外没查的车
    }

    private sealed record Trial(int Row, int Col);

    public AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget)
    {
        // Budget 与调用参数必须一致，否则拒绝该轮；配置版本不符同样整轮作废
        if (budget != snap.Budget) return Reject("快照 Budget 与调用参数不一致");
        if (snap.ConfigVersion != _cfg.Version) return Reject($"ConfigVersion 不符：快照 {snap.ConfigVersion} / 策略 {_cfg.Version}");
        if (snap.RunState != SiteRunState.Running) return Reject($"场地 {snap.RunState}，不派车");

        var d = _cfg.Dispatch;

        // ---------- ① 候选车硬过滤（任一不满足即不进矩阵，不是罚分）----------
        var vehicles = snap.Vehicles.Where(IsCandidate).OrderBy(v => v.RmsId).ToList();
        var energy = vehicles.ToDictionary(v => v.RmsId, v => EnergyEstimator.Of(v, snap, _cfg.Charging));

        // ---------- ① 作业准入（按作业键：优先级降序 → OrderTimeUtc 升序 → JobId）----------
        var endpoints = new EndpointOccupancy(snap);
        var capacity = new LayerCapacity(snap, _cfg.Layer);
        // 什么时候从别的层叫车（用户 2026-12-24 定）：
        // ① 本层有车，但都做不了这张单，马上叫：驮着货在等的车做不了它正在等的那一单（优先级是最高的，见 PassLead）
        // ② 本层缺车已经连续满防抖时间才叫，那一层也要让得起（怎么算见 LayerShortage）；那一层只数不比这张单低的单，急单才叫得到车
        // ③ 本层没车已经等得太久（NoCarWaitSeconds），那一层有 2 台以上车就叫一台，不算账
        // 保留层最后 1 台能干活的车，以上哪一种都不能叫走（用户 2026-12-26 定）
        var working = Rules.DispatchEligibility.Able(snap, _cfg.Charging);
        var able = working.GroupBy(Rules.DispatchEligibility.FinalLayer).ToDictionary(g => g.Key, g => g.Count());
        var orders = LayerCapacity.Orders(snap);
        var loads = snap.Jobs.Select(j => j.Priority).Distinct().ToDictionary(p => p, p => LayerCapacity.Orders(snap, p));
        bool Stays(Row row, StrategyVehicle v, IReadOnlyDictionary<int, int> able)
        {
            var j = row.Job;
            int to = j.Pickup.Layer, from = v.Pose.Layer, cars = able.GetValueOrDefault(to);
            if (from == to) return false;
            if (_cfg.Layer.Reserved(from) && able.GetValueOrDefault(from) <= 1)
            {
                row.KeepText = $"第 {from} 层是保留层，只剩车 {v.RmsId} 能干活，不能叫走";
                return true;
            }
            // 本层原有的车（这一轮刚派过来的不在里面）都做不了这张单
            var own = working.Where(x => Rules.DispatchEligibility.FinalLayer(x) == to).ToList();
            bool awaited = j.Priority == int.MaxValue;
            if ((awaited || own.Count > 0) && own.All(x => j.Barred?.Contains(x.RmsId) == true || awaited && x.Blocks.HasFlag(VehicleBlock.Holding))) return false;
            int wanted = orders.GetValueOrDefault(to), others = able.GetValueOrDefault(from);
            if (cars == 0 && others >= 2 && snap.NoCarLayers?.Contains(to) == true) return false;
            return snap.ShortLayers?.Contains(to) != true || !LayerShortage.Short(wanted, cars) || !LayerShortage.Gives(loads[j.Priority].GetValueOrDefault(from), others, wanted, cars);
        }
        // 人工解绑过的单：本层除了原来那台，还有哪些能干活的车做得了它，正忙的也算。原来的车占着起终点又没法让的，别的车做不了；
        // 正在过来的、要换走的不算，驮着货在等的也不算（它可能正等着这一单，会互相等死）
        List<StrategyVehicle> Others(Row row) => row.Job.Unbound is not int car || row.Held.Vehicles.Contains(car) ? []
            : working.Where(x => x.RmsId != car && x.Pose.Layer == row.Job.Pickup.Layer && Rules.DispatchEligibility.FinalLayer(x) == x.Pose.Layer && !x.Blocks.HasFlag(VehicleBlock.Holding)
                && EdgeFilter(row.Job, x, EnergyEstimator.Of(x, snap, _cfg.Charging)) is null).ToList();
        var (ordered, last) = OrderJobs(snap, vehicles, energy, endpoints);
        if (d.InOutRatio is { } ratio) ordered = InOutTurn.Order(ordered, ratio, snap.InOut, last);
        var skipped = new List<SkippedJob>();
        var rows = new List<Row>();
        var scannedIds = new List<string>();
        bool scanTruncated = false;
        int trialsUsed = 0, cursor = 0;

        // 取下一批有车可试的单（粗筛过的行下标）。派不了的单（起终点被占、该层已满、前置没满足等）只记原因、不占名额，
        // 免得排在前面的一串派不了的单把后面的全堵住
        List<int> Admit(int want)
        {
            var added = new List<int>();
            while (added.Count < want && cursor < ordered.Count)
            {
                if (trialsUsed >= budget.MaxTrialsPerRound) { scanTruncated = true; break; }
                var job = ordered[cursor++];
                scannedIds.Add(job.JobId);
                if (!job.PreconditionsMet) { skipped.Add(new SkippedJob(job.JobId, SkipReason.PreconditionNotMet)); continue; }
                // 准入不刷新 OrderTimeUtc；被跳过的作业保持原位置下一轮按原键参与
                // ---------- ② 边级过滤 + 时间下界排序（粗筛）----------
                var row = new Row { Job = job, Held = endpoints.Of(job.Pickup, job.Dropoff) };
                rows.Add(row);
                var reasons = new List<SkipReason>();
                var others = Others(row);
                row.OthersBusy = others.Any(x => !IsCandidate(x));
                // 原来的车就空在本层：不因为先不用它，就从别的层叫车
                bool atHome = others.Count > 0 && vehicles.Any(x => x.RmsId == job.Unbound && x.Pose.Layer == job.Pickup.Layer);
                for (int ci = 0; ci < vehicles.Count; ci++)
                {
                    var v = vehicles[ci];
                    var why = EdgeFilter(job, v, energy[v.RmsId]);
                    if (why is not null) { reasons.Add(why.Value); continue; }
                    if (atHome && v.Pose.Layer != job.Pickup.Layer || Stays(row, v, able)) { reasons.Add(SkipReason.LayerChangeHeld); continue; }
                    if (capacity.FullLayer(v.RmsId, LayersOf(job)) is int full) { reasons.Add(SkipReason.LayerFull); row.FullText = capacity.Text(full); continue; }
                    // 起终点被别的车占住：除占位车自己外谁去都不可行，不进试算（占位车自己能接就由它接）
                    if (row.Held.Quarantined || row.Held.Vehicles.Any(r => r != v.RmsId)) { reasons.Add(SkipReason.EndpointOccupied); continue; }
                    var lb = planner.JobLowerBoundTicks(Request(snap, job, v));
                    if (lb is null) { reasons.Add(SkipReason.Infeasible); Stuck(row, v, []); continue; }   // 拓扑确定不可达
                    if (others.Count > 0 && v.RmsId == job.Unbound) row.Spare = (ci, lb.Value); else row.Ranked.Add((ci, lb.Value));
                }
                if (row.Ranked.Count == 0) UseSpare(row);
                if (row.Ranked.Count == 0) { row.FilterReason = MostSpecific(reasons); continue; }
                // 平局 RmsId（列下标即 RmsId 升序）
                row.Ranked.Sort((a, b) => a.Lb != b.Lb ? a.Lb.CompareTo(b.Lb) : a.Col.CompareTo(b.Col));
                added.Add(rows.Count - 1);
            }
            return added;
        }

        // 记下走不通是谁挡的。别的层的车过不来，本层有能干活的车时不算：那张单只是在等本层的车
        void Stuck(Row row, StrategyVehicle v, IReadOnlyList<int>? by)
        {
            int layer = row.Job.Pickup.Layer;
            if (by is not null && (v.Pose.Layer == layer || !able.ContainsKey(layer))) (row.InWay ??= []).AddRange(by);
        }

        // 本层别的车都空着、却都做不了：用人工解绑前的车
        static bool UseSpare(Row row)
        {
            if (row.OthersBusy || row.Spare is not { } spare) return false;
            row.Ranked.Insert(row.Tried, spare);
            row.Spare = null;
            return true;
        }

        // ---------- ② 两段时空试算（预算：试算次数 / 单次节点 / 轮内展开总量）----------
        long expansionsUsed = 0;
        var edges = new List<MatchEdge>();

        void RunTrials(List<Trial> plan)
        {
            if (plan.Count == 0) return;
            // 确定性配额：先按行键/车号划定每次试算的节点上限再启动，结果与并行度无关
            long remainingExp = budget.MaxPlanningExpansions - expansionsUsed;
            int quota = (int)Math.Min(budget.SearchNodeLimit, Math.Max(0, remainingExp / plan.Count));
            var results = new JobTrialResult[plan.Count];
            var po = new ParallelOptions { MaxDegreeOfParallelism = d.Parallelism };
            Parallel.For(0, plan.Count, po, i => results[i] = planner.PlanJob(Request(snap, rows[plan[i].Row].Job, vehicles[plan[i].Col]), new SearchLimit(quota)));
            for (int i = 0; i < plan.Count; i++)
            {
                var t = plan[i];
                var res = results[i];
                if (res.Status != TrialStatus.Infeasible) trialsUsed++;   // 走不通的不占名额：坏车后面的单再多，也要看到别的单、别的层（用户 2026-12-31 定）；总计算量由 MaxPlanningExpansions 管
                expansionsUsed += res.NodesUsed;
                var row = rows[t.Row];
                switch (res.Status)
                {
                    case TrialStatus.Unknown: row.AnyUnknown = true; continue;   // Unknown 不入图，也不得用估算冒充
                    case TrialStatus.Infeasible: row.AnyInfeasible = true; Stuck(row, vehicles[t.Col], res.InWay); continue;
                }
                var v = vehicles[t.Col];
                // 电量硬项：Eavail ≥ k×(Ejob + E终点到桩 + E排队上界) + E保底；否则不连边
                if (!EnergyOk(snap, planner, v, energy[v.RmsId], res)) { row.AnyEnergyFail = true; continue; }
                // 代价 = 从现在到做完要几拍
                edges.Add(new MatchEdge(t.Row, t.Col, (long)res.CompletionTick - snap.NowTick));
            }
        }

        // ---------- ③ 第一级：增广选行 ----------
        // 选行按行序贪心：车都配上以后，后面的单不可能再入选，也不影响前面的结果，所以不用看完所有单
        var ops = new OperationCounter(budget.MaxMatchingOperations);
        var sel = new RowSelectionResult(Array.Empty<int>(), new Dictionary<int, int>(), true, null);
        var colOrder = Enumerable.Range(0, vehicles.Count).ToList();   // 列已按 RmsId 升序
        bool expandedK = false;
        IReadOnlyDictionary<int, int> level2;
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
                var spare = added.Where(ri => trialsUsed < budget.MaxTrialsPerRound && !edges.Any(e => e.Row == ri) && UseSpare(rows[ri])).Select(ri => new Trial(ri, rows[ri].Ranked[rows[ri].Tried++].Col)).ToList();
                RunTrials(spare);
                sel = RowSelector.Select(rows.Count, vehicles.Count, edges, ops);
            }

            // 扩 K（KMax>K 才启用，默认关闭）：从失败行的交替可达行集合 H 补试，增边后从首行重跑第一级；最多一次扩展轮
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
                ? new Dictionary<int, int>()
                : MinCostAssigner.Solve(sel.SelectedRows, colOrder, edges, sel.Matching, ops);
            // 超员时每次至少去掉一条边，去掉后空出来的车接着往后看单，所以循环必定结束
            if (!TrimOverfull(level2)) break;
            sel = RowSelector.Select(rows.Count, vehicles.Count, edges, ops);
        }

        // 这一轮进某层的车超过剩余名额，或者几台车一起走把一层走空、一起去同一层：按作业键序留下合规的，其余的边去掉；有去掉的返回 true
        bool TrimOverfull(IReadOnlyDictionary<int, int> assignment)
        {
            var cap = new LayerCapacity(snap, _cfg.Layer);
            var kept = new HashSet<(int Row, int Col)>();
            var held = new HashSet<(int Row, int Col)>();   // 先不换层的：后面又有车换进换出，按最后的车数可能又不算了，这一对也要去掉，不然下次还选它，一直循环
            var over = new HashSet<int>();
            var staff = new Dictionary<int, int>(able);
            foreach (var (r, c) in assignment.OrderBy(x => x.Key))
            {
                var layers = LayersOf(rows[r].Job);
                if (cap.FullLayer(vehicles[c].RmsId, layers) is int full) { over.Add(full); rows[r].FullText = cap.Text(full); continue; }
                if (Stays(rows[r], vehicles[c], staff)) { held.Add((r, c)); continue; }
                cap.Enter(vehicles[c].RmsId, layers);
                kept.Add((r, c));
                if (vehicles[c].Pose.Layer == rows[r].Job.Dropoff.Layer) continue;
                staff[vehicles[c].Pose.Layer] = staff.GetValueOrDefault(vehicles[c].Pose.Layer) - 1;
                staff[rows[r].Job.Dropoff.Layer] = staff.GetValueOrDefault(rows[r].Job.Dropoff.Layer) + 1;
            }
            if (kept.Count == assignment.Count) return false;
            edges.RemoveAll(e => held.Contains((e.Row, e.Col)) || !kept.Contains((e.Row, e.Col)) && Stays(rows[e.Row], vehicles[e.Col], staff));
            edges.RemoveAll(e => !kept.Contains((e.Row, e.Col)) && LayersOf(rows[e.Row].Job).Any(l => over.Contains(l) && vehicles[e.Col].Pose.Layer != l));
            return true;
        }

        // ---------- ⑤ 输出 ----------
        var assignments = new List<Assignment>();
        foreach (var (ri, ci) in level2)
        {
            var job = rows[ri].Job;
            var v = vehicles[ci];
            assignments.Add(new Assignment(job.JobId, job.Segment, v.RmsId, new AssignmentBasis(snap.BuildId, snap.ConfigVersion, v.Generation, job.Version), job.Priority, job.OrderTimeUtc));
        }
        // 提交/让行/牺牲车统一用（优先级降序、OrderTimeUtc 升序、RmsId 升序）
        assignments = assignments.OrderByDescending(a => a.Priority).ThenBy(a => a.OrderTimeUtc).ThenBy(a => a.RmsId).ToList();

        var assignedRows = level2.Keys.ToHashSet();
        bool anyIncompleteRow = false;
        var rowsWithEdge = edges.Select(e => e.Row).ToHashSet();
        for (int ri = 0; ri < rows.Count; ri++)
        {
            if (assignedRows.Contains(ri)) continue;
            var row = rows[ri];
            bool hasEdge = rowsWithEdge.Contains(ri);
            if (row.AnyUnknown || row.AnyUntriedBudget || row.Untried > 0) anyIncompleteRow = true;
            skipped.Add(SkipOf(row, hasEdge, sel.StoppedAtRow is int stop && ri >= stop));
        }

        bool isComplete = !scanTruncated && !anyIncompleteRow && sel.SelectionComplete;
        var scope = new MatchingScope(scannedIds, vehicles.Select(v => v.RmsId).ToList());
        return new AssignmentResult(assignments, skipped, isComplete, scope, trialsUsed, expansionsUsed, NotReached: ordered.Count - cursor);
    }

    /// <summary>这一行没派出去的原因和说明；stopped = 配对运算超预算，停在它前面</summary>
    private static SkippedJob SkipOf(Row row, bool hasEdge, bool stopped)
    {
        SkipReason reason =
            row.Spare is not null ? SkipReason.Unbound
            : row.FilterReason is SkipReason fr ? fr
            : hasEdge ? (stopped ? SkipReason.MatchingBudgetExhausted : SkipReason.NotSelected)
            : row.FullText is not null ? SkipReason.LayerFull
            : row.AnyUntriedBudget ? SkipReason.TrialBudgetExhausted
            : row.AnyUnknown ? SkipReason.TrialUnknown
            : row.AnyEnergyFail ? SkipReason.EnergyInsufficient
            : row.KeepText is not null && !row.AnyInfeasible ? SkipReason.LayerChangeHeld   // 试算都走得通，只是同一轮前面的单先叫走了保留层别的车
            : SkipReason.Infeasible;
        var detail = new[] { row.Held.Text, reason == SkipReason.LayerFull ? row.FullText : null, reason == SkipReason.LayerChangeHeld ? row.KeepText : null, row.Untried > 0 ? $"K 外未查 {row.Untried} 车" : null }.Where(x => x is not null).ToList();
        return new SkippedJob(row.Job.JobId, reason, detail.Count == 0 ? null : string.Join("；", detail), row.Held.Text is null ? null : row.Held.Vehicles, hasEdge ? null : row.InWay?.Distinct().ToList());
    }

    #region 过滤 / 试算

    /// <summary>候选车硬过滤：场地 Running 已在入口判；车 Idle、无路线/排队/续程/取消/下发未知；无活动认领。</summary>
    // 候选口径唯一映射（与快照 Blocks / 置脏签名同源）
    private static bool IsCandidate(StrategyVehicle v) => Rules.DispatchEligibility.IsCandidate(v);

    private static int[] LayersOf(StrategyJob job) =>
        job.Pickup.Layer == job.Dropoff.Layer ? new[] { job.Pickup.Layer } : new[] { job.Pickup.Layer, job.Dropoff.Layer };

    /// <summary>
    /// 新作业的排队顺序：优先级降序 → 通道里有车在忙的往后放 → 缺车的层各一单 → 下单时间升序 → JobId；Last = 往后放的单。
    /// 缺车已满防抖时间、又没有空车能做的层，拿一单排到最前面叫一台车过去，不然别的层一直忙，车一空就接本层的单，永远轮不到它；从哪一层叫见 Stays。
    /// 一层有几台能接单的车，就有几单算"本层能做"，起点通道里已有车在忙的最后才算：后到的车只能停在口上等。
    /// 通道在忙、本层又没有多余的车的，等别的单都派完再派，不让车闲着
    /// </summary>
    private (List<StrategyJob> Jobs, IReadOnlySet<string> Last) OrderJobs(StrategySnapshot snap, List<StrategyVehicle> vehicles, IReadOnlyDictionary<int, EnergyEstimator.Available> energy, EndpointOccupancy endpoints)
    {
        var ordered = snap.Jobs
            .Where(j => j.Status == JobStatus.New && j.Segment == 1)   // 段2续派不是新作业，不重新指派
            .OrderByDescending(j => j.Priority).ThenBy(j => j.OrderTimeUtc).ThenBy(j => j.JobId, StringComparer.Ordinal)
            .ToList();
        var free = vehicles.GroupBy(v => v.Pose.Layer).ToDictionary(g => g.Key, g => g.ToList());
        var busy = snap.Lanes.Where(l => l.Busy).Select(l => l.LaneId).ToHashSet();
        var calling = (snap.ShortLayers ?? new HashSet<int>()).ToHashSet();   // 缺车、还没拿出一单来叫车的层
        var called = new HashSet<string>(StringComparer.Ordinal);   // 拿出来叫车的单，排最前
        var last = new HashSet<string>(StringComparer.Ordinal);
        bool Can(StrategyJob j, StrategyVehicle v) => EdgeFilter(j, v, energy[v.RmsId]) is null && endpoints.Of(j.Pickup, j.Dropoff) is { Quarantined: false } held && held.Vehicles.All(r => r == v.RmsId);
        bool Take(StrategyJob j)
        {
            var own = j.PreconditionsMet && free.TryGetValue(j.Pickup.Layer, out var here) ? here.FirstOrDefault(v => Can(j, v)) : null;
            if (own is not null)
            {
                calling.Remove(j.Pickup.Layer);   // 本层有空车，不用叫
                return free[j.Pickup.Layer].Remove(own);
            }
            if (j.PreconditionsMet && endpoints.Of(j.Pickup, j.Dropoff) is { Quarantined: false, Vehicles.Count: 0 } && calling.Remove(j.Pickup.Layer)) called.Add(j.JobId);
            return false;
        }
        var later = new List<StrategyJob>();
        foreach (var j in ordered)
        {
            if (j.PickupLane is int lane && busy.Contains(lane)) later.Add(j);
            else if (Take(j) && j.PickupLane is int entered) busy.Add(entered);   // 这一轮前面已有一单要进去
        }
        foreach (var j in later) if (!Take(j)) last.Add(j.JobId);
        return (ordered.OrderByDescending(j => j.Priority).ThenBy(j => last.Contains(j.JobId)).ThenByDescending(j => called.Contains(j.JobId)).ToList(), last);   // 稳定排序，其余保持下单先后
    }

    private SkipReason? EdgeFilter(StrategyJob job, StrategyVehicle v, EnergyEstimator.Available e)
    {
        if (job.Barred?.Contains(v.RmsId) == true) return SkipReason.Jammed;
        var cap = v.Capability;
        if (cap.ReachableLayers is not null && (!cap.ReachableLayers.Contains(job.Pickup.Layer) || !cap.ReachableLayers.Contains(job.Dropoff.Layer)))
            return SkipReason.CapabilityMismatch;
        // AllowChangeLayer=false 是展开硬过滤；跨层偏好绝不降级成硬过滤，但开关本身是硬的
        if (!_cfg.Layer.AllowChangeLayer && (v.Pose.Layer != job.Pickup.Layer || job.Pickup.Layer != job.Dropoff.Layer))
            return SkipReason.LayerChangeForbidden;
        if (_cfg.Charging.Enabled && e.Wh is null) return SkipReason.EnergyUnknown;   // 遥测未知生产默认不派新单
        if (_cfg.Charging.Enabled && e.SocPercent < _cfg.Charging.ChargeThreshold) return SkipReason.EnergyInsufficient;   // 低电量线以下不派新任务，等充电
        return null;
    }

    private static SkipReason MostSpecific(List<SkipReason> reasons)
    {
        // 多车各自原因不同时，取"最接近可行"的原因，便于业务判断留池等待
        foreach (var r in new[] { SkipReason.EndpointOccupied, SkipReason.LayerFull, SkipReason.LayerChangeHeld, SkipReason.EnergyUnknown, SkipReason.EnergyInsufficient, SkipReason.Jammed, SkipReason.Infeasible,
                     SkipReason.LayerChangeForbidden, SkipReason.CapabilityMismatch })
            if (reasons.Contains(r)) return r;
        return SkipReason.NoCandidateVehicle;
    }

    internal static JobTrialRequest Request(StrategySnapshot snap, StrategyJob job, StrategyVehicle v)
    {
        // 真实上下文：段1 用车当前 Height/Load；段2 用取货后的上下文（Load=Loaded）
        var before = v.Context with { Axis = v.Pose.Axis, FromStandstill = true, TimingMultiplier = v.TimingMultiplier };
        var after = before with { Load = LoadState.Loaded };
        return new JobTrialRequest(v.RmsId, v.Pose, snap.NowTick, job.Pickup, job.Dropoff, before, after);
    }

    /// <summary>电量硬项：全部 Wh；到桩能耗用静态最短 × 拥堵系数作估算上界（需现场标定）。</summary>
    private bool EnergyOk(StrategySnapshot snap, ITrialPlanner planner, StrategyVehicle v, EnergyEstimator.Available e, JobTrialResult res)
    {
        var c = _cfg.Charging;
        if (!c.Enabled) return true;
        if (e.Wh is null) return false;
        var toCharger = ChargerReach.MinEnergyToCharger(snap, planner, v, res.EndPose, c);
        // 充电位全停用或都到不了：电量到工作电量的车照常派（用户 2026-12-22 定）
        if (toCharger is null && !(e.SocPercent >= c.WorkSoc)) return false;
        double need = c.SafetyFactor * (res.EnergyWh + (toCharger ?? 0)) + c.ReserveWh;
        return e.Wh.Value >= need;
    }

    #endregion

    private static AssignmentResult Reject(string reason) => new([], [], false, new MatchingScope([], []), 0, 0, reason);
}

/// <summary>一个能去的桩；NeedWh = 预计到桩耗能，要排队的加上排队耗能上界；车已经停在这个桩上为 0</summary>
public sealed record ChargerOption(ChargerView Charger, double NeedWh);

/// <summary>到桩能耗估算（派车电量硬项与充电策略共用同一安全口径）。</summary>
public static class ChargerReach
{
    /// <summary>从 from 到任一正常可达桩的最小 (静态能耗×拥堵系数 + 排队能耗上界)；无可达桩返回 null。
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

    /// <summary>正常可用桩：健康，且空闲或排队未超上界（有界排队）。
    /// 桩上停着一台没有充电意图的车（充完电 / 被派到桩格后空闲）时，它不会自己离开，排队永远轮不到——视为不可用；
    /// 停着的正是本车（forRms）时可原地充电，照常可用</summary>
    public static IEnumerable<ChargerView> Usable(StrategySnapshot snap, ChargingConfig c, int? forRms = null) =>
        snap.Chargers.Where(ch => ch.Healthy && (!ch.ParkedBlocked || ch.OccupiedByRmsId == forRms)
                                  && (ch.OccupiedByRmsId is null || ch.OccupiedByRmsId == forRms || ch.QueueLength < c.MaxQueueLength))
            .OrderBy(ch => ch.Code, StringComparer.Ordinal);

    /// <summary>
    /// 现在不能跨层去充的原因，null = 能；自动充电、人工去充电共用。保留层最后 1 台车留在本层充；电量低于低电量线、本层又没有能去的桩时还是让它走，
    /// 不然会没电停在那（选桩本来就先选本层的）。left = 这一轮已经安排离开本层的车
    /// </summary>
    public static string? NoCross(StrategySnapshot snap, StrategyVehicle v, double soc, StrategyConfig cfg, IEnumerable<int>? left = null)
    {
        var c = cfg.Charging;
        int at = v.Pose.Layer;
        return !cfg.Layer.AllowChangeLayer ? "提升机没有启用，不能换层"
            : !c.CrossLayerCharge ? "跨层充电没有打开"
            : soc >= c.EffectiveSameLayerOnlySoc ? $"电量 {soc:F0}%，低于 {c.EffectiveSameLayerOnlySoc:F0}% 才跨层去充"
            : cfg.Layer.Reserved(at) && soc >= c.ChargeThreshold && !DispatchEligibility.Staffed(snap, at, c, new HashSet<int>(left ?? []) { v.RmsId })
                ? $"第 {at} 层是保留层，它是这一层最后 1 台车，电量低于 {c.ChargeThreshold:F0}% 才跨层去充"
            : null;
    }

    /// <summary>一辆车能去的桩，按优先顺序排好（自动充电、人工去充电共用）；cross = 可以跨层，见 NoCross</summary>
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
            else if (r.Status == TrialStatus.Ok) options.Add(new ChargerOption(ch, r.EnergyWh * c.ChargerReachCongestionFactor + QueueWh(ch, c)));
        }
        // 选位顺序：本车所在桩 → 当前层 → 空闲 → 排队最少；平局按预计到桩耗能、Code
        return options
            .OrderBy(o => o.Charger.OccupiedByRmsId == v.RmsId ? 0 : 1)
            .ThenBy(o => o.Charger.Layer == v.Pose.Layer ? 0 : 1)
            .ThenBy(o => o.Charger.OccupiedByRmsId is null ? 0 : 1)
            .ThenBy(o => o.Charger.QueueLength)
            .ThenBy(o => o.NeedWh)
            .ThenBy(o => o.Charger.Code, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Options 一个都没有时是为什么：桩都停用（或本层没有、又不能换层）→ 桩上都有车 → 空桩所在的层车满了 → 开不过去</summary>
    public static string WhyNone(StrategySnapshot snap, StrategyVehicle v, ChargingConfig c, LayerCapacity capacity, bool cross)
    {
        bool Near(ChargerView ch) => cross || ch.Layer == v.Pose.Layer;
        var free = Usable(snap, c, v.RmsId).Where(Near).ToList();
        return free.Count == 0 ? snap.Chargers.Any(ch => ch.Healthy && Near(ch)) ? TaskWait.ChargeFull : TaskWait.ChargeNone
            : free.All(ch => capacity.FullLayer(v.RmsId, ch.Layer) is not null) ? TaskWait.ChargeLayerFull : TaskWait.ChargeNoPath;
    }

    public static double QueueWh(ChargerView ch, ChargingConfig c) =>
        ch.OccupiedByRmsId is null && ch.QueueLength == 0 ? 0 : c.EffectivePower.WaitW * c.MaxQueueWaitSec / 3600.0;
}
