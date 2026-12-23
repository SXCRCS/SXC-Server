using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/PlanningView.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// yzc: 规划视图（方案 §7.3 投影规则，T5）：回答"某格在 [from, to) 内对本车是否空闲"。规划与提交复查（编排层 #4）共用这一个口径。
/// yzc: 投影来源取并集（13-编排层 §10.3.1 六类来源），有限来源不缩永久区间：
/// yzc:   ① 他车活跃 Route 中尚未越过的软预约：[From, To + Delay + 跟车间隔)，From 不因晚点移动、结束只扩不缩；已许可未走完的步至少从当前拍起占；
/// yzc:   ② 执行占用（编排层 #23）：他车已确认步所在格与车尾格从当前拍起占到"已确认步原窗口结束 + 顺延"（预计失效时至少到下一拍），
/// yzc:      车尾格的原窗口早已越过、不在软预约里，以前会漏投影；
/// yzc:   ③ 永久 [当前拍, Forever)：冻结 / 收尾中 / 已请求取消的车、没有活跃 Route 或 Route 没有软预约（重启后）的车的全部占用、
/// yzc:      附加冻结格、没有窗口的残余段、人工隔离格、调用方给的额外障碍；
/// yzc:   ④ 不允许出现"不看时间"的封格（对照评审 D7）。
/// yzc: 编排层 #24 脚下格禁令：只跳过本车自己的软窗，不跳他车软窗；起点格同样按他车投影判（规划器出发时检查当前格守得住）。
/// yzc: 编排层 #25 牺牲车：excludeSoftOf 中车辆的软预约（环内失真的计划）不投影，其真实占用由调用方以额外障碍永久投影。
/// yzc: 【章节9.2】牺牲车可见性按 v0.7E §9.2：环内他车软预约在规划与提交时一律不参与冲突（含脚下格，原 #25 脚下格照常投影的例外取消）；
/// yzc: 牺牲车自己的起点按 §7.3 起点豁免——脚下格从当前拍到首次离开为止，不与任何他车软预约投影冲突（只看永久占用与执行占用），
/// yzc: 见 IsFreeFromStart / NextBlockStartFromStart。非牺牲车规划（excludeSoftOf 为空）口径不变。
/// yzc: 【章节13-编排层】不可变快照：构造时（在单写者循环线程上）把他车软预约一次投影成只读区间表，之后不再引用车辆字典与预约表，
/// yzc: 可以交给线程池并行算路；循环线程之后改状态不影响已构造的视图（基于旧视图的结果由提交校验 PlanBasis + 当前投影复查兜住）。
/// </summary>
internal sealed class PlanningView {
    private readonly int _now;
    private readonly int? _footCell;
    // yzc: 【章节9.2】是否对脚下格启用起点豁免（只在牺牲车规划时）
    private readonly bool _startExempt;
    // yzc: 构造时一次算好"从现在起永久占用"的格与执行占用的结束拍，搜索循环里只查表，不重复算占用
    private readonly HashSet<int> _forever = new();
    private readonly Dictionary<int, int> _execUntil = new();
    // yzc: 【章节13-编排层】他车软预约的投影区间 [From, End)（规则①：顺延 + 跟车间隔、已许可未走完从现在起占），按格索引，构造后只读
    private readonly Dictionary<int, List<(int From, int End)>> _soft = new();

    /// <summary>软单向：逆向的一步（从格、到格）→ 多算几秒；没有启用为 null</summary>
    public IReadOnlyDictionary<(int From, int To), double>? Against { get; init; }

    /// <summary>别的车正要走的格</summary>
    public bool IsShared(int cell) => _soft.ContainsKey(cell);
    /// <summary>经过一个这样的格多算几秒；0 = 不分散</summary>
    public double SpreadSeconds { get; init; }

