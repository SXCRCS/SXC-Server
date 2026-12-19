#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
namespace Kean.Infrastructure.Connection.Kernel.Galaxis;

/// <summary>
/// shk：Galaxis 车型参数（对应 appsettings 的 Kernel:Galaxis 节）。用户要求：不写死位置数据，坐标映射、站点类型、载货取值都做成配置【迁移方案§2.3.11 D-4 / D-6】
/// </summary>
public sealed class GalaxisOptions {
    /// <summary>shk：车 x 对 WCS_CELL 的 f_y、车 y 对 f_x（默认 false：x = f_x、y = f_y，用户确认 D-4 默认恒等，阶段 3 逐层核对）</summary>
    public bool SwapXY { get; set; }
    /// <summary>shk：车坐标 = WCS_CELL 坐标 + 偏移（各轴，默认 0）</summary>
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }
    public int OffsetZ { get; set; }
    /// <summary>shk：终点是货位（内核 Cell）时的站点类型：0 货位孔定位 / 6 货位定位板（默认 0）</summary>
    public byte StorageNodeType { get; set; } = GalaxisCodec.NodeTypes.Normal;
    /// <summary>shk：终点是提升机成员格时的站点类型：2 层间线（等待位）/ 3 提升机（默认 3）</summary>
    public byte LiftNodeType { get; set; } = GalaxisCodec.NodeTypes.Lift;
    /// <summary>shk：终点是交叉点（母轨上能转向的格）时的站点类型（默认 1 转弯板）</summary>
    public byte CrossingNodeType { get; set; } = GalaxisCodec.NodeTypes.Turning;
    /// <summary>shk：终点是充电位时的站点类型（默认 5）</summary>
    public byte ChargerNodeType { get; set; } = GalaxisCodec.NodeTypes.Charger;
    /// <summary>shk：心跳 hasRack 取这个值表示车"上方有货"（协议表：0 = 有货）；是否载货还要看托板在不在上位</summary>
    public int HasRackLoadedValue { get; set; } = 0;
    /// <summary>shk：没有 seer 数据（整层整轴都没有）时的格间距兜底（毫米）；0 = 不兜底，直接拒绝下发【迁移方案§2.3.11 D-6】</summary>
    public int DefaultSpacingMm { get; set; }
    /// <summary>shk：内核车号 → 车载设备号（帧偏移 6，1～255）；没配的车用内核车号本身</summary>
    public Dictionary<int, int> DeviceNos { get; set; } = new();
    /// <summary>shk：故障码说明覆盖（D-10：默认取《报警详细描述.xlsx》生成的码表 GalaxisFaultTable；都没有的码按"字节-位"原样上报）</summary>
    public Dictionary<int, string> FaultTexts { get; set; } = new();
    /// <summary>shk：只提示、不当停车故障的码；null = 码表默认（电量低 3、直行轮需保养 30、顶升轮需保养 31）</summary>
    public List<int>? WarningOnlyCodes { get; set; }
    /// <summary>shk：第 8～14 字节中算故障的位掩码（字节序号 → 掩码）；null = 参考工程默认（8、9 全位，10 = 0x17）。厂家两份资料对后 8 字节说法不一，待现场核对</summary>
    public Dictionary<int, byte>? FaultMasks { get; set; }

    /// <summary>shk：是否只提示的码</summary>
    public bool IsWarningOnly(int code) => (WarningOnlyCodes ?? (IEnumerable<int>)GalaxisFaultTable.DefaultWarningOnly).Contains(code);

    /// <summary>shk：内核车号 → 车载设备号</summary>
    public int DeviceNoOf(int rmsId) => DeviceNos.TryGetValue(rmsId, out var n) ? n : rmsId;
    /// <summary>shk：车载设备号 → 内核车号（没配反查不到时按车号本身）</summary>
    public int RmsIdOf(int deviceNo) {
        foreach (var kv in DeviceNos) if (kv.Value == deviceNo) return kv.Key;
        return deviceNo;
    }
    /// <summary>shk：故障码 → 说明（未知码："字节 b 位 i"）</summary>
    public string FaultText(int code) => FaultTexts.TryGetValue(code, out var t) ? t
        : GalaxisFaultTable.Codes.TryGetValue(code, out var d) ? d : $"字节{(code - 1) / 8}位{(code - 1) % 8}";
}

