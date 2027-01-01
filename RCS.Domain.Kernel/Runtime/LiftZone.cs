using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 提升机口 = 层间线 + 轿厢。车进了提升机口（已放行进去的也算），就不换路、不取消、不叫它让，等堵它的车走完（用户 2026-12-22 定）。
/// 里面的车都不让，几台互相等着就永远解不开，所以事先不让它们凑成圈：在里面的车接新目标之前、任何车占提升机之前，先用 Ring 查一遍。
/// 只在循环线程上调用
/// </summary>
internal sealed class LiftZone(SiteMap map, SpotMap spots, ResourceCatalog catalog, ResourceLedger ledger, Dictionary<int, VehicleRuntime> vehicles)
{
    private readonly HashSet<int> _cabins = map.LiftCells();

    public bool InCabin(int cell) => _cabins.Contains(cell);

    /// <summary>车进了提升机口、有要去的地方：有路线的看已放行还没走完的格，没有路线的看脚下。停着没事的车不算，可以叫它开出来</summary>
    public bool Inside(VehicleRuntime v) => (v.Route is not null || RequestTracker.WaitingGoal(v) is not null) && Under(v).Any(c => _cabins.Contains(c) || spots.IsLiftLine(c));

    /// <summary>
    /// 取消要不要等车开出来再执行。没有路线、停在层间线上的车还没动身，直接取消；停在轿厢里的不行，取消了它就不出来了。
    /// 人工取消、车还停在口外等提升机上别的换层组、没叫过梯的，也直接取消（用户 2026-12-26 定）
    /// </summary>
    public bool CancelWaits(VehicleRuntime v) => Inside(v) && (v.Route is { } r ? r.RouteId != v.LiftNotCalledId : InCabin(v.LastConfirmed.CellIdx));

    /// <summary>路线往下走还要进这台提升机</summary>
    public bool WillRide(VehicleRuntime v, Resource lift) =>
        v.Route is { } r && r.Poses.Skip(Math.Max(0, v.ConfirmedStep) + 1).Any(p => catalog.FacilitiesAt(p.CellIdx).Any(f => f.Resource == lift));

    /// <summary>
    /// u 只能排在 v 后面：它走到第 step 步之前，要先占上 v 正占着的提升机（要乘提升机的路线，第 1 步就要占上才能动）；
    /// 或者它要从 v 脚下这个提升机口出来，v 不走开它过不来；或者 v 已经在轿厢里、要从它想进的口出来，它得等 v 出来；
    /// 或者它走到第 step 步之前要进的层间线上正是 v，v 离开了它才能进
    /// </summary>
    public bool Behind(VehicleRuntime u, int step, VehicleRuntime v) =>
        u.Route is { } r && r.Needs.Any(n => n.Step <= step && n.Step > u.GrantedStep && n.Resource.Kind == ResourceKind.Lift && ledger.Holds(v.RmsId, n.Resource.Normalize()))
        || ComesOutBehind(u, v)
        || step > u.GrantedStep && GoesInBehind(u, step, v);

    /// <summary>
    /// v 还在外面、想进 cell 这个提升机口，有没有车已经在轿厢里、要从这个口出来（用户 2026-12-23 定）：有就先不进，返回那台车。
    /// 进去占住了口，轿厢里的车就出不来，提升机也一直被它占着。已经在口里的不受限制：先办完先走
    /// </summary>
    public int? ComingOut(VehicleRuntime v, int cell) =>
        Entering(v, cell) is int cabin ? vehicles.Values.FirstOrDefault(u => u != v && ComingFrom(u, cabin))?.RmsId : null;

    /// <summary>
    /// 一条层间线只能有一台车（用户 2026-12-26 定，取货、放货、换层都算）：v 还在外面、想进 cell 这条层间线，线上已经有别的车就先不进，返回那台车。
    /// 停着的、已放行进去还没走完的都算；已经在这条线或它的轿厢里的不受限制
    /// </summary>
    public int? OnLine(VehicleRuntime v, int cell) =>
        Entering(v, cell) is int cabin ? vehicles.Values.FirstOrDefault(u => u != v && On(u, cabin))?.RmsId : null;

