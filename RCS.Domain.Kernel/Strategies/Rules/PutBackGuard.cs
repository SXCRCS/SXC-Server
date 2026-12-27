using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>
/// 任务被堵死放回待派后的兜底，免得一直在放回：挡路的车还挡着这台车去取货的路，就不再派给它。单通道要整车离开这条通道才算让开；
/// 双通道让开要走的格和旁边一格就行，但它要从来车进去的这一头出来的，是迎面开过来的，也要整车离开。
/// 同一单连着放回 StopAfter 次还没取到货就停派，等最后挡它的车让开再派，次数清零。
/// 人工解绑的单另外记原来是哪台车，本层有别的车就先不派给它。都只在内存，重启从头记
/// </summary>
public sealed class PutBackGuard
{
    private const int StopAfter = 3;

    /// <summary>
    /// 一次放回。By = 挡路的车（没有车挡为空）；Area = 它们离开这些格才算让开；Dead = 当时自己走不了的车，全部修好、上线后能叫它们让，也放开；
    /// Mouths = 来车要从双通道的哪一头进，见 LaneOrder.Mouths；At = 只在这台车停在这些格里时不能派（提升机口互相堵死的）；Look = 没有车挡时本层的样子
    /// </summary>
    private sealed record Bar(IReadOnlyList<int> By, IReadOnlySet<int> Area, IReadOnlyList<(int Mouth, IReadOnlyList<int> Lane)> Mouths, IReadOnlySet<int> Dead, IReadOnlySet<int>? At, string Look);
    private sealed class Entry
    {
        public readonly SortedDictionary<int, Bar> Cars = new();   // 不再派给哪台车
        public int Times;
        public int Last;                                           // 最近一次是哪台车
    }
    private readonly Dictionary<string, Entry> _jobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _unbound = new(StringComparer.Ordinal);   // 人工解绑的单 → 原来的车

    /// <summary>记一次放回：这台车去取货的路被 by 堵死。way = 它还要走的格</summary>
    public void Add(string jobId, int rms, IReadOnlyList<int> by, SiteSnapshot ks, IReadOnlySet<int> way, LaneOrder lanes)
    {
        var e = Bars(jobId, rms, by, ks, way, lanes.ToClear, lanes.Mouths(way), null);
        e.Times++;
        e.Last = rms;
    }

    /// <summary>这台车停在提升机口，接了这一单会和 by 互相堵死：两台有一台离开就能派，不算放回</summary>
    public void AddRing(string jobId, int rms, int by, SiteSnapshot ks, Func<int, IEnumerable<int>> toClear) =>
        Bars(jobId, rms, [by], ks, [], toClear, [], CarOf(ks, rms)?.LastConfirmed.CellIdx is int c ? toClear(c).Append(c).ToHashSet() : null);

    private Entry Bars(string jobId, int rms, IReadOnlyList<int> by, SiteSnapshot ks, IEnumerable<int> way, Func<int, IEnumerable<int>> toClear, IReadOnlyList<(int Mouth, IReadOnlyList<int> Lane)> mouths, IReadOnlySet<int>? at)
    {
        if (!_jobs.TryGetValue(jobId, out var e)) _jobs[jobId] = e = new Entry { Last = rms };
        var cars = ks.Vehicles.Where(v => by.Contains(v.RmsId)).ToList();
        var standing = cars.SelectMany(CellsOf).ToHashSet();
        e.Cars[rms] = new Bar(by, way.Concat(standing) is var path ? path.Concat(path.SelectMany(toClear)).ToHashSet() : [], mouths, cars.Where(Dead).Select(v => v.RmsId).ToHashSet(), at, by.Count > 0 ? "" : Look(rms, ks));
        return e;
    }

    /// <summary>每拍一次：不再挡路的放开；ended = 单子已经取到货、做完或没了，不用再记</summary>
    public void Refresh(SiteSnapshot ks, Func<string, bool> ended)
    {
        foreach (var (jobId, e) in _jobs.ToList())
        {
            foreach (var (rms, bar) in e.Cars.ToList()) if (!Blocks(bar, rms, ks)) e.Cars.Remove(rms);
            if (ended(jobId) || e.Cars.Count == 0 && e.Times == 0 || e.Times >= StopAfter && !e.Cars.ContainsKey(e.Last)) _jobs.Remove(jobId);
        }
    }

