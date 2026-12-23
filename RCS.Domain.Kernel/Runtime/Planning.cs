// shk：迁自 kernel-demo Scheduling.Kernel/Planning.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
using System.Diagnostics;
using System.Runtime.CompilerServices;

// yzc: 编排层 #26/#27/#29 验收：PlannerP1Tests 要直接调用规划器、构造规划视图做穷举对照，因此把内部类型开放给验收程序集（只影响可见性，不影响行为）
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
[assembly: InternalsVisibleTo("Scheduling.AcceptanceTests")]

namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// yzc: 距离启发（方案 §7.4A，T8）：以终点为源的反向 BFS 跳数，LRU 淘汰。
/// yzc: 取代 v0.6 的 Floyd 全源 DistanceMatrix（25000 格时约 5 GB，不可行，对照评审 P5）。
/// yzc: 编排层 #29：缓存键扩成 (BuildId, 层号, 车型 ModelId, 终点)，不同车型 / 不同地图版本不串用。
/// yzc: 两种图：
/// yzc:   ① 车型松弛图（规划器用）：边 u→v 存在 ⇔ 对某个轴 × 某个高度 × 某个载货 × 起步与否，车型 Expand(u) 给出 v。
/// yzc:      真实搜索里的任何一步都是"某个具体轴 / 上下文下的 Expand 结果"，必然是松弛图的一条边 → 松弛图覆盖全部真实可达边，
/// yzc:      所以 BFS 跳数 ≤ 真实路径的格变化次数，不会高估；松弛图里不可达 ⇒ 车型在任何状态下都不可达（可证 NoPath）。
/// yzc:   ② 纯网格图（只排除墙，ModelId 记为空串）：保留给避让评分（退让距离 / 离冲突格距离），语义与旧版一致。
/// yzc: 跨层：本 demo 单层，搜索不换层；多层时跨层边只能取最小换层耗时作下界（见 PathPlanner.MinCellTicks 的说明）。
/// </summary>
internal sealed class DistanceCache {
    public const int Unreachable = int.MaxValue / 4;
    // yzc: 编排层 #29：纯网格图的缓存键车型标识（避让评分用，与任何真实 ModelId 都不会相同）
    private const string GridModelKey = "";
    private readonly int _capacity;
    private readonly Dictionary<(long, int, string, int), (int[] Dist, LinkedListNode<(long, int, string, int)> Node)> _cache = new();
    private readonly LinkedList<(long, int, string, int)> _lru = new();
    // yzc: 编排层 #29：前驱表（反向邻接）按 (BuildId, 层号, ModelId) 只建一次，之后每个终点只做一次 O(边数) 的 BFS
    private readonly Dictionary<(long, int, string), int[][]> _preds = new();
    // yzc: 【章节13-编排层】算路在线程池并行执行（不进单写者队列），距离缓存会被循环线程与多个规划线程同时读写；
    // yzc: 它不是内核状态，只是纯函数结果的缓存，用一把内部锁保护即可（内核状态本身仍只有循环线程写、不加锁）
    private readonly object _sync = new();

    public DistanceCache(int capacity) { _capacity = Math.Max(8, capacity); }

    /// <summary>yzc: 纯网格跳数（只排除墙），避让评分用；键 (BuildId, map.Layer, "", 终点)</summary>
    public int[] Get(SiteMap map, int goalCell) =>
        GetCore((map.BuildId, map.Layer, GridModelKey, goalCell), () => Bfs(map, goalCell, Preds(map, map.Layer, null)));

    /// <summary>yzc: 编排层 #29：车型松弛图跳数（规划器启发与 NoPath 判定用）；键 (BuildId, 层号, ModelId, 终点)</summary>
    /// <summary>yzc: 载货补全：load 非空时按固定载货建松弛图（键里带载货档）。载货禁入格只对载货车删边，载货取并集会等于空车图：
    /// yzc: 载货车到不了的终点被判“可达”，搜索跑空后常被误分类为 BlockedByFrozen（一直排队到期限）而不是 NoPath。load 为空 = 对载货取并集（进展记账用）</summary>
    public int[] Get(SiteMap map, int layer, IVehicleAdapter model, int goalCell, LoadState? load = null) {
        string mk = load is LoadState l ? $"{model.ModelId}|L{(int)l}" : model.ModelId;
        return GetCore((map.BuildId, layer, mk, goalCell), () => Bfs(map, goalCell, Preds(map, layer, model, load)));
    }

    /// <summary>
    /// shk：查缓存 → 未命中时在锁外做 BFS → 再加锁入缓存。原来 BFS 在全局锁内做，冷启动时一台车的规划会把循环线程与其它规划线程全部挡住；
    /// shk：现在锁只保护字典与 LRU 的读写。两个线程同时未命中同一键会各算一次（结果相同，纯函数），后到的直接用先入缓存的那份【迁移方案§5-C-12】
    /// </summary>
    private int[] GetCore((long, int, string, int) key, Func<int[]> build) {
        lock (_sync) {   // yzc: 【章节13-编排层】并行算路共享缓存：O(1) 节点摘插 LRU，消除锁内线性扫描
            if (_cache.TryGetValue(key, out var hit)) {
                if (hit.Node != _lru.First) { _lru.Remove(hit.Node); _lru.AddFirst(hit.Node); }
                return hit.Dist;
            }
        }
        var d = build();   // shk：锁外计算（内部 Preds 用自己的锁）【迁移方案§5-C-12】
        lock (_sync) {
            if (_cache.TryGetValue(key, out var raced)) {
                if (raced.Node != _lru.First) { _lru.Remove(raced.Node); _lru.AddFirst(raced.Node); }
                return raced.Dist;
            }
            var node = _lru.AddFirst(key);
            _cache[key] = (d, node);
            if (_cache.Count > _capacity && _lru.Last is { } tail) {
                _lru.RemoveLast();
                _cache.Remove(tail.Value);
            }
            return d;
        }
    }