    /// <summary>v 从外面进 cell 这条层间线：返回它连着的轿厢格。不是层间线、已经在这条线或它的轿厢里的返回 null</summary>
    private int? Entering(VehicleRuntime v, int cell) =>
        _cabins.Contains(cell) || spots.LiftOfLine(cell) is not int cabin || Under(v).Any(c => spots.LiftOfLine(c) == cabin) ? null : cabin;

    /// <summary>u 在 cabin 外面的层间线上</summary>
    private bool On(VehicleRuntime u, int cabin) => Under(u).Any(c => Line(c, cabin));
    /// <summary>u 在轿厢里，要从 cabin 这个口出来</summary>
    private bool ComingFrom(VehicleRuntime u, int cabin) => u.Route is { } r && InCabin(r.Poses[Math.Max(0, u.GrantedStep)].CellIdx) && ComesOut(u, cabin);
    private bool Line(int cell, int cabin) => cell != cabin && spots.LiftOfLine(cell) == cabin;   // 轿厢格自己也记在层间线里

    /// <summary>
    /// 要从 v 脚下这个提升机口出来的车，和后面要从外面开进 v 这条层间线的车。v 不走开它们到不了，v 算路时不用让它们的计划：
    /// 让了就是互相等，两台都在层间线里时谁也不许动，解不开
    /// </summary>
    public HashSet<int> OutBehind(VehicleRuntime v) =>
        vehicles.Values.Where(u => u != v && (ComesOutBehind(u, v) || GoesInBehind(u, int.MaxValue, v))).Select(u => u.RmsId).ToHashSet();

    /// <summary>u 的路线后面要从外面进一个提升机口，得等 v 先出来：v 在轿厢里、要从这个口出来；或者 v 就在这条层间线上，而且 u 走到第 step 步之前就要进</summary>
    private bool GoesInBehind(VehicleRuntime u, int step, VehicleRuntime v) =>
        u.Route is { } r && Enumerable.Range(Math.Max(0, u.GrantedStep) + 1, r.LastStep - Math.Max(0, u.GrantedStep))
            .Any(s => Entering(u, r.Poses[s].CellIdx) is int cabin && (ComingFrom(v, cabin) || s <= step && On(v, cabin)));

    private bool ComesOutBehind(VehicleRuntime u, VehicleRuntime v) => spots.LiftOfLine(v.LastConfirmed.CellIdx) is int cabin && ComesOut(u, cabin);

    /// <summary>u 的路线后面要从 cabin 这一层的轿厢格开出来，走进外面的层间线</summary>
    private bool ComesOut(VehicleRuntime u, int cabin)
    {
        if (u.Route is not { } r) return false;
        int s = Math.Max(0, u.GrantedStep) + 1;
        while (s <= r.LastStep && !Line(r.Poses[s].CellIdx, cabin)) s++;
        if (s > r.LastStep) return false;
        while (s >= 0 && Line(r.Poses[s].CellIdx, cabin)) s--;
        return s >= 0 && r.Poses[s].CellIdx == cabin;
    }

    /// <summary>脚下和已放行还没走完的格</summary>
    internal static IEnumerable<int> Under(VehicleRuntime v)
    {
        IEnumerable<int> cells = v.Route is { } r ? Between(r, v.ConfirmedStep, v.GrantedStep) : [v.LastConfirmed.CellIdx];
        return v.Residual is { } old ? cells.Concat(Between(old.Route, old.Confirmed, old.Granted)) : cells;
    }
    private static IEnumerable<int> Between(Route r, int from, int to) => r.Poses.Skip(Math.Max(0, from)).Take(to - Math.Max(0, from) + 1).Select(p => p.CellIdx);

