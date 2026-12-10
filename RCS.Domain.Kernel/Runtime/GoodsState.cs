namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 货位实时有货状态（WCS_CELL.cell_status 内存同步）与载货禁穿判据（复刻旧版 AStar MakeMappNodeState）：
/// Cells = 每格是否有货（只在循环线程上写），Version = 有货态版本号（规划基准据此判断是否需重算禁穿集）；
/// LoadBlocksCell = 本车按当前载货 / 空载规则能否进入某格（单格有货、group_cell 组级禁穿、空载禁入）；
/// ComputeLoadedGoodsBlocked = 载货车规划时的禁穿格集合。纯状态 + 判据，不回调任何领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 6 步）自 SiteRuntime 主文件抽出，方法体原样搬移（_goodsState → Cells），逻辑不变。
/// </summary>
internal sealed class GoodsState
{
    private readonly SiteMap _map;
    /// <summary>每格是否有货（原 SiteRuntime._goodsState）</summary>
    public readonly bool[] Cells;
    /// <summary>有货态版本号（原 SiteRuntime._goodsVersion）：初始化 / 实时变化时加一，ResetAll 清零</summary>
    public long Version;

    public GoodsState(SiteMap map)
    {
        _map = map;
        Cells = new bool[map.Cells.Count];
    }

    public static string? NormGroupCode(string? g) => string.IsNullOrWhiteSpace(g) ? null : g.Trim();

    public static bool IsSameGroup(string? a, string? b) =>
        a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 复刻旧版 AStar MakeMappNodeState：计算载货车（LoadState.Loaded）因货位有货触发的单格/group_cell 组级禁穿阻塞集。
    /// 非载货车不受货位有货与组级禁穿限制；起/终点所在组允许穿行该组无货格，其它组任一格有货则整组禁穿。
    /// </summary>
    public List<int>? ComputeLoadedGoodsBlocked(int startCell, int? goalCell, LoadState load) {
        if (load != LoadState.Loaded) return null;
        bool anyLoaded = false;
        HashSet<string>? groupsWithGoods = null;
        for (int i = 0; i < Cells.Length; i++) {
            if (!Cells[i] || _map.Cells[i].Type != CellType.Cell) continue;
            anyLoaded = true;
            if (NormGroupCode(_map.Cells[i].GroupCode) is { } grp) {
                groupsWithGoods ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                groupsWithGoods.Add(grp);
            }
        }
        if (!anyLoaded) return null;
        string? startGroup = startCell >= 0 && startCell < _map.Cells.Count ? NormGroupCode(_map.Cells[startCell].GroupCode) : null;
        string? goalGroup = goalCell is int gc && gc >= 0 && gc < _map.Cells.Count ? NormGroupCode(_map.Cells[gc].GroupCode) : null;

        List<int>? blocked = null;
        for (int c = 0; c < _map.Cells.Count; c++) {
            if (c == startCell) continue;
            var m = _map.Cells[c];
            if (m.Type != CellType.Cell) continue;
            var grp = NormGroupCode(m.GroupCode);
            bool block = grp != null
                ? (IsSameGroup(grp, startGroup) || IsSameGroup(grp, goalGroup) ? Cells[c] : groupsWithGoods?.Contains(grp) == true)
                : Cells[c];
            if (block) (blocked ??= new List<int>()).Add(c);
        }
        return blocked;
    }

    /// <summary>yzc: 载货补全：本车按当前载货 / 空载规则不能进入该格（含实时有货态与 group_cell 组级禁穿）</summary>
    public bool LoadBlocksCell(VehicleRuntime v, int cell) {
        var m = _map.Cells[cell];
        if (v.Load == LoadState.Empty) return m.EmptyNoEntry;
        if (v.Load != LoadState.Loaded) return false;
        if (m.LoadedNoEntry) return true;
        if (m.Type != CellType.Cell) return false;
        int startCell = v.Route != null ? v.Route.Poses[0].CellIdx : v.LastConfirmed.CellIdx;
        if (cell == startCell || cell == v.LastConfirmed.CellIdx) return false;
        if (Cells[cell]) return true;
        if (NormGroupCode(m.GroupCode) is { } grp) {
            int? goalCell = v.Route != null ? v.Route.Poses[v.Route.LastStep].CellIdx : v.Continuation?.GoalCell ?? v.Pending?.GoalCell;
            string? startGroup = NormGroupCode(_map.Cells[startCell].GroupCode);
            string? goalGroup = goalCell is int gc && gc >= 0 && gc < _map.Cells.Count ? NormGroupCode(_map.Cells[gc].GroupCode) : null;
            if (!IsSameGroup(grp, startGroup) && !IsSameGroup(grp, goalGroup)) {
                for (int i = 0; i < _map.Cells.Count; i++) {
                    if (Cells[i] && _map.Cells[i].Type == CellType.Cell && IsSameGroup(NormGroupCode(_map.Cells[i].GroupCode), grp))
                        return true;
                }
            }
        }
        return false;
    }
}