    public PlanningView(IReadOnlyDictionary<int, VehicleRuntime> vehicles, ReservationTable table, ResourceLedger ledger,
                        KernelConfig cfg, int layer, int now, int selfRmsId, IEnumerable<int>? extraBlocked,
                        IReadOnlySet<int>? excludeSoftOf = null, int? footCell = null) {
        _now = now; _footCell = footCell;
        AddGuards(vehicles, table, ledger.Lanes, selfRmsId);
        _startExempt = excludeSoftOf is { Count: > 0 } && footCell != null;   // yzc: 【章节9.2】牺牲车（环内其他车被排除）才启用起点豁免
        foreach (var c in ledger.QuarantinedCells()) _forever.Add(c);
        // yzc: 【章节8.1-Shk-资源类型】已停用设施的成员格当永久障碍；本车已压着的格除外（停用只禁止新进入，里面的车要能出来）
        var stopped = ledger.StoppedFacilityCells().ToList();
        if (stopped.Count > 0) {
            var mine = vehicles.TryGetValue(selfRmsId, out var self) ? self.OccupiedCells() : new HashSet<int>();
            foreach (var c in stopped) if (!mine.Contains(c)) _forever.Add(c);
        }
        if (extraBlocked != null) foreach (var c in extraBlocked) _forever.Add(c);
        // yzc: 【章节8.2-Shk-两层占用】§7.3 资源窗口：他车持有的多格设施（提升机多口 / 桩 + 门口），成员格从现在起占到"持有车按计划走出成员格的拍 + 顺延"；
        // yzc: 持有车冻结 / 收尾 / 取消中 / 无活跃路线 / 路线没有窗口，或计划终点就在成员格上 → 永久。单格设施的格投影已等价，不另投（§8.1）
        foreach (var (lease, cells) in ledger.HeldMultiCellFacilities()) {
            if (lease.OwnerRmsId == selfRmsId) continue;
            if (!vehicles.TryGetValue(lease.OwnerRmsId, out var h) || h.HoldsIndefinitely || h.Route is not { } hr || !table.HasRoute(hr.RouteId)) {
                foreach (var c in cells) _forever.Add(c);
                continue;
            }
            int last = -1;
            for (int s = Math.Max(0, h.ConfirmedStep); s <= hr.LastStep; s++) if (cells.Contains(hr.Poses[s].CellIdx)) last = s;
            if (last == hr.LastStep) { foreach (var c in cells) _forever.Add(c); continue; }
            int until = last < 0 ? now + 1 : Math.Max(Tick.AddSaturating(hr.Reservations[last].ToTick, h.DelayTicks + cfg.MinFollowGapTicks), now + 1);
            foreach (var c in cells) AddExec(c, until);
        }
        foreach (var v in vehicles.Values) {
            if (v.RmsId == selfRmsId) continue;
            // yzc: 规则③：占用无法按计划预计释放的车（冻结 / 收尾中 / 已请求取消），或没有活跃 Route / Route 没有软预约（重启后），从现在起一直算占用
            if (v.HoldsIndefinitely || v.Route == null || !table.HasRoute(v.Route.RouteId)) { foreach (var c in v.OccupiedCells()) _forever.Add(c); continue; }
            foreach (var c in v.ExtraCells) _forever.Add(c);
            // yzc: 残余段同理：重启后旧 Route 的窗口已不在预约表里，残余格只能按永久占用投影
            if (v.Residual is { } res && !table.HasRoute(res.Route.RouteId))
                for (int s = res.Confirmed; s <= res.Granted; s++) _forever.Add(res.Route.Poses[s].CellIdx);
            // yzc: 编排层 #23 规则②：执行占用——已确认步所在格 + 车尾格，从当前拍起占到已确认步原窗口结束（含顺延、跟车间隔，至少到下一拍）
            var r = v.Route;
            int c0 = Math.Clamp(v.ConfirmedStep, 0, r.LastStep);
            int end = Math.Max(Tick.AddSaturating(r.Reservations[c0].ToTick, v.DelayTicks + cfg.MinFollowGapTicks), now + 1);
            AddExec(r.Poses[c0].CellIdx, end);
            foreach (var c in v.TailCells) AddExec(c, end);
        }
        // yzc: 【章节13-编排层】软预约一次投影成只读区间表（原来每次 IsFree 都回查活的预约表与车辆字典，不能离开循环线程）
        foreach (var r in table.All()) {   // shk：多层：全局格号跨层唯一，投影全部层的软预约（单层图等同原 OnLayer）【迁移方案§2.3.10】
            if (!TryProject(vehicles, cfg, now, selfRmsId, excludeSoftOf, r, out int f, out int e)) continue;
            if (!_soft.TryGetValue(r.CellIdx, out var list)) _soft[r.CellIdx] = list = new List<(int, int)>();
            list.Add((f, e));
        }
    }

    /// <summary>停着不走的车，它在子通道 / 子轨道里的保护格也当永久障碍；本车脚下格除外（已经挨着时要能开走）</summary>
    private void AddGuards(IReadOnlyDictionary<int, VehicleRuntime> vehicles, ReservationTable table, LaneIndex lanes, int selfRmsId) {
        foreach (var v in vehicles.Values)
            if (v.RmsId != selfRmsId && (v.HoldsIndefinitely || v.Route == null || !table.HasRoute(v.Route.RouteId)))
                foreach (int c in v.OccupiedCells().SelectMany(lanes.GuardOf))
                    if (c != _footCell) _forever.Add(c);
    }

    private void AddExec(int cell, int end) {
        if (!_execUntil.TryGetValue(cell, out int old) || end > old) _execUntil[cell] = end;
    }

    /// <summary>
    /// yzc: [from, to) 是否空闲；不空闲时 blockedUntil 给出冲突来源的最晚结束拍（Forever 表示永久挡住），
    /// yzc: 规划器据此直接跳到可能空闲的时刻，而不是逐拍试。
    /// </summary>
    public bool IsFree(int cellIdx, int from, int to, out int blockedUntil) => IsFreeCore(cellIdx, from, to, includeSoft: true, out blockedUntil);

