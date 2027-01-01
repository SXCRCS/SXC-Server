using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
namespace Kean.Domain.Kernel.Models;

/// <summary>一个格的实测坐标（毫米，WCS_CELL.x_seer / y_seer；0 = 未测，由距离表插值兜底）</summary>
public readonly record struct CellSeer(int XMm, int YMm);

/// <summary>一次发布 / 加载的结果：地图版本、配置版本、内核地图、格码对照、是否沿用了已有版本、发布时的告警（如字典里有地图上不存在的格码）；
/// Renumbered = 和上一张地图比，有格号换了格码：按旧格号存的运行记录都不能用了</summary>
public sealed record SitePublication(long BuildId, long ConfigVersion, SiteMap Map, CellCodeIndex Codes, bool Reused, IReadOnlyList<string> Warnings, bool Renumbered = false);

/// <summary>
/// 格码对照：业务格码（如 01-06-02）↔ 内核全局格号。线 D 的 curBarcode、线 E 的业务库位都经它换算，不自己拼算
/// </summary>
public sealed class CellCodeIndex
{
    private readonly Dictionary<string, int> _byCode;
    private readonly Dictionary<int, string> _byCell;

    public CellCodeIndex(IEnumerable<(string Code, int Cell)> pairs)
    {
        _byCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _byCell = new Dictionary<int, string>();
        foreach (var (code, cell) in pairs)
        {
            if (!_byCode.TryAdd(code, cell)) throw new InvalidOperationException($"格码 {code} 重复");
            _byCell[cell] = code;
        }
    }

    public int Count => _byCode.Count;
    public bool TryGetCell(string code, out int cell) => _byCode.TryGetValue(code.Trim(), out cell);
    public string? CodeOf(int cell) => _byCell.TryGetValue(cell, out var c) ? c : null;
}

/// <summary>
/// 地图转换与场地规则配置（对应 appsettings 的 Kernel:Map 节）。用户要求：不写死任何位置数据，都做成配置项以适配不同地图。
/// 格类型码对应 WCS_CELL.cell_type / double_fork 的含义；*Dicts 是 sys_dict_data.code（字典名称），格列表在 value 里用 ; 或 , 分隔
/// </summary>
public sealed class SiteMapOptions
{
    /// <summary>货位的 cell_type（转为内核 Cell，方向由 WCS_CELL.GroupDirection 有向出边决定）</summary>
    public int StorageCellType { get; set; } = 1;
    /// <summary>轨道的 cell_type（母轨 / 子轨，均映射为内核 Road，由 AllowedOut 区分连通方向）</summary>
    public int TrackCellType { get; set; } = 10;
    /// <summary>禁用格的 cell_type（转为 Wall）</summary>
    public int DisabledCellType { get; set; } = -1;
    /// <summary>子轨的 double_fork 值（保留配置兼容字段）</summary>
    public int SubTrackFork { get; set; } = 1;

    // 以下 *Dicts 与 Lifts 不再从 appsettings 读，由 LegacyDictConfigAdapter.BuildSiteMapOptionsAsync 在内核启动时填（旧字典名隔离在 Legacy 防腐层；提升机取 T_DEVICE_MAIN）
    /// <summary>禁停格来源字典（不能作段尾 / 临时停点；任务终点不受影响）</summary>
    public List<string> NoStopDicts { get; set; } = new();
    /// <summary>关键格来源字典（空闲车不长期停）</summary>
    public List<string> KeyCellDicts { get; set; } = new();
    /// <summary>充电位来源字典</summary>
    public List<string> ChargerDicts { get; set; } = new();
    /// <summary>载货禁入 / 载货禁停 / 空载禁入来源字典（可空）</summary>
    public List<string> LoadedNoEntryDicts { get; set; } = new();
    public List<string> LoadedNoStopDicts { get; set; } = new();
    public List<string> EmptyNoEntryDicts { get; set; } = new();
    /// <summary>原样存进 site_config 留底的其它字典（避让点、安全区、阈值等）；策略启动时直接读旧字典，不从 site_config 读</summary>
    public List<string> PolicyDicts { get; set; } = new();

    /// <summary>提升机清单（位置 X-Y、服务层、耗时、能否载载货车）；由 T_DEVICE_MAIN 的提升机设备生成，没有 = 没有跨层能力</summary>
    public List<LiftOptions> Lifts { get; set; } = new();

    /// <summary>拍长（毫秒）</summary>
    public double TickMs { get; set; } = 1000;
}