    // shk：前驱表专用锁（与距离缓存锁分开，BFS 期间不占缓存锁）；前驱表按 (BuildId, 层, 车型) 只建一次，在锁内建，避免重复建大表【迁移方案§5-C-12】
    private readonly object _predsSync = new();

    /// <summary>yzc: 编排层 #29：前驱表。model 为 null 时是纯网格（四邻、排除墙）；否则是车型松弛图（对所有轴 / 高度 / 载货 / 起步状态取 Expand 的并集）</summary>
    private int[][] Preds(SiteMap map, int layer, IVehicleAdapter? model, LoadState? fixedLoad = null) {
        lock (_predsSync) return PredsLocked(map, layer, model, fixedLoad);   // shk：查 / 建前驱表整体互斥【迁移方案§5-C-12】
    }

    private int[][] PredsLocked(SiteMap map, int layer, IVehicleAdapter? model, LoadState? fixedLoad) {
        // yzc: 载货补全：固定载货档的松弛图单独建表（键带载货档），否则对载货取并集
        var key = (map.BuildId, layer, model == null ? GridModelKey : fixedLoad is LoadState fl ? $"{model.ModelId}|L{(int)fl}" : model.ModelId);
        if (_preds.TryGetValue(key, out var p)) return p;
        if (_preds.Count >= 16) _preds.Clear();   // yzc: 车型 × 地图版本数量很少，超过就整体清掉，避免旧地图版本常驻
        int n = map.Cells.Count, w = map.Width;
        var lists = new List<int>[n];
        for (int i = 0; i < n; i++) lists[i] = new List<int>(4);
        int[] dx = { 1, -1, 0, 0 }, dy = { 0, 0, 1, -1 };
        EdgeMask[] dir = { EdgeMask.R, EdgeMask.L, EdgeMask.D, EdgeMask.U };
        for (int c = 0; c < n; c++) {
            if (map.Cells[c].Type == CellType.Wall) continue;
            if (model == null) {
                // shk：纯网格跳数只在同一层内（避让评分用，不经提升机）：按本层坐标与 AllowedOut 有向出边算邻居【迁移方案§2.3.10】
                int lc = map.LocalOf(c), lb = c - lc, x = lc % w, y = lc / w;
                var allowed = map.Cells[c].AllowedOut;
                for (int k = 0; k < 4; k++) {
                    if ((allowed & dir[k]) == 0) continue;
                    int nx = x + dx[k], ny = y + dy[k];
                    if (nx < 0 || ny < 0 || nx >= w || ny >= map.Height) continue;
                    int nb = lb + ny * w + nx;
                    if (map.Cells[nb].Type != CellType.Wall) lists[nb].Add(c);
                }
                continue;
            }
            // yzc: 车型松弛图：轴 × 高度 × 载货 × 是否静止起步 的全部组合取并集，保证覆盖任何一次搜索（固定 Height/Load）里会出现的边
            var seen = new HashSet<int>();
            foreach (TravelAxis axis in Enum.GetValues<TravelAxis>())
            foreach (HeightState h in Enum.GetValues<HeightState>())
            foreach (LoadState l in fixedLoad is LoadState only ? new[] { only } : Enum.GetValues<LoadState>())   // yzc: 固定载货档时只取该档
            foreach (bool standstill in new[] { true, false }) {
                // shk：多层：起点位姿的层按全局格号求；不再丢弃跨层邻居（换层边经提升机进入松弛图）【迁移方案§2.3.10】
                foreach (var opt in model.Expand(map, new Pose(map.LayerOf(c), c, axis), new MotionContext(axis, h, l, standstill))) {
                    if (opt.Action.Kind == MoveKind.Wait) continue;
                    int nb = opt.Next.CellIdx;
                    if (nb == c || nb < 0 || nb >= n || !seen.Add(nb)) continue;
                    lists[nb].Add(c);
                }
            }
        }
        p = lists.Select(l => l.ToArray()).ToArray();
        _preds[key] = p;
        return p;
    }

    private static int[] Bfs(SiteMap map, int goal, int[][] preds) {
        var dist = new int[map.Cells.Count];
        Array.Fill(dist, Unreachable);
        dist[goal] = 0;
        var q = new Queue<int>(); q.Enqueue(goal);
        while (q.Count > 0) {
            int c = q.Dequeue();
            foreach (int pc in preds[c]) {
                if (dist[pc] <= dist[c] + 1) continue;
                dist[pc] = dist[c] + 1; q.Enqueue(pc);
            }
        }
        return dist;
    }

    public void Clear() {   // yzc: 【章节13-编排层】与并行算路互斥
        lock (_sync) { _cache.Clear(); _lru.Clear(); }
        lock (_predsSync) _preds.Clear();   // shk：前驱表改用独立锁后分开清【迁移方案§5-C-12】
    }
}