/// <summary>
/// shk：Galaxis 车坐标 ↔ 内核格号、行驶距离、终点站点类型。地图格坐标约定：CellMeta.X = f_x − 1、Y = f_y − 1、层号 = f_z（线 C 发布规则）；
/// shk：车坐标默认 x = f_x、y = f_y、z = f_z（可配交换 / 偏移）。距离按 WCS_CELL 实测坐标（seer，毫米）起终点之差；
/// shk：seer 缺失（0 / 没有）的格沿行驶轴在同排相邻有效格之间线性插值，单侧时按该层该轴平均间距外推，都没有时用 DefaultSpacingMm；
/// shk：起终点在另一轴上的 seer 不一致只告警（距离仍取本轴之差）——现库确有同排 y_seer 不一致的格（§2.3.11 F-6，用户确认 D-6）【迁移方案§2.3.11 D-4 / D-6】
/// </summary>
public sealed class GalaxisWireMap {
    private readonly SiteMap _map;
    private readonly GalaxisOptions _opt;
    private readonly Dictionary<int, CellSeer> _seer;   // shk：全局格号 → 实测坐标
    private readonly Dictionary<(int Layer, TravelAxis Axis), double?> _avg = new();
    private readonly HashSet<int> _liftCells;

    public GalaxisWireMap(SiteMap map, GalaxisOptions options, IReadOnlyDictionary<int, CellSeer>? seerByCell = null) {
        _map = map;
        _opt = options;
        _seer = seerByCell == null ? new() : new Dictionary<int, CellSeer>(seerByCell);
        _liftCells = new HashSet<int>();
        foreach (var f in map.Facilities ?? Array.Empty<FacilityResource>())
            if (f.Kind == ResourceKind.Lift)
                foreach (var c in f.Cells) if (map.HasLayer(c.Layer)) _liftCells.Add(map.GlobalOf(c.Layer, c.CellIdx));
    }

    /// <summary>shk：按格码表把"格码 → seer"转成"全局格号 → seer"（地图上没有的格码跳过）</summary>
    public static Dictionary<int, CellSeer> SeerByCell(CellCodeIndex codes, IReadOnlyDictionary<string, CellSeer> seerByCode) {
        var d = new Dictionary<int, CellSeer>();
        foreach (var kv in seerByCode) if (codes.TryGetCell(kv.Key, out int cell)) d[cell] = kv.Value;
        return d;
    }

    public SiteMap Map => _map;

    /// <summary>shk：全局格号 → 车坐标 (x, y, z)</summary>
    public (int X, int Y, int Z) ToCar(int cell) {
        var m = _map.Cells[cell];
        int fx = m.X + 1, fy = m.Y + 1, fz = _map.LayerOf(cell);
        return _opt.SwapXY ? (fy + _opt.OffsetX, fx + _opt.OffsetY, fz + _opt.OffsetZ) : (fx + _opt.OffsetX, fy + _opt.OffsetY, fz + _opt.OffsetZ);
    }

    /// <summary>shk：车坐标 → 全局格号；不在地图网格内（层不存在、越界）返回 null。Wall 格照样返回，由内核按越界处置（不替车猜位置）</summary>
    public int? ToCell(int x, int y, int z) {
        int a = x - _opt.OffsetX, b = y - _opt.OffsetY, fz = z - _opt.OffsetZ;
        var (fx, fy) = _opt.SwapXY ? (b, a) : (a, b);
        if (fx < 1 || fy < 1 || fx > _map.Width || fy > _map.Height || !_map.HasLayer(fz)) return null;
        return _map.GlobalOf(fz, (fy - 1) * _map.Width + (fx - 1));
    }

    /// <summary>shk：终点站点类型：充电位 → 5；提升机成员格 → LiftNodeType；货位（Cell）→ StorageNodeType；母轨交叉点 → CrossingNodeType；其它 0</summary>
    public byte EndNodeType(int cell) {
        var m = _map.Cells[cell];
        if (m.Type == CellType.Charger) return _opt.ChargerNodeType;
        if (_liftCells.Contains(cell)) return _opt.LiftNodeType;
        if (m.Type == CellType.Cell) return _opt.StorageNodeType;
        if (m.Type == CellType.Road && IsCrossing(cell)) return _opt.CrossingNodeType;
        return GalaxisCodec.NodeTypes.Normal;
    }

    // shk：交叉点 = X 向与 Y 向都有合法连边（出边或邻格入边）的格——单向 T 型汇入也在此换向，终点按转弯板定位
    private bool IsCrossing(int cell) {
        var m = _map.Cells[cell];
        var e = m.AllowedOut;
        bool HasIn(int dx, int dy, EdgeMask inBit) {
            int nx = m.X + dx, ny = m.Y + dy;
            if (nx < 0 || ny < 0 || nx >= _map.Width || ny >= _map.Height) return false;
            int nb = cell - _map.LocalOf(cell) + ny * _map.Width + nx;
            var nm = _map.Cells[nb];
            return nm.Type != CellType.Wall && (nm.AllowedOut & inBit) != 0;
        }
        bool hasH = (e & EdgeMask.Horizontal) != 0 || HasIn(-1, 0, EdgeMask.R) || HasIn(1, 0, EdgeMask.L);
        bool hasV = (e & EdgeMask.Vertical) != 0 || HasIn(0, -1, EdgeMask.D) || HasIn(0, 1, EdgeMask.U);
        return hasH && hasV;
    }

