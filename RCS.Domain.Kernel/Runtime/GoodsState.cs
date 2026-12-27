using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;

namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 货位实时有货状态（WCS_CELL.cell_status 内存同步）与载货禁穿判据：
/// 维护 O(1) 组级有货计数（_groupLoadedCount）与按版本号失效的禁穿集缓存（_blockedCache），
/// 消除热路径 PermitService.CheckStep 的 O(N) 全图线性扫描与 MakePlanBasis 重复全图遍历。
/// 纯状态 + 判据（只在单写者循环线程上读写），不回调任何领域服务。
/// </summary>
internal sealed class GoodsState
{
    private readonly SiteMap _map;
    private readonly string?[] _normGroups;
    private readonly Dictionary<string, int> _groupLoadedCount = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int StartCell, string? GoalGroup), List<int>?> _blockedCache = new();
    private int _loadedCount;

    /// <summary>每格是否有货（只读视图，变更一律经 SetInitial / SetCell / Reset 维护 O(1) 组计数）</summary>
    public readonly bool[] Cells;

    /// <summary>有货态版本号：初始化 / 实时变化时加一，Reset 清零</summary>
    public long Version { get; private set; }

    public GoodsState(SiteMap map)
    {
        _map = map;
        int n = map.Cells.Count;
        Cells = new bool[n];
        _normGroups = new string?[n];
        for (int i = 0; i < n; i++)
            if (map.Cells[i].Type == CellType.Cell && !string.IsNullOrWhiteSpace(map.Cells[i].GroupCode))
                _normGroups[i] = map.Cells[i].GroupCode!.Trim();
    }

    private string? GroupOf(int? cell) => cell is int c && c >= 0 && c < _normGroups.Length ? _normGroups[c] : null;

    private static bool IsSameGroup(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>有货的格（不可变副本，有货态没变就一直是同一个对象）</summary>
    public IReadOnlySet<int> Loaded()
    {
        if (_loaded is null || _loadedVersion != Version)
            (_loaded, _loadedVersion) = (Enumerable.Range(0, Cells.Length).Where(i => Cells[i]).ToHashSet(), Version);
        return _loaded;
    }
    private HashSet<int>? _loaded;
    private long _loadedVersion = -1;

    public bool GetCell(int cellIdx) => cellIdx >= 0 && cellIdx < Cells.Length && Cells[cellIdx];

    public void Reset()
    {
        Clear();
        _loaded = null;
        Version = 0;
    }

    public void SetInitial(IReadOnlyList<int> loadedCells)
    {
        Clear();
        foreach (int c in loadedCells) if (CanSet(c, true)) Set(c, true);
        Version++;
    }

    /// <summary>更新单格有货态，返回是否实际发生变化</summary>
    public bool SetCell(int cellIdx, bool hasGoods)
    {
        if (!CanSet(cellIdx, hasGoods)) return false;
        Set(cellIdx, hasGoods);
        _blockedCache.Clear();
        Version++;
        return true;
    }

    private void Clear()
    {
        Array.Clear(Cells);
        _groupLoadedCount.Clear();
        _blockedCache.Clear();
        _loadedCount = 0;
    }

    /// <summary>是货位，而且有货态真的要变</summary>
    private bool CanSet(int cell, bool hasGoods) =>
        cell >= 0 && cell < Cells.Length && _map.Cells[cell].Type == CellType.Cell && Cells[cell] != hasGoods;

    /// <summary>改一格，同步总数和组计数（组里没货了就去掉这一组）</summary>
    private void Set(int cell, bool hasGoods)
    {
        int d = hasGoods ? 1 : -1;
        Cells[cell] = hasGoods;
        _loadedCount += d;
        if (_normGroups[cell] is not { } grp) return;
        int left = _groupLoadedCount.GetValueOrDefault(grp) + d;
        if (left > 0) _groupLoadedCount[grp] = left; else _groupLoadedCount.Remove(grp);
    }

    /// <summary>
    /// 计算载货车（LoadState.Loaded）因货位有货触发的单格 / group_cell 组级禁穿阻塞集（按版本号缓存结果）。
    /// 非载货车不受货位有货与组级禁穿限制；起/终点所在组允许穿行该组无货格，其它组任一格有货则整组禁穿。
    /// </summary>
    public List<int>? ComputeLoadedGoodsBlocked(int startCell, int? goalCell, LoadState load)
    {
        if (load != LoadState.Loaded || _loadedCount == 0) return null;
        string? goalGroup = GroupOf(goalCell);
        var cacheKey = (startCell, goalGroup);
        if (_blockedCache.TryGetValue(cacheKey, out var cached)) return cached;

        string? startGroup = GroupOf(startCell);
        List<int>? blocked = null;
        int n = _map.Cells.Count;
        for (int c = 0; c < n; c++)
        {
            if (c == startCell || _map.Cells[c].Type != CellType.Cell) continue;
            var grp = _normGroups[c];
            bool block = grp != null
                ? (IsSameGroup(grp, startGroup) || IsSameGroup(grp, goalGroup) ? Cells[c] : _groupLoadedCount.ContainsKey(grp))
                : Cells[c];
            if (block) (blocked ??= new List<int>()).Add(c);
        }

        if (_blockedCache.Count >= 64) _blockedCache.Clear();
        _blockedCache[cacheKey] = blocked;
        return blocked;
    }

    /// <summary>O(1) 判定本车按当前载货 / 空载规则能否进入该格（含实时有货态与 group_cell 组级禁穿）</summary>
    public bool LoadBlocksCell(VehicleRuntime v, int cell)
    {
        var m = _map.Cells[cell];
        if (v.Load == LoadState.Empty) return m.EmptyNoEntry;
        if (v.Load != LoadState.Loaded) return false;
        if (m.LoadedNoEntry) return true;
        if (m.Type != CellType.Cell) return false;
        int startCell = v.Route != null ? v.Route.Poses[0].CellIdx : v.LastConfirmed.CellIdx;
        // 起点格只在车还没走到新路线起点（还在走旧路线剩下的）时不拦；离开以后绕回来，里面放了货照样进不去
        if (cell == v.LastConfirmed.CellIdx || v.Residual != null && cell == startCell) return false;
        if (Cells[cell]) return true;
        if (_normGroups[cell] is not { } grp || !_groupLoadedCount.ContainsKey(grp)) return false;
        int? goalCell = v.Route != null ? v.Route.Poses[v.Route.LastStep].CellIdx : v.Continuation?.GoalCell ?? v.Pending?.GoalCell;
        return !IsSameGroup(grp, GroupOf(startCell)) && !IsSameGroup(grp, GroupOf(goalCell));
    }
}