/// <summary>
/// yzc: 时空 A*（SIPP-lite，方案 §7.4）。v0.7 口径：时间窗左闭右开、含 Footprint；耗时全部来自适配器 GetDuration；
/// yzc: 等待不作为独立 Route 步（在某格等待 = 延后从该格出发）；规划时域、节点上限、距离启发来自配置与缓存。
///
/// yzc: 编排层（13-编排层 §4.14）本次改造：
/// yzc: #27 动作—节点—窗口时序一致：
/// yzc:   搜索状态 = (格, 轴, 是否停稳, 该格所在空闲区间, 行驶方向)。到达下一格生成两种子节点：
/// yzc:   · 不停（Rolling）：耗时按 StopAtEnd=false 量化；之后只能立即同向直行，不能等待 / 换向 / 折返 / 作终点；
/// yzc:   · 停稳（Stopped）：耗时按 StopAtEnd=true 量化（减速只算这一次）；之后可等待、换向、起步（FromStandstill=true，含加速）、作终点。
/// yzc:   每个动作的量化拍数在搜索里就是最终值，Build 只按"搜索里的拍数 + 分配到各停稳点的等待"顺推一遍，不事后改 StopAtEnd、不补 finalDecel。
/// yzc: #26 等待候选完备：用"递延等待"标签代替逐拍 Wait 枚举（见 WaitSeg 与 Gen 的说明），可证与逐拍 Wait 的时间展开图等价。
/// yzc: #28 一次搜索固定使用输入的 Height/Load；MoveOption.Needs 按步写入 Route.Needs。
/// yzc: #29 启发 = 松弛图跳数 × 最小量化单格拍数，与"终点最早可驻留拍"的时间下界取大。
/// yzc: #32 失败分类：NoPath 只在可证不可达时给出；截断（节点上限 / 时域）→ SearchLimitExceeded；占用挡住 → BlockedByFrozen。
///
/// yzc: 代价口径（§4.14）：Δ = TickMs/1000；n(a) = ceil(τ(a)/Δ)，至少 1 拍；移动代价 n×Δ；等待代价 q×Δ×w(cell)，w ≥ 1，只在停稳时累计；
/// yzc: TotalDuration = Σn×Δ + Σq×Δ；TotalCost = TotalDuration + Σq×Δ×(w−1)。
/// </summary>
internal sealed class PathPlanner {
    /// <summary>
    /// yzc: 编排层 #26 递延等待段：路径历史上某个停稳点 Point 还可以"补"等待 Amount 拍，单价 Rate（= 该格稀缺度 w）。
    /// yzc: 标签的递延段按单价升序排列，表示"本标签可以晚到 δ 拍，代价为按单价从低到高取满 δ 拍"——
    /// yzc: 即在历史上最便宜、且容量允许的停稳格多等，而不是开到前面（可能稀缺度更高 / 禁停 / 窄口）再等。
    /// </summary>
    private struct WaitSeg { public double Rate; public int Amount; public Node Point; }

    private sealed class Node {
        public int Cell; public TravelAxis Axis; public bool Stopped; public int T; public double G; public int Moves;
        public int IvEnd;            // yzc: #26 本格窗口所在空闲区间的结束拍（NextBlockStart(格, 窗口起点)），Forever = 之后一直空闲
        public int PrevCell = -1;    // yzc: #27 Rolling 状态的来向（只能同向直行），停稳状态不区分来向
        public WaitSeg[] Slack = Array.Empty<WaitSeg>();
        public int SlackTotal;       // yzc: 递延段总拍数 = 本标签最多还能晚到多少拍
        public Node? Parent; public MoveAction? ActionIn; public int ActionTicks; public IReadOnlyList<Resource>? NeedsIn;
        public List<(Node Point, int Ticks)>? Consumed;   // yzc: 生成本节点时从递延段取用的等待（分配到哪个停稳点、几拍）
        public bool Dead;            // yzc: 被后来的标签支配，出队时跳过
        public bool MustRide;        // 从本层开进提升机格：下一步只能乘梯换层，不能穿过去
        public bool AtStart;         // yzc: 【章节9.2】还没离开过起点格（根节点及其原地动作子节点）；起点豁免只对这一段生效（§7.3 "到首次离开该格为止"）
    }

    /// <summary>yzc: 编排层 #27/#29：统一量化函数 n = ceil(τ/Δ)，至少 1 拍；搜索、启发、验收都用它，保证同一口径</summary>
    internal static int Quantize(TimeSpan ts, double tickMs) => Math.Max(1, (int)Math.Ceiling(ts.TotalMilliseconds / tickMs - 1e-9));

    /// <summary>
    /// yzc: 编排层 #29：每格最小量化耗时（启发的单格下界）。按任务要求以两个轴的 Rolling 直行探针为主，
    /// yzc: 另把 Turn90 / 静止起步 / 停稳到达的探针也并入取最小——只会让下界更小，因而更安全（适配器若有"转向反而更快"也不会高估）。
    /// yzc: 量化函数单调不减，所以 min(量化) = 量化(min)，与搜索里任何真实动作的 n(a) 相比都不大。
    /// yzc: 可采纳性：真实路径每次换格至少一个动作、每个动作 n(a) ≥ minCellTicks；跳数 ≥ 松弛图 BFS 跳数；等待代价 ≥ 0；
    /// yzc: 故 h = 跳数 × minCellTicks × Δ ≤ 真实剩余最优代价。多层时，换层边只能计最小换层耗时（本 demo 单层，无此项）。
    /// </summary>
    internal static int MinCellTicks(IVehicleAdapter model, double tickMs, double multiplier, HeightState height, LoadState load) {
        int best = int.MaxValue;
        foreach (TravelAxis axis in Enum.GetValues<TravelAxis>()) {
            var other = axis == TravelAxis.Main ? TravelAxis.Cross : TravelAxis.Main;
            foreach (bool standstill in new[] { false, true })
            foreach (bool stop in new[] { false, true }) {
                var ctx = new MotionContext(axis, height, load, standstill, multiplier);
                best = Math.Min(best, Quantize(model.GetDuration(new MoveAction(MoveKind.MoveStraight, axis, axis, StopAtEnd: stop), ctx), tickMs));
                best = Math.Min(best, Quantize(model.GetDuration(new MoveAction(MoveKind.Turn90, axis, other, StopAtEnd: stop), ctx), tickMs));
            }
        }
        return best;
    }