/// <summary>
/// 一台提升机：编号、显示码、位置（WCS_CELL 的 f_x / f_y）、服务层（空 = 该位置存在的全部层）、每层升降秒数、固定耗时、能否载载货车。
/// 用户确认（2026-12-07）：载货车不能乘（CarriesLoaded 默认 false）；提升机能载货或载车但不能同时（载货占用由提升机适配器登记）
/// </summary>
public sealed class LiftOptions
{
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public List<int>? Layers { get; set; }
    public double SecPerLayer { get; set; }
    public double FixedSec { get; set; }
    public bool CarriesLoaded { get; set; }
    /// <summary>提升机的设备号 = 原程序提升机设备的 DEVICE_ID（T_DEVICE_MAIN，如 15001；旧 OPC UA 连接的设备字典按它取），提升机适配器按它找原驱动和连接；0 = 未配，这台提升机不能乘梯</summary>
    public int DeviceId { get; set; }
    /// <summary>T_DEVICE_MAIN 里停用了：照样算提升机（轿厢格、编号不变），只是不派车去乘。不算进地图摘要，停用、启用不用重新发布地图</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Disabled { get; set; }
    /// <summary>各层层间线格（conveyor{层} 设备的 pickCoordinate 取货格、dropCoordinate 放货格），只用于本车租约释放与出车完成判定，不加入成员格</summary>
    public List<LiftApproachCell> Approach { get; set; } = new();
}

/// <summary>提升机一个层间线格：层、X、Y（WCS_CELL 的 f_z / f_x / f_y）</summary>
public sealed record LiftApproachCell(int Layer, int X, int Y);

/// <summary>
/// 业务源货位领域模型（映射 WCS_CELL）
/// 数值列保持可空，与库里 NULL 一一对应；作用逻辑：构图跳过坐标为空的格、类型为空按停用格、实测坐标为空按 0，由领域服务按旧语义处理
/// </summary>
public sealed class KernelWcsCellModel
{
    public string? CellCode { get; set; }
    public int? FZ { get; set; }
    public int? FX { get; set; }
    public int? FY { get; set; }
    public int? CellType { get; set; }
    public int? DoubleFork { get; set; }
    public string? GroupDirection { get; set; }
    public string? GroupCell { get; set; }
    public int? XSeer { get; set; }
    public int? YSeer { get; set; }
    public bool? IsDelete { get; set; }
    public int? CellStatus { get; set; }
    public string? CellCodeRms { get; set; }
}

/// <summary>业务字典条目领域模型（映射 sys_dict_data）</summary>
public sealed class KernelDictModel
{
    public string? Code { get; set; }
    public string? Value { get; set; }
}

/// <summary>提升机设备领域模型（映射 T_DEVICE_MAIN 中 DEVICE_TYPE = Elevator 的行）；作用逻辑：内核提升机清单由它的 coord{层} 参数反推位置与服务层，不再在 appsettings 配</summary>
public sealed class KernelLiftDeviceModel
{
    public string? DeviceId { get; set; }
    public string? Params { get; set; }
    public bool Enabled { get; set; }
}

/// <summary>场地配置发布领域模型（映射 site_config）</summary>
public sealed class SiteConfigModel
{
    public string SiteId { get; set; } = "";
    public long ConfigVersion { get; set; }
    public long BuildId { get; set; }
    public int SchemaVersion { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public decimal TickMs { get; set; }
    // 内核参数、避让参数固定写 {}，没人读：参数在 appsettings 的 Kernel 节配
    public string KernelParamsJson { get; set; } = "{}";
    public string EvasionParamsJson { get; set; } = "{}";
    public string LayersJson { get; set; } = "[]";
    public string SiteRulesJson { get; set; } = "{}";
    public byte[] ContentHash { get; set; } = Array.Empty<byte>();
    public DateTime PublishedAtUtc { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>发布后的地图格领域模型（映射 cell）</summary>
public sealed class SiteCellModel
{
    public string SiteId { get; set; } = "";
    public long BuildId { get; set; }
    public int Layer { get; set; }
    public int CellIdx { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public string CellCode { get; set; } = "";
    public byte CellType { get; set; }
    public byte AllowedOut { get; set; } = (byte)Enums.EdgeMask.All;
    public double ScarcityWeight { get; set; }
    public bool NoStop { get; set; }
    public bool KeyCell { get; set; }
    public string? GroupCode { get; set; }
    public bool LoadedNoEntry { get; set; }
    public bool LoadedNoStop { get; set; }
    public bool EmptyNoEntry { get; set; }
}

/// <summary>发布后的巷道领域模型（映射 lane）</summary>
public sealed class SiteLaneModel
{
    public string SiteId { get; set; } = "";
    public long BuildId { get; set; }
    public int Layer { get; set; }
    public int LaneId { get; set; }
    public byte Axis { get; set; }
    public byte AllowedDirections { get; set; }
    public bool DeadEnd { get; set; }
}

/// <summary>发布后的巷道成员格领域模型（映射 lane_cell）</summary>
public sealed class SiteLaneCellModel
{
    public string SiteId { get; set; } = "";
    public long BuildId { get; set; }
    public int Layer { get; set; }
    public int LaneId { get; set; }
    public int Seq { get; set; }
    public int CellIdx { get; set; }
}

/// <summary>发布后的资源定义领域模型（映射 resource_definition）</summary>
public sealed class SiteResourceModel
{
    public string SiteId { get; set; } = "";
    public long BuildId { get; set; }
    public int Layer { get; set; }
    public int ResourceId { get; set; }
    public byte ResourceKind { get; set; }
    public string Name { get; set; } = "";
    public string Policy { get; set; } = "";
    public int Capacity { get; set; }
    public string CellsJson { get; set; } = "[]";
    public string? ParamsJson { get; set; }
}
