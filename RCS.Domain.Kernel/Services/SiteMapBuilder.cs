using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 场地地图纯领域构建器与校验器（无数据库依赖）：
/// 将 WCS_CELL + sys_dict_data 转换为内核多层地图、执行全部发布前校验并计算内容哈希，以及从已发布模型重建 SitePublication。
/// </summary>
public static class SiteMapBuilder
{
    /// <summary>转换结果（纯计算，不碰库）：地图、格码对照、发布行、告警、内容哈希</summary>
    public sealed record Built(
        SiteMap Map,
        List<(string Code, int Cell)> Codes,
        List<SiteCellModel> CellRows,
        List<(Lane Lane, List<int> Local)> Lanes,
        List<SiteResourceModel> Resources,
        string LayersJson,
        string RulesJson,
        byte[] Hash,
        List<string> Warnings);

    private sealed record WcsCellRowView(string Code, int Z, int X, int Y, int Type, int? Fork, string Dir, string? Group);

    /// <summary>
    /// 转换与校验（纯函数）。校验不通过抛 InvalidOperationException，不发布：
    /// ① 方向码有向出边指向越界或禁用格时自动剔除并记告警；② 提升机口不能是充电位；③ 提升机至少服务两层且各层出入口存在；④ 提升机编号不重复
    /// </summary>
    public static Built Build(IReadOnlyList<KernelWcsCellModel> cells, IReadOnlyList<KernelDictModel> dicts, SiteMapOptions opt, IVehicleAdapter model) =>
        // 坐标任一为空的格不入图，类型为空按停用格，子轨标记保留 NULL；
        BuildCore(
            cells.Where(c => c.FZ != null && c.FX != null && c.FY != null)
                .Select(c => new WcsCellRowView(
                    c.CellCode?.Trim() ?? "",
                    c.FZ!.Value,
                    c.FX!.Value,
                    c.FY!.Value,
                    c.CellType ?? opt.DisabledCellType,
                    c.DoubleFork,
                    (c.GroupDirection ?? "").Trim().ToUpperInvariant(),
                    c.GroupCell))
                .ToList(),
            dicts.Where(d => d.Code != null)
                .Select(d => (d.Code!.Trim(), d.Value ?? ""))
                .ToList(),
            opt, model);

    /// <summary>从已发布的静态定义领域模型重建地图、巷道、关键格、提升机与格码对照</summary>
    public static SitePublication Reconstruct(
        SiteConfigModel sc,
        IReadOnlyList<SiteCellModel> cellRows,
        IReadOnlyList<SiteLaneModel> laneRows,
        IReadOnlyList<SiteLaneCellModel> laneCellRows,
        IReadOnlyList<SiteResourceModel> res)
    {
        var laneCells = laneCellRows
            .OrderBy(x => x.LaneId)
            .ThenBy(x => x.Seq)
            .ToLookup(x => (x.Layer, x.LaneId));
        var layers = JsonSerializer.Deserialize<List<int>>(sc.LayersJson)!;
        int w = sc.Width, h = sc.Height, size = w * h;
        int G(int layer, int local) => layers.IndexOf(layer) * size + local;

        var metas = new CellMeta[size * layers.Count];
        for (int i = 0; i < metas.Length; i++)
            metas[i] = new CellMeta(i, i % size % w, i % size / w, CellType.Wall, EdgeMask.None);

        foreach (var r in cellRows)
        {
            int g = G(r.Layer, r.CellIdx);
            metas[g] = new CellMeta(
                g,
                r.X,
                r.Y,
                (CellType)r.CellType,
                (EdgeMask)r.AllowedOut,
                r.ScarcityWeight,
                r.NoStop,
                r.LoadedNoEntry,
                r.LoadedNoStop,
                r.EmptyNoEntry,
                NormGroup(r.GroupCode));
        }

        var lanes = laneRows
            .OrderBy(l => l.LaneId)
            .Select(l => new Lane(
                l.LaneId,
                l.Layer,
                laneCells[(l.Layer, l.LaneId)].Select(x => G(x.Layer, x.CellIdx)).ToList(),
                (TravelAxis)l.Axis,
                (DirectionMask)l.AllowedDirections,
                l.DeadEnd))
            .ToList();

        var lifts = res
            .Where(r => r.ResourceKind == (byte)ResourceKind.Lift)
            .OrderBy(r => r.ResourceId)
            .Select(r =>
            {
                using var cj = JsonDocument.Parse(r.CellsJson);
                using var pj = JsonDocument.Parse(r.ParamsJson ?? "{}");
                var cellsRef = cj.RootElement.EnumerateArray()
                    .Select(e => new CellRef(e.GetProperty("layer").GetInt32(), e.GetProperty("cell_idx").GetInt32()))
                    .ToList();
                double Num(string n) => pj.RootElement.TryGetProperty(n, out var v) ? v.GetDouble() : 0;
                bool loaded = pj.RootElement.TryGetProperty("carriesLoaded", out var cl) && cl.GetBoolean();
                var approach = pj.RootElement.TryGetProperty("approach", out var ap) && ap.ValueKind == JsonValueKind.Array
                    ? ap.EnumerateArray().Select(e => new CellRef(e.GetProperty("layer").GetInt32(), e.GetProperty("cell_idx").GetInt32())).ToList()
                    : new List<CellRef>();
                return new FacilityResource(ResourceKind.Lift, r.ResourceId, r.Name, cellsRef, Num("secPerLayer"), Num("fixedSec"), loaded, approach);
            })
            .ToList();

        var map = new SiteMap(
            w,
            h,
            metas,
            lanes,
            (double)sc.TickMs,
            null,
            sc.BuildId,
            layers[0],
            KeyCells: cellRows.Where(r => r.KeyCell).Select(r => G(r.Layer, r.CellIdx)).OrderBy(x => x).ToList(),
            Facilities: lifts,
            Layers: layers);

        var codes = cellRows.Select(r => (r.CellCode, G(r.Layer, r.CellIdx))).ToList();
        return new SitePublication(sc.BuildId, sc.ConfigVersion, map, new CellCodeIndex(codes), true, Array.Empty<string>());
    }