    /// <summary>
    /// yzc: 编排层 #28：新增 height / load，一次搜索全程用它们构造 MotionContext（不再硬编码 Low/Empty）；层号沿用 start.Layer。
    /// yzc: 起点按停稳处理（根节点 Stopped）。
    /// </summary>
    public Route Plan(SiteMap map, IVehicleAdapter model, double multiplier, Pose start, int startTick,
                      HeightState height, LoadState load,
                      int goalCell, PlanningView view, KernelConfig cfg, DistanceCache distCache, string routeId,
                      TravelAxis? goalAxis = null) {   // yzc: 避让规格 §16.1：可选终点姿态（轴）；null = 任意轴（业务移动），临时退让传候选位姿的轴
        double tickMs = map.TickMs, tickSec = tickMs / 1000.0;
        int goalLayer = map.LayerOf(goalCell);
        int layer = map.Layer;   // shk：多层：距离缓存按整张图（全部层）建，键里的层号固定取地图主层，不再随起点层变【迁移方案§2.3.10】
        int Ticks(TimeSpan ts) => Quantize(ts, tickMs);

        // yzc: #32 可证不可达①：车型松弛图里起点到终点不可达 → NoPath（与占用、时间无关）
        int[] dist = distCache.Get(map, layer, model, goalCell, load);   // yzc: 载货补全：按本次搜索的固定载货建图，载货车不可达的终点直接 NoPath
        if (dist[start.CellIdx] >= DistanceCache.Unreachable) return Fail(routeId, RouteFailReason.NoPath);

        // yzc: #32 终点被永久占用（某个占用窗口一直到 Forever）→ GoalOccupied，与旧版"搜到终点才发现"同义，只是提前判定
        bool goalFreeNow = view.IsFree(goalCell, startTick, Tick.Forever, out int goalBlockedUntil);
        if (!goalFreeNow && goalBlockedUntil == Tick.Forever) return Fail(routeId, RouteFailReason.GoalOccupied);
        // yzc: 终点最早可驻留拍：驶入终点的出发拍必须 ≥ 它（终点窗口 [出发, Forever) 要空闲）
        long goalFreeFrom = goalFreeNow ? startTick : goalBlockedUntil;

        int minCell = MinCellTicks(model, tickMs, multiplier, height, load);
        // yzc: 时域上限留 2 拍余量，避免 A+1 溢出
        int horizon = (int)Math.Min((long)Tick.Forever - 2, (long)Tick.AddSaturating(startTick, cfg.PlanHorizonTicks));
        double W(int cell) => Math.Max(1.0, map.Cells[cell].ScarcityWeight);   // yzc: 稀缺度只乘等待，w ≥ 1

        // yzc: #29 启发 = max(跳数下界, 时间下界)。时间下界：每拍至少花 Δ（移动 Δ/拍，等待 w×Δ/拍且 w ≥ 1），
        // yzc: 而到达终点 ≥ goalFreeFrom + 1（驶入终点至少 1 拍）；两者都一致（每走一条边，下降量 ≤ 该边代价），取大仍一致
        double H(int cell, int t) {
            double hd = (double)dist[cell] * minCell;
            double ht = Math.Max(0, (cell == goalCell ? goalFreeFrom : goalFreeFrom + 1) - t);
            return Math.Max(hd, ht) * tickSec;
        }

        var lifts = map.LiftCells();
        var open = new PriorityQueue<Node, (double F, int Moves)>();
        var labels = new Dictionary<(int, TravelAxis, bool, int, int, bool, bool), List<Node>>();   // yzc: 【章节9.2】键带 AtStart，豁免段与离开后再回来的标签互不支配
        bool limitHit = false, hitHorizon = false, blocked = false;

        var root = new Node {
            Cell = start.CellIdx, Axis = start.Axis, Stopped = true, T = startTick,
            // yzc: 【章节9.2】起点格所在空闲区间按起点豁免口径算（只对死锁牺牲车生效，其余规划与原口径完全相同，见 PlanningView.NextBlockStartFromStart）
            IvEnd = view.NextBlockStartFromStart(start.CellIdx, startTick),
            AtStart = true,
        };
        if (horizon > startTick) root.Slack = new[] { new WaitSeg { Rate = W(start.CellIdx), Amount = horizon - startTick, Point = root } };
        root.SlackTotal = SumAmount(root.Slack);
        labels[Key(root)] = new List<Node> { root };
        open.Enqueue(root, (H(root.Cell, root.T), 0));

        int expanded = 0;
        Node? goal = null;
        while (open.TryDequeue(out var cur, out _)) {
            if (cur.Dead) continue;
            // yzc: #27 终点只能停稳到达，且终点窗口 [驶入出发拍, Forever) 空闲（所在空闲区间一直到 Forever）
            // yzc: 避让规格 §16.1：指定了终点轴时，到达姿态必须是该轴（不丢 Axis；启发仍是不高估的下界，A* 正确性不变）
            if (cur.Cell == goalCell && cur.Stopped && cur.IvEnd == Tick.Forever && (goalAxis == null || cur.Axis == goalAxis)) { goal = cur; break; }
            if (++expanded > cfg.SearchNodeLimit) { limitHit = true; break; }

            var pose = new Pose(map.LayerOf(cur.Cell), cur.Cell, cur.Axis);   // shk：多层：位姿层按全局格号求【迁移方案§2.3.10】
            var ctx = new MotionContext(cur.Axis, height, load, cur.Stopped, multiplier);   // yzc: #28 固定使用本次输入的 Height/Load
            var options = model.Expand(map, pose, ctx);
            // 换层只为去目标层：已在目标层，或这台提升机能直达目标层时，不去别的层（否则本层的路被挡住时会乘梯绕到别的层再回来，占住别层的格和车数名额）
            bool noDetour = pose.Layer == goalLayer || options.Any(o => o.Action.Kind == MoveKind.ChangeLayer && o.Next.Layer == goalLayer);
            foreach (var opt in options) {
                if (opt.Action.Kind == MoveKind.Wait) continue;       // yzc: 等待由本规划器统一处理（递延等待段）
                if (noDetour && opt.Action.Kind == MoveKind.ChangeLayer && opt.Next.Layer != goalLayer) { blocked = true; continue; }
                int next = opt.Next.CellIdx;
                bool inPlace = next == cur.Cell;
                if (cur.MustRide && !inPlace && opt.Action.Kind != MoveKind.ChangeLayer) continue;
                // yzc: #27 Rolling 只能立即同向直行：不换向、不折返、不做原地动作
                if (!cur.Stopped && (inPlace || opt.Action.Kind != MoveKind.MoveStraight || !SameDirection(map, cur.PrevCell, cur.Cell, next))) continue;
                if (dist[next] >= DistanceCache.Unreachable) continue;
                var actRoll = opt.Action with { StopAtEnd = false };
                var actStop = opt.Action with { StopAtEnd = true };
                // yzc: #27 原地动作没有平移，不标 Rolling；前方无路可直行的 Rolling 子节点只会是死状态，不生成
                if (!inPlace && opt.Action.Kind != MoveKind.ChangeLayer && HasStraightAhead(map, cur.Cell, next))   // shk：换层不能"行进中衔接"，只能停稳后再走【迁移方案§2.3.10】
                    Gen(cur, opt, actRoll, Ticks(model.GetDuration(actRoll, ctx)), rolling: true);
                Gen(cur, opt, actStop, Ticks(model.GetDuration(actStop, ctx)), rolling: false);
            }
        }

        if (goal == null) {
            // yzc: #32 失败分类：截断优先（节点上限 / 时域）→ SearchLimitExceeded；其次被占用挡住（永久或暂时）→ BlockedByFrozen（条件会变，内核排队重试）；
            // yzc: 只有既没截断、也没有任何占用参与剪枝时 open 表耗尽，才可证"车型在任何时刻都走不到" → NoPath
            var reason = limitHit || hitHorizon ? RouteFailReason.SearchLimitExceeded
                       : blocked ? RouteFailReason.BlockedByFrozen
                       : RouteFailReason.NoPath;
            return Fail(routeId, reason);
        }
        return Build(routeId, goal, startTick, map, tickSec, W, view);   // shk：多层：逐步按格求层【迁移方案§2.3.10】

        // yzc: ---------- 局部函数 ----------

        // yzc: #26 从标签 cur 沿 opt 生成子节点。出发拍 d = cur.T + D，D ∈ [0, cur.SlackTotal]（D 拍等待按递延段从便宜到贵分配到历史停稳点）。
        // yzc: 可行条件：① 当前格窗口 [驶入, 到达下一格) 不越过当前空闲区间（A ≤ IvEnd）；② A ≤ 时域；③ 下一格 [d, A+1) 空闲。
        // yzc: 对下一格的每个空闲区间只生成"最早可行 D"一个子节点：同一区间内更晚的出发由子节点自己的递延段表达（代价 = 原函数在该点的值，完全一致）。
        // yzc: 完备性论证：任意可行计划（逐拍 Wait 的时间展开图中的一条路径）都可以映射为本搜索里的一串标签——
        // yzc:   每条边的出发拍落在下一格某个空闲区间内，该区间对应的子节点最早可行，且其递延段覆盖该区间内所有更晚的出发（容量受各格区间端点与时域约束，
        // yzc:   约束是"某格之前所有等待点之和 ≤ 该格剩余空闲"，呈嵌套前缀结构，按单价升序贪心分配是最优的——拟阵 / 嵌套容量的贪心最优性），
        // yzc:   所以本搜索的标签函数在每个可达时刻的值都不大于该计划的代价；支配剪枝只删除"在其全部可达时刻都不优于另一标签"的标签。
        // yzc:   因此 A*（启发一致）首次弹出的终点标签就是时间展开图上的最优解，不依赖"只看邻格 / 后继格"的有限前瞻。
        void Gen(Node cur, MoveOption opt, MoveAction act, int n, bool rolling) {
            int next = opt.Next.CellIdx;
            // yzc: 【章节9.2】还没离开起点、且这一步仍在起点格（原地动作）→ 下一格窗口按起点豁免口径判；离开之后再回来按正常规则查
            bool stayStart = cur.AtStart && next == cur.Cell;
            bool Free(int c, int f, int t, out int b) => stayStart ? view.IsFreeFromStart(c, f, t, out b) : view.IsFree(c, f, t, out b);
            int NextBlock(int c, int f) => stayStart ? view.NextBlockStartFromStart(c, f) : view.NextBlockStart(c, f);
            long D = 0;
            while (true) {
                long d = cur.T + D, A = d + n;
                if (A > cur.IvEnd) { blocked = true; break; }             // yzc: 当前格守不到那么久 → 更晚只会更糟（被占用挡住）
                if (A > horizon) { hitHorizon = true; break; }            // yzc: 时域截断
                if (D > cur.SlackTotal) { blocked = true; break; }        // yzc: 递延容量被前面各格的占用区间端点限住
                if (!Free(next, (int)d, (int)A + 1, out int bn)) {
                    blocked = true;
                    if (bn == Tick.Forever) break;                        // yzc: 下一格被永久占用
                    D = Math.Max(D + 1, (long)bn - cur.T);                // yzc: 直接跳到冲突窗口结束再试
                    continue;
                }
                int iv = NextBlock(next, (int)d);
                AddChild(cur, opt, act, n, rolling, (int)D, (int)A, iv, stayStart);
                if (iv == Tick.Forever) break;                            // yzc: 下一格之后一直空闲，没有更晚的空闲区间
                blocked = true;                                           // yzc: 下一格还有后续占用：占用参与了剪枝
                Free(next, iv, iv + 1, out int bu);
                if (bu == Tick.Forever) break;
                D = Math.Max(D + 1, (long)bu - cur.T);                    // yzc: 下一个空闲区间
            }
        }

        void AddChild(Node cur, MoveOption opt, MoveAction act, int n, bool rolling, int D, int A, int iv, bool atStart) {
            int next = opt.Next.CellIdx;
            var slack = Consume(cur.Slack, D, out double waitTicksCost, out var consumed);
            // yzc: 当前格窗口末端 = A；以后任何追加等待（都在当前格及之前）都会把它推后，因此递延总量 ≤ IvEnd − A；同时到达不能超出时域
            long capL = Math.Min(cur.IvEnd == Tick.Forever ? long.MaxValue : (long)cur.IvEnd - A, (long)horizon - A);
            slack = Truncate(slack, (int)Math.Max(0, Math.Min(int.MaxValue, capL)));
            var child = new Node {
                Cell = next, Axis = opt.Next.Axis, Stopped = !rolling, T = A, IvEnd = iv,
                PrevCell = rolling ? cur.Cell : -1,
                G = cur.G + (waitTicksCost + n) * tickSec + Extra(view, cur.Cell, next),
                Moves = cur.Moves + 1,
                Parent = cur, ActionIn = act, ActionTicks = n, NeedsIn = opt.Needs,
                Consumed = consumed,
                MustRide = lifts.Contains(next) && (next == cur.Cell ? cur.MustRide : opt.Action.Kind != MoveKind.ChangeLayer),
                AtStart = atStart,   // yzc: 【章节9.2】原地动作仍在起点豁免段内
            };
            // yzc: 停稳到达的格成为新的递延等待点（单价 w(next)，容量先放到时域，下一条边再按本格区间端点截断）
            if (!rolling && horizon > A)
                slack = Truncate(Insert(slack, new WaitSeg { Rate = W(next), Amount = horizon - A, Point = child }), horizon - A);
            child.Slack = slack;
            child.SlackTotal = SumAmount(slack);

            // yzc: #26 支配剪枝：同一 (格, 轴, 停稳, 空闲区间, 来向) 下，若已有标签在新标签全部可达时刻都不更贵，新标签丢弃；反之删除被支配的旧标签
            var key = Key(child);
            if (!labels.TryGetValue(key, out var list)) labels[key] = list = new List<Node>();
            foreach (var e in list) if (Dominates(e, child, tickSec)) return;
            for (int i = list.Count - 1; i >= 0; i--)
                if (Dominates(child, list[i], tickSec)) { list[i].Dead = true; list.RemoveAt(i); }
            list.Add(child);
            open.Enqueue(child, (child.G + H(next, A), child.Moves));
        }
    }