    /// <summary>
    /// shk：直线段行驶距离（毫米）= 起终点在行驶轴上的 seer 之差；warnings 收集插值 / 另一轴不一致等告警。
    /// shk：起终点不在同层、或不在行驶轴的同一直线上抛异常（四向车一条任务只能走同层直线）【迁移方案§2.3.11 D-6】
    /// </summary>
    public int DistanceMm(int from, int to, TravelAxis axis, List<string> warnings) {
        var a = _map.Cells[from]; var b = _map.Cells[to];
        if (_map.LayerOf(from) != _map.LayerOf(to)) throw new InvalidOperationException($"直线段起终点不在同一层（格 {from} → {to}）");
        bool main = axis == TravelAxis.Main;
        if (main ? a.Y != b.Y : a.X != b.X) throw new InvalidOperationException($"直线段起终点不在 {axis} 轴同一直线上（格 {from} → {to}）");
        if (from == to) return 0;
        double sa = SeerAlong(from, axis, warnings), sb = SeerAlong(to, axis, warnings);
        // shk：另一轴一致性：起终点另一轴的实测坐标应相同，不同只告警
        if (_seer.TryGetValue(from, out var pa) && _seer.TryGetValue(to, out var pb)) {
            int oa = main ? pa.YMm : pa.XMm, ob = main ? pb.YMm : pb.XMm;
            if (oa != 0 && ob != 0 && oa != ob)
                warnings.Add($"格 {from}→{to} 沿 {axis} 行驶，但另一轴实测坐标不一致（{oa} / {ob} mm），距离仍按本轴差计");
        }
        return (int)Math.Round(Math.Abs(sb - sa));
    }

    // shk：格在行驶轴上的实测坐标；缺失时同排插值 / 外推 / 兜底
    private double SeerAlong(int cell, TravelAxis axis, List<string> warnings) {
        if (Raw(cell, axis) is int v) return v;
        var m = _map.Cells[cell];
        bool main = axis == TravelAxis.Main;
        int idx = main ? m.X : m.Y, len = main ? _map.Width : _map.Height;
        int Step(int k) => cell - _map.LocalOf(cell) + (main ? m.Y * _map.Width + k : k * _map.Width + m.X);
        int? lo = null, hi = null; double loV = 0, hiV = 0;
        for (int k = idx - 1; k >= 0; k--) if (Raw(Step(k), axis) is int x) { lo = k; loV = x; break; }
        for (int k = idx + 1; k < len; k++) if (Raw(Step(k), axis) is int x) { hi = k; hiV = x; break; }
        double r;
        if (lo is int l && hi is int h) r = loV + (hiV - loV) * (idx - l) / (h - l);
        else {
            double sp = AvgSpacing(_map.LayerOf(cell), axis)
                ?? (_opt.DefaultSpacingMm > 0 ? _opt.DefaultSpacingMm
                    : throw new InvalidOperationException($"格 {cell} 没有 {axis} 向实测坐标，同层也没有可用间距，且未配置 Kernel:Galaxis:DefaultSpacingMm"));
            r = lo is int l2 ? loV + sp * (idx - l2) : hi is int h2 ? hiV - sp * (h2 - idx) : sp * idx;
        }
        warnings.Add($"格 {cell} 缺 {axis} 向实测坐标，按相邻格插值为 {r:0} mm");
        return r;
    }

    private int? Raw(int cell, TravelAxis axis) =>
        _seer.TryGetValue(cell, out var s) && (axis == TravelAxis.Main ? s.XMm : s.YMm) is var v && v != 0 ? v : null;

    // shk：该层该轴相邻两有效格的平均间距（毫米 / 格）
    private double? AvgSpacing(int layer, TravelAxis axis) {
        if (_avg.TryGetValue((layer, axis), out var c)) return c;
        double sum = 0; int n = 0;
        int baseIdx = _map.GlobalOf(layer, 0);
        bool main = axis == TravelAxis.Main;
        for (int y = 0; y < _map.Height; y++)
            for (int x = 0; x < _map.Width; x++) {
                int nx = main ? x + 1 : x, ny = main ? y : y + 1;
                if (nx >= _map.Width || ny >= _map.Height) continue;
                if (Raw(baseIdx + y * _map.Width + x, axis) is int p && Raw(baseIdx + ny * _map.Width + nx, axis) is int q) { sum += Math.Abs(q - p); n++; }
            }
        double? r = n > 0 ? sum / n : null;
        _avg[(layer, axis)] = r;
        return r;
    }
}