    /// <summary>
    /// v 去 goal（为空 = 照现在的路线或目标），或者再占上 lift 这台提升机，会不会和别的车互相等死：它要用的层间线、提升机被一台车占着，
    /// 那台车（或它等的车）又要用 v 占着的。会就返回 v 直接等的那台车，不会返回 null
    /// </summary>
    public int? Ring(VehicleRuntime v, int? goal = null, Resource? lift = null)
    {
        var mine = Holds(v);
        if (lift is { } l) mine.Add((true, l.Id));
        if (mine.Count == 0) return null;
        var seen = new HashSet<int> { v.RmsId };
        var mustPass = Needs(v, goal);
        mustPass.ExceptWith(mine);
        return InWay(mustPass).FirstOrDefault(Back)?.RmsId;

        IEnumerable<VehicleRuntime> InWay(HashSet<(bool, int)> needs) => needs.Count == 0 ? [] : vehicles.Values.Where(u => !seen.Contains(u.RmsId) && Holds(u).Overlaps(needs)).ToList();
        bool Back(VehicleRuntime u)
        {
            if (!seen.Add(u.RmsId)) return false;
            var needs = Needs(u, null);
            needs.ExceptWith(Holds(u));
            return needs.Overlaps(mine) || InWay(needs).Any(Back);
        }
    }

    /// <summary>
    /// v 换成 route 会不会和别的车互相等死：v 还占着提升机、新路线接着乘它，要去的那一层口里却有车在等这台提升机。
    /// 占着的提升机不用再申请，占之前那次检查管不到，所以提交路线时查。会就返回那台车
    /// </summary>
    public int? Ring(VehicleRuntime v, Route route)
    {
        var needs = new HashSet<(bool Lift, int Id)>();
        foreach (var p in route.Poses) Pass(needs, p.CellIdx);
        var held = Holds(v).Where(x => x.Lift && needs.Contains(x)).ToHashSet();
        if (held.Count == 0) return null;
        return vehicles.Values.FirstOrDefault(u => u != v && Holds(u).Any(x => !x.Lift && needs.Contains(x)) && Needs(u, null).Overlaps(held))?.RmsId;
    }

    // 占着、要用的都用（是不是提升机，编号）表示：提升机按设施编号，层间线按它连着的那一层轿厢格
    private HashSet<(bool Lift, int Id)> Holds(VehicleRuntime v) =>
        [.. ledger.OwnedBy(v.RmsId).Where(l => l.Resource.Kind == ResourceKind.Lift).Select(l => (true, l.Resource.Id)), .. Under(v).Select(spots.LiftOfLine).OfType<int>().Select(c => (false, c))];

    private HashSet<(bool Lift, int Id)> Needs(VehicleRuntime v, int? goal)
    {
        var set = new HashSet<(bool Lift, int Id)>();
        // 问的是新目标：已经在口里的车要先把现在这条路线走完，路线上的口照样要过
        if ((goal is null || Inside(v)) && v.Route is { } r) foreach (var p in r.Poses.Skip(Math.Max(0, v.ConfirmedStep))) Pass(set, p.CellIdx);
        if ((goal ?? RequestTracker.WaitingGoal(v)) is not int to) return set;
        Pass(set, to);
        // 还没有路线、要去别的层：人在哪台提升机的口上，就按乘这台算
        int at = v.Route is { } now ? now.Poses[v.GrantedStep].CellIdx : v.LastConfirmed.CellIdx;
        if ((goal is not null || v.Route is null) && map.LayerOf(to) != map.LayerOf(at) && (InCabin(at) ? at : spots.LiftOfLine(at)) is int cabin)
            foreach (var f in catalog.FacilitiesAt(cabin).Where(f => f.Resource.Kind == ResourceKind.Lift))
            {
                set.Add((true, f.Resource.Id));
                foreach (int c in catalog.CellsOf(f.Resource).Where(c => map.LayerOf(c) == map.LayerOf(to))) set.Add((false, c));
            }
        return set;
    }

    private void Pass(HashSet<(bool Lift, int Id)> set, int cell)
    {
        if (spots.LiftOfLine(cell) is int line) set.Add((false, line));
        foreach (var f in _cabins.Contains(cell) ? catalog.FacilitiesAt(cell) : []) if (f.Resource.Kind == ResourceKind.Lift) set.Add((true, f.Resource.Id));
    }
}