    private static (int, TravelAxis, bool, int, int, bool, bool) Key(Node n) => (n.Cell, n.Axis, n.Stopped, n.IvEnd, n.Stopped ? -1 : n.PrevCell, n.AtStart, n.MustRide);   // yzc: 【章节9.2】带 AtStart

    /// <summary>yzc: #27 prev→cur 与 cur→next 是否同向（坐标差符号相同）；prev 为 -1 时视为不同向</summary>
    // shk：多层：按本层格号比较方向（跨层的一对格不会同向）【迁移方案§2.3.10】
    private static bool SameDirection(SiteMap map, int prev, int cur, int next) {
        if (prev < 0) return false;
        if (map.LayerOf(prev) != map.LayerOf(cur) || map.LayerOf(cur) != map.LayerOf(next)) return false;
        prev = map.LocalOf(prev); cur = map.LocalOf(cur); next = map.LocalOf(next);
        int w = map.Width;
        return Math.Sign(cur % w - prev % w) == Math.Sign(next % w - cur % w)
            && Math.Sign(cur / w - prev / w) == Math.Sign(next / w - cur / w);
    }

    /// <summary>yzc: #27 沿 cur→next 方向，next 前方还有非墙格（Rolling 到达 next 后才有可能继续直行）</summary>
    // shk：多层：按本层坐标找前方格（不越过本层边界串到相邻层）【迁移方案§2.3.10】
    private static bool HasStraightAhead(SiteMap map, int cur, int next) {
        if (map.LayerOf(cur) != map.LayerOf(next)) return false;
        int baseIdx = next - map.LocalOf(next);
        cur = map.LocalOf(cur); next = map.LocalOf(next);
        int w = map.Width;
        int ax = next % w + Math.Sign(next % w - cur % w), ay = next / w + Math.Sign(next / w - cur / w);
        if (ax < 0 || ay < 0 || ax >= w || ay >= map.Height) return false;
        return map.Cells[baseIdx + ay * w + ax].Type != CellType.Wall;
    }