    private static Built BuildCore(IReadOnlyList<WcsCellRowView> cells, IReadOnlyList<(string Code, string Value)> dicts, SiteMapOptions opt, IVehicleAdapter model)
    {
        var warnings = new List<string>();
        if (cells.Count == 0) throw new InvalidOperationException("WCS_CELL 没有可用的格，不能发布地图");
        var layers = cells.Select(c => c.Z).Distinct().OrderBy(z => z).ToList();
        int w = cells.Max(c => c.X), h = cells.Max(c => c.Y);
        if (cells.Min(c => c.X) < 1 || cells.Min(c => c.Y) < 1) throw new InvalidOperationException("WCS_CELL 的 f_x / f_y 必须从 1 起");
        int size = w * h;
        int G(int z, int x, int y) => layers.IndexOf(z) * size + (y - 1) * w + (x - 1);

        var byPos = new Dictionary<(int, int, int), WcsCellRowView>();
        foreach (var c in cells)
            if (!byPos.TryAdd((c.Z, c.X, c.Y), c)) throw new InvalidOperationException($"WCS_CELL 同一位置有两格：层 {c.Z} X {c.X} Y {c.Y}");

        var byCode = new Dictionary<string, WcsCellRowView>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cells.Where(c => c.Code.Length > 0))
            if (!byCode.TryAdd(c.Code, c)) throw new InvalidOperationException($"WCS_CELL 格码重复：{c.Code}");

