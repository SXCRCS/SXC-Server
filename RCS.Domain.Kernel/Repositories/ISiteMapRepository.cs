namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// shk：场地地图仓储（线 C）：把业务库的格表（WCS_CELL）与字典（sys_dict_data）按 SiteMapOptions 的规则转换成内核多层地图，
/// shk：校验后按 build_id 发布到 v0.4 静态定义表（site_config、cell、lane、lane_cell、resource_definition），并能按版本重新加载。
/// shk：内容不变沿用原 build_id，变了 build_id + 1（旧版本保留，活动路线引用的版本不删）【迁移方案§2.3.9 / §2.3.10】
/// </summary>
public interface ISiteMapRepository {
    /// <summary>shk：从业务库生成地图并发布；校验不通过（方向码与车型规则不一致、提升机口与充电位重叠、提升机少于两层等）抛 InvalidOperationException，不发布</summary>
    Task<SitePublication> PublishAsync(SiteMapOptions options, string createdBy);

    /// <summary>shk：加载已发布的地图（buildId 为空 = 最新版本）；没有发布过返回 null</summary>
    Task<SitePublication?> LoadAsync(long? buildId = null);

    /// <summary>
    /// shk：线 D：读业务库格表的实测坐标（WCS_CELL.x_seer / y_seer，毫米），键为格码。车辆适配器按"起终点 seer 差"填任务帧的行驶距离；
    /// shk：作用逻辑：v0.4 静态定义表没有毫米坐标列，本线不改表，直接读 WCS_CELL 当前值（与已发布地图按格码对应，地图上没有的格码由调用方忽略并告警）【迁移方案§2.3.11 D-6】
    /// </summary>
    Task<IReadOnlyDictionary<string, CellSeer>> LoadSeerAsync() => Task.FromResult<IReadOnlyDictionary<string, CellSeer>>(new Dictionary<string, CellSeer>());

    /// <summary>
    /// shk：读旧字典（sys_dict_data）里指定键的当前值（键 → value，没有的键不返回）；作用逻辑：Active 组装时取一次旧阈值（如充电触发线），不在运行期反复读字典【迁移方案§2.3.12 E-3】
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> LoadDictAsync(IEnumerable<string> codes) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
}

/// <summary>shk：一个格的实测坐标（毫米，WCS_CELL.x_seer / y_seer；0 = 未测，由距离表插值兜底）【迁移方案§2.3.11 D-6】</summary>
public readonly record struct CellSeer(int XMm, int YMm);

/// <summary>shk：一次发布 / 加载的结果：地图版本、配置版本、内核地图、格码对照、是否沿用了已有版本、发布时的告警（如字典里有地图上不存在的格码）</summary>
public sealed record SitePublication(long BuildId, long ConfigVersion, SiteMap Map, CellCodeIndex Codes, bool Reused, IReadOnlyList<string> Warnings);

/// <summary>
/// shk：格码对照：业务格码（如 01-06-02）↔ 内核全局格号。线 D 的 curBarcode、线 E 的业务库位都经它换算，不自己拼算【迁移方案§2.3.10】
/// </summary>
public sealed class CellCodeIndex {
    private readonly Dictionary<string, int> _byCode;
    private readonly Dictionary<int, string> _byCell;

    public CellCodeIndex(IEnumerable<(string Code, int Cell)> pairs) {
        _byCode = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _byCell = new Dictionary<int, string>();
        foreach (var (code, cell) in pairs) {
            if (!_byCode.TryAdd(code, cell)) throw new InvalidOperationException($"格码 {code} 重复");
            _byCell[cell] = code;
        }
    }

    public int Count => _byCode.Count;
    public bool TryGetCell(string code, out int cell) => _byCode.TryGetValue(code.Trim(), out cell);
    public int CellOf(string code) => TryGetCell(code, out int c) ? c : throw new KeyNotFoundException($"地图上没有格码 {code}");
    public string? CodeOf(int cell) => _byCell.TryGetValue(cell, out var c) ? c : null;
}

/// <summary>
/// shk：地图转换与场地规则配置（对应 appsettings 的 Kernel:Map 节）。用户要求：不写死任何位置数据，都做成配置项以适配不同地图。
/// shk：格类型码对应 WCS_CELL.cell_type / double_fork 的含义；*Dicts 是 sys_dict_data.code（字典名称），格列表在 value 里用 ; 或 , 分隔【迁移方案§2.3.9】
/// </summary>
public sealed class SiteMapOptions {
    /// <summary>shk：货位的 cell_type（转为内核 Cell：只能沿 Y 向进出、穿行）</summary>
    public int StorageCellType { get; set; } = 1;
    /// <summary>shk：轨道的 cell_type（母轨 / 子轨）</summary>
    public int TrackCellType { get; set; } = 10;
    /// <summary>shk：禁用格的 cell_type（转为 Wall）</summary>
    public int DisabledCellType { get; set; } = -1;
    /// <summary>shk：子轨的 double_fork 值（子轨且方向码不含 L/R → 内核 Lane，Y 向）</summary>
    public int SubTrackFork { get; set; } = 1;

    /// <summary>shk：禁停格来源字典（不能作段尾 / 临时停点；任务终点不受影响）</summary>
    public List<string> NoStopDicts { get; set; } = new();
    /// <summary>shk：关键格来源字典（空闲车不长期停）</summary>
    public List<string> KeyCellDicts { get; set; } = new();
    /// <summary>shk：充电位来源字典</summary>
    public List<string> ChargerDicts { get; set; } = new();
    /// <summary>shk：载货禁入 / 载货禁停来源字典（可空）</summary>
    public List<string> LoadedNoEntryDicts { get; set; } = new();
    public List<string> LoadedNoStopDicts { get; set; } = new();
    /// <summary>shk：原样存进 site_config 的其它字典（避让点、安全区、阈值等，线 E 绑定到策略）</summary>
    public List<string> PolicyDicts { get; set; } = new();

    /// <summary>shk：提升机清单（位置 X-Y、服务层、耗时、能否载载货车）；没配 = 没有跨层能力</summary>
    public List<LiftOptions> Lifts { get; set; } = new();

    /// <summary>shk：拍长（毫秒）</summary>
    public double TickMs { get; set; } = 1000;
}

/// <summary>
/// shk：一台提升机：编号、显示码、位置（WCS_CELL 的 f_x / f_y）、服务层（空 = 该位置存在的全部层）、每层升降秒数、固定耗时、能否载载货车。
/// shk：用户确认（2026-12-07）：载货车不能乘（CarriesLoaded 默认 false）；提升机能载货或载车但不能同时（载货占用由提升机适配器登记）【迁移方案§2.3.10】
/// </summary>
public sealed class LiftOptions {
    public int Id { get; set; }
    public string Code { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    public List<int>? Layers { get; set; }
    public double SecPerLayer { get; set; }
    public double FixedSec { get; set; }
    public bool CarriesLoaded { get; set; }
}