    // yzc: ---------- #26 递延等待段运算（段按单价升序） ----------

    private static int SumAmount(WaitSeg[] s) { long t = 0; foreach (var x in s) t += x.Amount; return (int)Math.Min(int.MaxValue, t); }

    /// <summary>yzc: 取用 D 拍等待：按单价从低到高取，返回剩余段；cost = Σ 取用拍数 × 单价（单位：拍，外面再乘 Δ）</summary>
    private static WaitSeg[] Consume(WaitSeg[] s, int D, out double cost, out List<(Node, int)>? used) {
        cost = 0; used = null;
        if (D <= 0) return s;
        used = new List<(Node, int)>();
        var rest = new List<WaitSeg>(s.Length);
        int left = D;
        foreach (var x in s) {
            int take = Math.Min(left, x.Amount);
            if (take > 0) { cost += take * x.Rate; used.Add((x.Point, take)); left -= take; }
            if (x.Amount - take > 0) rest.Add(new WaitSeg { Rate = x.Rate, Amount = x.Amount - take, Point = x.Point });
        }
        if (!(left == 0)) throw new PlannerInvariantException("递延等待容量不足");   // yzc: 编排层：规划器自检失败抛异常（不用 Debug.Assert 直接终止进程），由 SiteRuntime.PlanRoute 告警并按规划失败处理
        return rest.ToArray();
    }