    private static bool Blocks(Bar bar, int rms, SiteSnapshot ks)
    {
        if (bar.At is { } at && CarOf(ks, rms) is { } me && !at.Contains(me.LastConfirmed.CellIdx)) return false;
        if (bar.By.Count == 0) return Look(rms, ks) == bar.Look;
        var cars = ks.Vehicles.Where(v => bar.By.Contains(v.RmsId)).ToList();
        return cars.Any(v => CellsOf(v).Any(bar.Area.Contains) || bar.Mouths.Any(m => CellsOf(v).Any(m.Lane.Contains) && ks.CellsAhead(v).Contains(m.Mouth)))
            && (bar.Dead.Count == 0 || cars.Any(v => bar.Dead.Contains(v.RmsId) && Dead(v)));
    }

    /// <summary>人工解绑：重新派车时先不派给这台车，本层没有别的车能做这一单才用它（用户 2026-12-26 定），怎么选见 StrictOrderDispatchPolicy</summary>
    public void Unbind(string jobId, int rms) => _unbound[jobId] = rms;

    /// <summary>人工解绑前是哪台车；没解绑过为 null</summary>
    public int? UnboundFrom(string jobId) => _unbound.TryGetValue(jobId, out int rms) ? rms : null;

    /// <summary>每拍一次：派出去了、做完、取消、没了的不再记，任务号会再用</summary>
    public void ForgetUnbound(Func<string, bool> gone)
    {
        foreach (var id in _unbound.Keys.Where(gone).ToList()) _unbound.Remove(id);
    }

    /// <summary>这一单不能派给哪些车</summary>
    public IReadOnlySet<int>? Barred(string jobId) => _jobs.TryGetValue(jobId, out var e) && e.Cars.Count > 0 ? e.Cars.Keys.ToHashSet() : null;

    /// <summary>这一单是不是停派了</summary>
    public bool Stopped(string jobId) => _jobs.TryGetValue(jobId, out var e) && e.Times >= StopAfter;

    /// <summary>这一单现在被哪台车堵着；没有记录、或没有车挡为 null</summary>
    public int? BlockedBy(string jobId) =>
        !_jobs.TryGetValue(jobId, out var e) || e.Cars.Count == 0 ? null : (e.Cars.GetValueOrDefault(e.Last) ?? e.Cars.Values.First()).By is { Count: > 0 } by ? by[0] : null;

    /// <summary>所有记录里挡路的车：Key = 哪一单（或哪台车的移动）被堵，Area = 它要离开哪些格才算让开</summary>
    public IEnumerable<(string Key, int RmsId, IReadOnlySet<int> Area)> Blocking() => _jobs.SelectMany(x => x.Value.Cars.Values.SelectMany(b => b.By.Select(r => (x.Key, r, b.Area))));

    private static VehicleView? CarOf(SiteSnapshot ks, int rms) => ks.Vehicles.FirstOrDefault(v => v.RmsId == rms);
    private static IEnumerable<int> CellsOf(VehicleView v) => v.OccupiedCells.Append(v.LastConfirmed.CellIdx);
    private static bool Dead(VehicleView v) => v.State is not (VehicleState.Idle or VehicleState.Working) || v.ManualRequired;

    // 没有车挡（格被封、一直算不出路）：看这一层别的车在哪、是不是故障离线，和封着的格
    private static string Look(int rms, SiteSnapshot ks)
    {
        int? layer = CarOf(ks, rms)?.LastConfirmed.Layer;
        return string.Join(",", ks.Vehicles.Where(v => v.RmsId != rms && v.LastConfirmed.Layer == layer).Select(v => $"{v.RmsId}@{v.LastConfirmed.CellIdx}{(Dead(v) ? v.State : "")}")) + "|"
            + string.Join(",", ks.Leases.Where(l => l.Status == LeaseStatus.Quarantined).Select(l => l.Resource));
    }
}