        // 字典 → 格集合（字典按 code 名称取，value 里格码用 ; 或 , 分隔；地图上没有的格码记告警）
        var dictByCode = dicts.GroupBy(d => d.Code).ToDictionary(g => g.Key, g => g.First().Value);
        HashSet<WcsCellRowView> FromDicts(IEnumerable<string> names, string what)
        {
            var set = new HashSet<WcsCellRowView>();
            foreach (var n in names)
            {
                if (!dictByCode.TryGetValue(n, out var v)) { warnings.Add($"{what}：字典里没有 {n}"); continue; }
                foreach (var code in v.Split(new[] { ';', ',', '；', '，', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    if (byCode.TryGetValue(code.Trim(), out var c)) set.Add(c); else warnings.Add($"{what}：字典 {n} 的格码 {code} 地图上没有");
            }
            return set;
        }
        var noStop = FromDicts(opt.NoStopDicts, "禁停格");
        var keyCells = FromDicts(opt.KeyCellDicts, "关键格");
        var chargers = FromDicts(opt.ChargerDicts, "充电位");
        var loadedNoEntry = FromDicts(opt.LoadedNoEntryDicts, "载货禁入");
        var loadedNoStop = FromDicts(opt.LoadedNoStopDicts, "载货禁停");
        var emptyNoEntry = FromDicts(opt.EmptyNoEntryDicts, "空载禁入");

        // 格类型
        CellType TypeOf(WcsCellRowView c)
        {
            if (c.Type == opt.DisabledCellType) return CellType.Wall;
            if (c.Type == opt.StorageCellType)
                return chargers.Contains(c) ? CellType.Charger : CellType.Cell;
            if (c.Type == opt.TrackCellType)
                return CellType.Road;
            warnings.Add($"格 {c.Code} 的 cell_type {c.Type} 不在配置里，按禁用处理");
            return CellType.Wall;
        }
        foreach (var c in chargers.Where(c => c.Type != opt.StorageCellType))
            warnings.Add($"充电位 {c.Code} 不是货位型格，未转为充电位");

        var metas = new CellMeta[size * layers.Count];
        for (int k = 0; k < layers.Count; k++)
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    metas[k * size + y * w + x] = new CellMeta(k * size + y * w + x, x, y, CellType.Wall, EdgeMask.None);

        var types = new Dictionary<WcsCellRowView, CellType>(cells.Count);
        foreach (var c in cells)
            types[c] = TypeOf(c);

        _ = model;
        (int dx, int dy, EdgeMask bit, string label)[] edgeChecks =
        {
            (0, -1, EdgeMask.U, "U"), (0, 1, EdgeMask.D, "D"), (-1, 0, EdgeMask.L, "L"), (1, 0, EdgeMask.R, "R")
        };

        var rows = new List<SiteCellModel>();
        foreach (var c in cells)
        {
            var t = types[c];
            int g = G(c.Z, c.X, c.Y);
            var edges = t == CellType.Wall ? EdgeMask.None : ParseEdges(c.Dir);
            if (t != CellType.Wall)
            {
                foreach (var (dx, dy, bit, label) in edgeChecks)
                {
                    if ((edges & bit) == 0) continue;
                    if (!byPos.TryGetValue((c.Z, c.X + dx, c.Y + dy), out var n) || types[n] == CellType.Wall)
                    {
                        edges &= ~bit;
                        warnings.Add($"格 {c.Code} 的方向 {label} 指向越界或禁用格，已剔除该无效出边");
                    }
                }
            }
            var grp = NormGroup(c.Group);
            bool ene = emptyNoEntry.Contains(c);
            metas[g] = new CellMeta(g, c.X - 1, c.Y - 1, t, edges, 1.0, noStop.Contains(c), loadedNoEntry.Contains(c), loadedNoStop.Contains(c), ene, grp);
            rows.Add(new SiteCellModel
            {
                Layer = c.Z,
                CellIdx = (c.Y - 1) * w + (c.X - 1),
                X = c.X - 1,
                Y = c.Y - 1,
                CellCode = c.Code.Length > 32 ? c.Code[..32] : c.Code,
                CellType = (byte)t,
                AllowedOut = (byte)edges,
                ScarcityWeight = 1.0,
                NoStop = noStop.Contains(c),
                KeyCell = keyCells.Contains(c),
                GroupCode = grp,
                LoadedNoEntry = loadedNoEntry.Contains(c),
                LoadedNoStop = loadedNoStop.Contains(c),
                EmptyNoEntry = ene,
            });
        }

        // 提升机（全部来自配置）
        var lifts = new List<FacilityResource>();
        var resources = new List<SiteResourceModel>();
        foreach (var lo in opt.Lifts)
        {
            if (lifts.Any(l => l.Id == lo.Id)) throw new InvalidOperationException($"提升机编号 {lo.Id} 重复");
            var served = new List<CellRef>();
            foreach (int z in lo.Layers ?? layers)
            {
                if (!byPos.TryGetValue((z, lo.X, lo.Y), out var c) || types[c] == CellType.Wall || lo.Disabled && types[c] == CellType.Charger)
                {
                    string bad = $"提升机 {lo.Code} 在第 {z} 层的位置 X{lo.X}-Y{lo.Y} 不存在或已禁用";
                    if (lo.Disabled) warnings.Add(bad + "，它是停用的，跳过这一层");   // 停用的配错了也不能让内核起不来
                    else if (lo.Layers != null) throw new InvalidOperationException(bad);
                    continue;
                }
                if (types[c] == CellType.Charger) throw new InvalidOperationException($"提升机 {lo.Code} 的出入口 {c.Code} 同时是充电位，配置冲突，拒绝发布");
                served.Add(new CellRef(z, (c.Y - 1) * w + (c.X - 1)));
            }
            if (lo.Disabled && served.Count == 0) continue;
            if (!lo.Disabled && served.Count < 2) throw new InvalidOperationException($"提升机 {lo.Code} 只在 {served.Count} 层有出入口，至少要两层");
            // 层间线格（conveyor{层} 设备的取货 / 放货格）：格不存在或是墙就跳过（只少了一项释放判定，不阻止发布）
            var approach = new List<CellRef>();
            foreach (var a in lo.Approach ?? [])
                if (byPos.TryGetValue((a.Layer, a.X, a.Y), out var ac) && types[ac] != CellType.Wall)
                    approach.Add(new CellRef(a.Layer, (ac.Y - 1) * w + (ac.X - 1)));
            lifts.Add(new FacilityResource(ResourceKind.Lift, lo.Id, lo.Code, served, lo.SecPerLayer, lo.FixedSec, lo.CarriesLoaded, approach));
            resources.Add(new SiteResourceModel
            {
                Layer = -1,
                ResourceId = lo.Id,
                ResourceKind = (byte)ResourceKind.Lift,
                Name = lo.Code,
                Policy = "Exclusive",
                Capacity = 1,
                CellsJson = JsonSerializer.Serialize(served.Select(s => new { layer = s.Layer, cell_idx = s.CellIdx })),
                ParamsJson = JsonSerializer.Serialize(new { secPerLayer = lo.SecPerLayer, fixedSec = lo.FixedSec, carriesLoaded = lo.CarriesLoaded, approach = approach.Select(s => new { layer = s.Layer, cell_idx = s.CellIdx }) }),
            });
        }
        foreach (var c in cells.Where(c => types[c] == CellType.Charger))
            resources.Add(new SiteResourceModel
            {
                Layer = c.Z,
                ResourceId = G(c.Z, c.X, c.Y),
                ResourceKind = (byte)ResourceKind.ChargingPoint,
                Name = $"CP-{c.Code}",
                Policy = "Exclusive",
                Capacity = 1,
                CellsJson = JsonSerializer.Serialize(new[] { new { layer = c.Z, cell_idx = (c.Y - 1) * w + (c.X - 1) } }),
                ParamsJson = null,
            });

        var lanes = BuildLanes(metas, layers, w, h);

        var map = new SiteMap(
            w,
            h,
            metas,
            lanes.Select(l => l.Item1).ToList(),
            opt.TickMs,
            null,
            0,
            layers[0],
            KeyCells: cells.Where(keyCells.Contains).Select(c => G(c.Z, c.X, c.Y)).OrderBy(x => x).ToList(),
            Facilities: lifts,
            Layers: layers);

        string layersJson = JsonSerializer.Serialize(layers);
        string rulesJson = JsonSerializer.Serialize(new
        {
            options = opt,
            dicts = opt.NoStopDicts.Concat(opt.KeyCellDicts).Concat(opt.ChargerDicts).Concat(opt.LoadedNoEntryDicts).Concat(opt.LoadedNoStopDicts)
                    .Concat(opt.EmptyNoEntryDicts).Concat(opt.PolicyDicts).Distinct().Where(dictByCode.ContainsKey).ToDictionary(n => n, n => dictByCode[n]),
        });
        var hash = HashOf(w, h, layers, opt, rulesJson, rows, lanes, resources);
        var codes = cells.Where(c => c.Code.Length > 0).Select(c => (c.Code, G(c.Z, c.X, c.Y))).ToList();
        return new Built(map, codes, rows, lanes, resources, layersJson, rulesJson, hash, warnings);
    }

    /// <summary>巷道：每层每列连续的货位 / 纵向子轨 / 充电位竖段；两头都接横向主轨 = 普通巷道，只一头接 = 尽头巷道，都不接的不建</summary>
    private static List<(Lane, List<int>)> BuildLanes(CellMeta[] metas, List<int> layers, int w, int h)
    {
        int size = w * h;
        var lanes = new List<(Lane, List<int>)>();
        int laneId = 0;
        for (int k = 0; k < layers.Count; k++)
            for (int x = 0; x < w; x++)
            {
                int y = 0;
                while (y < h)
                {
                    bool InRun(int yy)
                    {
                        if (yy < 0 || yy >= h) return false;
                        var m = metas[k * size + yy * w + x];
                        if (m.Type == CellType.Wall) return false;
                        return m.Type is CellType.Cell or CellType.Charger
                            || (m.Type == CellType.Road && (m.AllowedOut & EdgeMask.Vertical) != 0 && (m.AllowedOut & EdgeMask.Horizontal) == 0);
                    }
                    bool IsHorizontalRoad(int yy)
                    {
                        if (yy < 0 || yy >= h) return false;
                        var m = metas[k * size + yy * w + x];
                        return m.Type == CellType.Road && (m.AllowedOut & EdgeMask.Horizontal) != 0;
                    }
                    if (!InRun(y)) { y++; continue; }
                    int y0 = y;
                    while (InRun(y + 1)) y++;
                    int ends = (IsHorizontalRoad(y0 - 1) ? 1 : 0) + (IsHorizontalRoad(y + 1) ? 1 : 0);
                    if (ends > 0)
                    {
                        var local = Enumerable.Range(y0, y - y0 + 1).Select(yy => yy * w + x).ToList();
                        lanes.Add((new Lane(++laneId, layers[k], local.Select(l => k * size + l).ToList(), TravelAxis.Cross, DirectionMask.Both, DeadEnd: ends == 1), local));
                    }
                    y++;
                }
            }
        return lanes;
    }

    /// <summary>地图内容摘要：内容没变就不重新发布。字段和顺序都算在摘要里，改了会当成新地图</summary>
    private static byte[] HashOf(int w, int h, List<int> layers, SiteMapOptions opt, string rulesJson, List<SiteCellModel> rows, List<(Lane, List<int>)> lanes, List<SiteResourceModel> resources) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            w,
            h,
            layers,
            opt.TickMs,
            rulesJson,
            cells = rows.OrderBy(r => r.Layer).ThenBy(r => r.CellIdx)
                        .Select(r => new
                        {
                            layer = r.Layer,
                            cell_idx = r.CellIdx,
                            cell_code = r.CellCode,
                            cell_type = r.CellType,
                            allowed_out = r.AllowedOut,
                            no_stop = r.NoStop,
                            key_cell = r.KeyCell,
                            loaded_no_entry = r.LoadedNoEntry,
                            loaded_no_stop = r.LoadedNoStop,
                            empty_no_entry = r.EmptyNoEntry,
                            group_code = r.GroupCode,
                        }),
            lanes = lanes.Select(l => new { l.Item1.LaneId, l.Item1.Layer, l.Item1.DeadEnd, l.Item2 }),
            resources = resources.Select(r => new
            {
                layer = r.Layer,
                resource_id = r.ResourceId,
                resource_kind = r.ResourceKind,
                name = r.Name,
                cells_json = r.CellsJson,
                params_json = r.ParamsJson,
            }),
        })));

    private static EdgeMask ParseEdges(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return EdgeMask.None;
        EdgeMask mask = EdgeMask.None;
        if (dir.Contains('R', StringComparison.OrdinalIgnoreCase)) mask |= EdgeMask.R;
        if (dir.Contains('L', StringComparison.OrdinalIgnoreCase)) mask |= EdgeMask.L;
        if (dir.Contains('U', StringComparison.OrdinalIgnoreCase)) mask |= EdgeMask.U;
        if (dir.Contains('D', StringComparison.OrdinalIgnoreCase)) mask |= EdgeMask.D;
        return mask;
    }

    private static string? NormGroup(string? group)
    {
        if (string.IsNullOrWhiteSpace(group)) return null;
        var trimmed = group.Trim();
        return trimmed.Length > 32 ? trimmed[..32] : trimmed;
    }
}