    /// <summary>yzc: 递延总量截到 cap：容量约束作用于当前全部等待点之和，最贵的部分永远最后才用，所以从最贵端删</summary>
    private static WaitSeg[] Truncate(WaitSeg[] s, int cap) {
        long acc = 0;
        var keep = new List<WaitSeg>(s.Length);
        foreach (var x in s) {
            if (acc >= cap) break;
            int a = (int)Math.Min(x.Amount, cap - acc);
            keep.Add(new WaitSeg { Rate = x.Rate, Amount = a, Point = x.Point });
            acc += a;
        }
        return keep.Count == s.Length && acc == SumAmountLong(s) ? s : keep.ToArray();
    }

    private static long SumAmountLong(WaitSeg[] s) { long t = 0; foreach (var x in s) t += x.Amount; return t; }

    /// <summary>yzc: 插入新等待点，保持单价升序（同价排在旧点之后：同价时先用早的点，结果代价相同）</summary>
    private static WaitSeg[] Insert(WaitSeg[] s, WaitSeg seg) {
        int pos = 0;
        while (pos < s.Length && s[pos].Rate <= seg.Rate) pos++;
        var r = new WaitSeg[s.Length + 1];
        Array.Copy(s, 0, r, 0, pos);
        r[pos] = seg;
        Array.Copy(s, pos, r, pos + 1, s.Length - pos);
        return r;
    }

    /// <summary>yzc: 标签在时刻 τ（≥ T，≤ T + SlackTotal）的代价：G + Δ × 取用 (τ−T) 拍最便宜递延等待的费用</summary>
    private static double CostAt(Node n, long tau, double tickSec) {
        long left = tau - n.T; double c = 0;
        foreach (var x in n.Slack) {
            if (left <= 0) break;
            long take = Math.Min(left, x.Amount);
            c += take * x.Rate; left -= take;
        }
        return n.G + c * tickSec;
    }

    /// <summary>
    /// yzc: #26 支配：e 不晚于 n 到达、可达区间覆盖 n 的全部可达时刻，且在这些时刻 e 的代价都不高于 n。
    /// yzc: 两个代价函数都是分段线性，差值的极值只出现在断点上，逐断点比较即可。
    /// yzc: 同一键意味着同一格、同一空闲区间：e 在本格多等 / 历史上多等到 n 的时刻是可行的，此后两者面对完全相同的未来。
    /// </summary>
    private static bool Dominates(Node e, Node n, double tickSec) {
        if (e.T > n.T) return false;
        long endN = (long)n.T + n.SlackTotal, endE = (long)e.T + e.SlackTotal;
        if (endE < endN) return false;
        if (!Le(e, n, n.T) || !Le(e, n, endN)) return false;
        long acc = e.T;
        foreach (var x in e.Slack) { acc += x.Amount; if (acc > n.T && acc < endN && !Le(e, n, acc)) return false; }
        acc = n.T;
        foreach (var x in n.Slack) { acc += x.Amount; if (acc < endN && !Le(e, n, acc)) return false; }
        return true;

        bool Le(Node a, Node b, long tau) => CostAt(a, tau, tickSec) <= CostAt(b, tau, tickSec) + 1e-9;
    }