    /// <summary>
    /// yzc: 【章节9.2】起点豁免版 IsFree：规划器在"还没离开起点格"时用它判起点格。牺牲车的脚下格不看他车软预约投影
    /// yzc: （车已经在那里，别人的计划不可能成真；执行期由判据①保证没人进来），只看永久占用与执行占用；其余情况与 IsFree 相同
    /// </summary>
    public bool IsFreeFromStart(int cellIdx, int from, int to, out int blockedUntil) =>
        IsFreeCore(cellIdx, from, to, includeSoft: !IsExemptStart(cellIdx), out blockedUntil);

    private bool IsExemptStart(int cellIdx) => _startExempt && cellIdx == _footCell;

    private bool IsFreeCore(int cellIdx, int from, int to, bool includeSoft, out int blockedUntil) {
        blockedUntil = from;
        bool free = true;
        if (_forever.Contains(cellIdx) && Tick.Overlaps(from, to, _now, Tick.Forever)) { blockedUntil = Tick.Forever; return false; }
        if (_execUntil.TryGetValue(cellIdx, out int ex) && Tick.Overlaps(from, to, _now, ex)) { free = false; blockedUntil = Math.Max(blockedUntil, ex); }
        if (includeSoft && _soft.TryGetValue(cellIdx, out var list))
            foreach (var (f, e) in list)
                if (Tick.Overlaps(from, to, f, e)) { free = false; if (e > blockedUntil) blockedUntil = e; }
        return free;
    }

    /// <summary>
    /// yzc: 从 from 起该格下一次被占的起始拍（各投影来源中结束晚于 from 的最早起点，不早于 from）；永远不会再被占返回 Forever。
    /// yzc: 规划器据此找"下一个空闲时段"，把"在当前格多等一会、等下一格的下一段空闲再走"也作为候选（SIPP 多安全区间）。
    /// </summary>
    public int NextBlockStart(int cellIdx, int from) => NextBlockStartCore(cellIdx, from, includeSoft: true);

    /// <summary>yzc: 【章节9.2】起点豁免版 NextBlockStart（口径同 IsFreeFromStart）</summary>
    public int NextBlockStartFromStart(int cellIdx, int from) => NextBlockStartCore(cellIdx, from, includeSoft: !IsExemptStart(cellIdx));

    private int NextBlockStartCore(int cellIdx, int from, bool includeSoft) {
        int start = Tick.Forever;
        if (_forever.Contains(cellIdx)) start = Math.Max(from, _now);
        if (_execUntil.TryGetValue(cellIdx, out int ex) && ex > from) start = Math.Min(start, Math.Max(from, _now));
        if (includeSoft && _soft.TryGetValue(cellIdx, out var list))
            foreach (var (f, e) in list) {
                if (e <= from) continue;
                start = Math.Min(start, Math.Max(f, from));
            }
        return start;
    }

    /// <summary>
    /// yzc: 他车一条有效窗口在规划视图里的投影 [f, e)（规则①：晚点顺延 + 跟车间隔；已许可未走完从现在起占）。
    /// yzc: 本车窗口、失效窗口、环内他车（牺牲车规划时）的软窗返回 false。【章节13-编排层】只在构造时调用（循环线程），故为静态
    /// </summary>
    private static bool TryProject(IReadOnlyDictionary<int, VehicleRuntime> vehicles, KernelConfig cfg, int now, int selfRmsId,
                                   IReadOnlySet<int>? excludeSoft, CellReservation r, out int f, out int e) {
        f = e = 0;
        if (r.RmsId == selfRmsId) return false;
        if (excludeSoft != null && excludeSoft.Contains(r.RmsId)) return false;   // yzc: 【章节9.2】环内他车软预约不参与冲突（含脚下格）
        if (!IsLiveReservation(vehicles, r, out var u, out _, out int g)) return false;
        f = r.FromTick;
        e = Tick.AddSaturating(r.ToTick, u.DelayTicks + cfg.MinFollowGapTicks);   // yzc: 晚点顺延 + 跟车间隔（原窗起点不动，结束只扩不缩）
        if (r.Step <= g) { f = Math.Min(f, now); e = Math.Max(e, now + 1); }      // yzc: 已许可未走完：从现在起就占
        return true;
    }

    /// <summary>
    /// yzc: 预约表里的一条窗口是否仍有效（规划视图、提交复查、判据② 共用的身份口径）：
    /// yzc: 冻结车 / 无 Route 的车按规则③投影，不看表里窗口；窗口须属于该车当前 Route 或残余 Route；已越过的步（Step &lt; 已确认水位）不再占用。
    /// </summary>
    internal static bool IsLiveReservation(IReadOnlyDictionary<int, VehicleRuntime> vehicles, CellReservation r,
                                           out VehicleRuntime u, out int confirmed, out int granted) {
        confirmed = granted = 0;
        if (!vehicles.TryGetValue(r.RmsId, out u!) || u.IsFrozen || u.Route == null) return false;
        if (u.Route.RouteId == r.RouteId) { confirmed = u.ConfirmedStep; granted = u.GrantedStep; }
        else if (u.Residual != null && u.Residual.Route.RouteId == r.RouteId) { confirmed = u.Residual.Confirmed; granted = u.Residual.Granted; }
        else return false;
        return r.Step >= confirmed;
    }
}
