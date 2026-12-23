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

    /// <summary>取消要不要等车开出来再执行。没有路线、停在层间线上的车还没动身，直接取消；停在轿厢里的不行，取消了它就不出来了</summary>
    public bool CancelWaits(VehicleRuntime v) => Inside(v) && (v.Route is not null || InCabin(v.LastConfirmed.CellIdx));

    /// <summary>脚下和已放行还没走完的格</summary>
    private static IEnumerable<int> Under(VehicleRuntime v)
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

    // 占着、要用的都用（是不是提升机，编号）表示：提升机按设施编号，层间线按它连着的那一层轿厢格
    private HashSet<(bool Lift, int Id)> Holds(VehicleRuntime v) =>
        [.. ledger.OwnedBy(v.RmsId).Where(l => l.Resource.Kind == ResourceKind.Lift).Select(l => (true, l.Resource.Id)), .. Under(v).Select(spots.LiftOfLine).OfType<int>().Select(c => (false, c))];

    private HashSet<(bool Lift, int Id)> Needs(VehicleRuntime v, int? goal)
    {
        var set = new HashSet<(bool, int)>();
        void Pass(int cell)
        {
            if (spots.LiftOfLine(cell) is int line) set.Add((false, line));
            foreach (var f in _cabins.Contains(cell) ? catalog.FacilitiesAt(cell) : []) if (f.Resource.Kind == ResourceKind.Lift) set.Add((true, f.Resource.Id));
        }
        if (goal is null && v.Route is { } r) foreach (var p in r.Poses.Skip(Math.Max(0, v.ConfirmedStep))) Pass(p.CellIdx);
        if ((goal ?? RequestTracker.WaitingGoal(v)) is not int to) return set;
        Pass(to);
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
}