    /// <summary>
    /// yzc: 由搜索结果生成 Route（方案 §7.3 口径）：第 i 步窗口 = [开始驶入第 i 步的出发拍, 到达第 i+1 步)，第 0 步从起拍开始，终点窗口到 Forever。
    /// yzc: 编排层 #27：动作（含 StopAtEnd）、拍数都直接取搜索结果；各停稳点的等待 = 搜索中从递延段取用的拍数之和；
    /// yzc: 到达拍 / 出发拍按"上一步出发 + 本步量化拍数""到达 + 等待"同一条链顺推，TotalDuration / TotalCost 也由这条链算出，不再补 finalDecel。
    /// yzc: #28：MoveOption.Needs 按步写入 Route.Needs。
    /// </summary>
    private static Route Build(string routeId, Node goal, int startTick, SiteMap map, double tickSec, Func<int, double> w, PlanningView view) {
        var path = new List<Node>();
        for (var n = goal; n != null; n = n.Parent) path.Add(n);
        path.Reverse();
        var wait = new Dictionary<Node, int>(ReferenceEqualityComparer.Instance);
        foreach (var n in path)
            if (n.Consumed != null) foreach (var (p, q) in n.Consumed) wait[p] = wait.GetValueOrDefault(p) + q;

        int k = path.Count - 1;
        var arrive = new int[k + 1]; var depart = new int[k + 1];
        double waitPenalty = 0;
        for (int i = 0; i <= k; i++) {
            arrive[i] = i == 0 ? startTick : depart[i - 1] + path[i].ActionTicks;
            int q = wait.GetValueOrDefault(path[i]);
            if (!(q == 0 || path[i].Stopped)) throw new PlannerInvariantException("等待只能发生在停稳点");   // yzc: 编排层：规划器自检失败抛异常（不用 Debug.Assert 直接终止进程），由 SiteRuntime.PlanRoute 告警并按规划失败处理
            depart[i] = arrive[i] + q;
            waitPenalty += q * (w(path[i].Cell) - 1.0);
        }
        if (!(arrive[k] == goal.T)) throw new PlannerInvariantException("顺推的终点到达拍与搜索不一致");   // yzc: 编排层：规划器自检失败抛异常（不用 Debug.Assert 直接终止进程），由 SiteRuntime.PlanRoute 告警并按规划失败处理

        var poses = new List<Pose>(); var actions = new List<MoveAction?>(); var windows = new List<CellWindow>();
        var needs = new List<ResourceNeed>();
        for (int i = 0; i <= k; i++) {
            var n = path[i];
            poses.Add(new Pose(map.LayerOf(n.Cell), n.Cell, n.Axis));   // shk：多层：每步层号按全局格号求【迁移方案§2.3.10】
            int from = i == 0 ? startTick : depart[i - 1];
            int to = i == k ? Tick.Forever : arrive[i + 1];
            windows.Add(new CellWindow(map.LayerOf(n.Cell), n.Cell, from, to));
            actions.Add(i == 0 ? null : n.ActionIn);
            if (n.NeedsIn != null) foreach (var r in n.NeedsIn) needs.Add(new ResourceNeed(i, r));
        }
        // shk：换层（2026-12-18 重构）：路线里有乘提升机，就在第 1 步声明需要这台提升机——路线一开始就占住提升机，执行器随即下发取车（提升机等车）
        for (int i = 1; i <= k && k >= 1; i++) {
            if (actions[i]?.Kind != MoveKind.ChangeLayer || LiftAt(map, poses[i].CellIdx) is not int liftId) continue;
            var res = Resource.Lift(liftId);
            if (!needs.Any(x => x.Step == 1 && x.Resource == res)) needs.Add(new ResourceNeed(1, res));
        }
        double duration = (arrive[k] - startTick) * tickSec;
        double cost = duration + waitPenalty * tickSec + path.Skip(1).Sum(n => Extra(view, n.Parent!.Cell, n.Cell));
        if (!(Math.Abs(cost - goal.G) < 1e-6)) throw new PlannerInvariantException("顺推代价与搜索代价不一致");   // yzc: 编排层：规划器自检失败抛异常（不用 Debug.Assert 直接终止进程），由 SiteRuntime.PlanRoute 告警并按规划失败处理
        return new Route(routeId, poses, actions, windows, needs,
            TotalDuration: duration,
            TotalCost: cost,
            Success: true);
    }

    /// <summary>走这一步多算的秒数，只影响选哪条路，不影响时间：软单向逆着走的；别的车正要走的格，差不多远时就分开走，不全挤在最短那条上</summary>
    private static double Extra(PlanningView view, int from, int to) =>
        (view.Against?.GetValueOrDefault((from, to)) ?? 0) + (from != to && view.IsShared(to) ? view.SpreadSeconds : 0);

    /// <summary>shk：全局格号所属的提升机编号（不属于任何提升机返回 null）</summary>
    private static int? LiftAt(SiteMap map, int cell) {
        foreach (var f in map.Facilities ?? Array.Empty<FacilityResource>()) {
            if (f.Kind != ResourceKind.Lift) continue;
            foreach (var c in f.Cells)
                if (map.HasLayer(c.Layer) && map.GlobalOf(c.Layer, c.CellIdx) == cell) return f.Id;
        }
        return null;
    }

    private static Route Fail(string routeId, RouteFailReason reason) =>
        new(routeId, Array.Empty<Pose>(), Array.Empty<MoveAction?>(), Array.Empty<CellWindow>(), Array.Empty<ResourceNeed>(),
            0, 0, false, reason);
}

/// <summary>yzc: 编排层：规划器内部一致性自检失败（顺推与搜索不一致等）。属于程序缺陷，内核捕获后告警并丢弃本次规划结果</summary>
internal sealed class PlannerInvariantException(string message) : Exception(message);
