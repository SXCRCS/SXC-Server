using Dapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using static Kean.Infrastructure.Repository.Kernel.KernelStoreMapping;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：场地地图仓储（ISiteMapRepository，线 C）：WCS_CELL + sys_dict_data →（按 SiteMapOptions 配置的规则）内核多层地图 → 校验 → 按 build_id 发布到
    /// shk：site_config / cell / lane / lane_cell / resource_definition（一个事务）；内容哈希不变沿用原版本。加载时从已发布的表重建地图与格码对照。
    /// shk：转换规则（迁移方案 §2.3.9 第二节）：禁用 → Wall；货位（方向码非 RLUD）→ Cell；子轨（方向码不含 L/R）→ Lane(Y 向)；其余轨道 → Road；
    /// shk：充电位字典里的货位 → Charger；轴：X 向 = Main（母轨）、Y 向 = Cross（子轨 / 货位）。所有位置数据都来自库与配置，代码不写死【迁移方案§2.3.9 / §2.3.10】
    /// </summary>
    public sealed class SiteMapRepository(IServiceScopeFactory scopes, KernelOptions options) : ISiteMapRepository
    {
        private readonly string _site = options.SiteId;
        private readonly int _timeoutSec = Math.Max(30, (options.StoreTimeoutMs + 999) / 1000);
        private const int SchemaVersion = 1;

        // ==================== 读业务库用的行 ====================

        private sealed class WcsCellRow
        {
            public string cell_code { get; set; }
            public int? f_z { get; set; }
            public int? f_x { get; set; }
            public int? f_y { get; set; }
            public int? cell_type { get; set; }
            public int? double_fork { get; set; }
            public string GroupDirection { get; set; }
            public string group_cell { get; set; }
        }

        private sealed class DictRow
        {
            public string code { get; set; }
            public string value { get; set; }
        }

        /// <summary>shk：转换结果（纯计算，不碰库）：地图、格码对照、发布行、告警、内容哈希</summary>
        internal sealed record Built(SiteMap Map, List<(string Code, int Cell)> Codes, List<cell> CellRows, List<(Lane Lane, List<int> Local)> Lanes,
                                     List<resource_definition> Resources, string LayersJson, string RulesJson, byte[] Hash, List<string> Warnings);

        private async Task<T> Tx<T>(Func<IDbConnection, IDbTransaction, Task<T>> body)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
            try
            {
                var ctx = db.Context;
                var r = await body(ctx.Connection, ctx.Transaction).ConfigureAwait(false);
                db.Save();
                return r;
            }
            catch
            {
                db.Flush();
                throw;
            }
        }

        private CommandDefinition Cmd(string sql, object p, IDbTransaction tx) => new(sql, Args(p), tx, _timeoutSec);

        // ==================== 发布 ====================

        /// <summary>
        /// shk：读业务库 → 转换 → 校验 → 与最近一次发布比哈希：相同沿用，不同 build_id / config_version 各加一并写入全部静态定义（一个事务；site_config 行锁串行）【迁移方案§2.3.9】
        /// </summary>
        public Task<SitePublication> PublishAsync(SiteMapOptions opt, string createdBy) => Tx(async (cn, tx) =>
        {
            var cells = (await cn.QueryAsync<WcsCellRow>(Cmd(
                "SELECT cell_code, f_z, f_x, f_y, cell_type, double_fork, GroupDirection, group_cell FROM dbo.WCS_CELL WHERE ISNULL(is_delete, 0) = 0", null, tx))
                .ConfigureAwait(false)).ToList();
            var dicts = (await cn.QueryAsync<DictRow>(Cmd("SELECT code, value FROM dbo.sys_dict_data", null, tx)).ConfigureAwait(false)).ToList();
            var b = Build(cells, dicts, opt);
            var latest = (await cn.QueryAsync<site_config>(Cmd(
                "SELECT TOP 1 * FROM dbo.site_config WITH (UPDLOCK, HOLDLOCK) WHERE site_id = @s ORDER BY config_version DESC", new { s = _site }, tx))
                .ConfigureAwait(false)).FirstOrDefault();
            if (latest != null && latest.content_hash.AsSpan().SequenceEqual(b.Hash))
                return new SitePublication(latest.build_id, latest.config_version, b.Map with { BuildId = latest.build_id },
                                           new CellCodeIndex(b.Codes), true, b.Warnings);

            long build = (latest?.build_id ?? 0) + 1, ver = (latest?.config_version ?? 0) + 1;
            var now = DateTime.UtcNow;
            await cn.ExecuteAsync(Cmd(@"INSERT INTO dbo.site_config (site_id, config_version, build_id, schema_version, width, height, tick_ms,
                kernel_params_json, evasion_params_json, layers_json, site_rules_json, content_hash, published_at_utc, created_by)
                VALUES (@site_id, @config_version, @build_id, @schema_version, @width, @height, @tick_ms, @kernel_params_json, @evasion_params_json,
                @layers_json, @site_rules_json, @content_hash, @published_at_utc, @created_by)",
                new site_config
                {
                    site_id = _site, config_version = ver, build_id = build, schema_version = SchemaVersion, width = b.Map.Width, height = b.Map.Height,
                    tick_ms = (decimal)b.Map.TickMs, kernel_params_json = "{}", evasion_params_json = "{}", layers_json = b.LayersJson,
                    site_rules_json = b.RulesJson, content_hash = b.Hash, published_at_utc = now, created_by = createdBy ?? "",
                }, tx)).ConfigureAwait(false);
            foreach (var c in b.CellRows) { c.site_id = _site; c.build_id = build; }
            await cn.ExecuteAsync(new CommandDefinition(@"INSERT INTO dbo.cell (site_id, build_id, layer, cell_idx, x, y, cell_code, cell_type, default_axis,
                scarcity_weight, no_stop, key_cell, group_code, loaded_no_entry, loaded_no_stop)
                VALUES (@site_id, @build_id, @layer, @cell_idx, @x, @y, @cell_code, @cell_type, @default_axis, @scarcity_weight, @no_stop, @key_cell, @group_code,
                @loaded_no_entry, @loaded_no_stop)", b.CellRows, tx, _timeoutSec)).ConfigureAwait(false);
            foreach (var (lane, local) in b.Lanes)
            {
                await cn.ExecuteAsync(Cmd(@"INSERT INTO dbo.lane (site_id, build_id, layer, lane_id, axis, allowed_directions, dead_end)
                    VALUES (@s, @b, @l, @id, @axis, @dir, @dead)",
                    new { s = _site, b = build, l = lane.Layer, id = lane.LaneId, axis = (byte)lane.Axis, dir = (byte)lane.AllowedDirections, dead = lane.DeadEnd }, tx))
                    .ConfigureAwait(false);
                await cn.ExecuteAsync(new CommandDefinition(@"INSERT INTO dbo.lane_cell (site_id, build_id, layer, lane_id, seq, cell_idx)
                    VALUES (@site_id, @build_id, @layer, @lane_id, @seq, @cell_idx)",
                    local.Select((c, i) => new lane_cell { site_id = _site, build_id = build, layer = lane.Layer, lane_id = lane.LaneId, seq = i, cell_idx = c }).ToList(),
                    tx, _timeoutSec)).ConfigureAwait(false);
            }
            foreach (var r in b.Resources) { r.site_id = _site; r.build_id = build; }
            await cn.ExecuteAsync(new CommandDefinition(@"INSERT INTO dbo.resource_definition (site_id, build_id, layer, resource_id, resource_kind, name, policy,
                capacity, cells_json, params_json) VALUES (@site_id, @build_id, @layer, @resource_id, @resource_kind, @name, @policy, @capacity, @cells_json, @params_json)",
                b.Resources, tx, _timeoutSec)).ConfigureAwait(false);
            return new SitePublication(build, ver, b.Map with { BuildId = build }, new CellCodeIndex(b.Codes), false, b.Warnings);
        });

        /// <summary>
        /// shk：转换与校验（纯函数）。校验不通过抛 InvalidOperationException，不发布：
        /// shk：① 方向码推出的可通行边必须与车型规则推出的边逐条一致；② 提升机口不能是充电位；③ 提升机至少服务两层且各层出入口存在；④ 提升机编号不重复【迁移方案§2.3.9】
        /// </summary>
        private static Built Build(List<WcsCellRow> cells, List<DictRow> dicts, SiteMapOptions opt) =>
            BuildCore(cells.Where(c => c.f_z != null && c.f_x != null && c.f_y != null)
                           .Select(c => new WcsCellRowView(c.cell_code?.Trim() ?? "", c.f_z!.Value, c.f_x!.Value, c.f_y!.Value, c.cell_type ?? opt.DisabledCellType,
                                                           c.double_fork, (c.GroupDirection ?? "").Trim().ToUpperInvariant(), c.group_cell)).ToList(),
                      dicts.Where(d => d.code != null).Select(d => (d.code.Trim(), d.value ?? "")).ToList(), opt);

        private static Built BuildCore(IReadOnlyList<WcsCellRowView> cells, IReadOnlyList<(string Code, string Value)> dicts, SiteMapOptions opt)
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

            // shk：字典 → 格集合（字典按 code 名称取，value 里格码用 ; 或 , 分隔；地图上没有的格码记告警）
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

            // shk：格类型
            CellType TypeOf(WcsCellRowView c)
            {
                if (c.Type == opt.DisabledCellType) return CellType.Wall;
                if (c.Type == opt.StorageCellType)
                {
                    if (c.Dir == "RLUD") return CellType.Road;
                    return chargers.Contains(c) ? CellType.Charger : CellType.Cell;
                }
                if (c.Type == opt.TrackCellType)
                    return c.Fork == opt.SubTrackFork && !c.Dir.Contains('L') && !c.Dir.Contains('R') ? CellType.Lane : CellType.Road;
                warnings.Add($"格 {c.Code} 的 cell_type {c.Type} 不在配置里，按禁用处理");
                return CellType.Wall;
            }
            foreach (var c in chargers.Where(c => c.Type != opt.StorageCellType || c.Dir == "RLUD"))
                warnings.Add($"充电位 {c.Code} 不是货位型格，未转为充电位");

            var metas = new CellMeta[size * layers.Count];
            for (int k = 0; k < layers.Count; k++)
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        metas[k * size + y * w + x] = new CellMeta(k * size + y * w + x, x, y, CellType.Wall);
            var types = new Dictionary<WcsCellRowView, CellType>();
            var rows = new List<cell>();
            foreach (var c in cells)
            {
                var t = TypeOf(c);
                types[c] = t;
                int g = G(c.Z, c.X, c.Y);
                TravelAxis? axis = t switch { CellType.Wall => null, CellType.Road => TravelAxis.Main, _ => TravelAxis.Cross };
                metas[g] = new CellMeta(g, c.X - 1, c.Y - 1, t, axis, 1.0, noStop.Contains(c), loadedNoEntry.Contains(c), loadedNoStop.Contains(c));
                rows.Add(new cell
                {
                    layer = c.Z, cell_idx = (c.Y - 1) * w + (c.X - 1), x = c.X - 1, y = c.Y - 1, cell_code = c.Code.Length > 32 ? c.Code[..32] : c.Code,
                    cell_type = (byte)t, default_axis = axis is TravelAxis a ? (byte)a : null, scarcity_weight = 1.0, no_stop = noStop.Contains(c),
                    key_cell = keyCells.Contains(c), group_code = c.Group is { Length: > 32 } gc ? gc[..32] : c.Group,
                    loaded_no_entry = loadedNoEntry.Contains(c), loaded_no_stop = loadedNoStop.Contains(c),
                });
            }

            // shk：提升机（全部来自配置）
            var lifts = new List<FacilityResource>();
            var resources = new List<resource_definition>();
            foreach (var lo in opt.Lifts)
            {
                if (lifts.Any(l => l.Id == lo.Id)) throw new InvalidOperationException($"提升机编号 {lo.Id} 重复");
                var served = new List<CellRef>();
                foreach (int z in lo.Layers ?? layers)
                {
                    if (!byPos.TryGetValue((z, lo.X, lo.Y), out var c) || types[c] == CellType.Wall)
                    {
                        if (lo.Layers != null) throw new InvalidOperationException($"提升机 {lo.Code} 在第 {z} 层的位置 X{lo.X}-Y{lo.Y} 不存在或已禁用");
                        continue;
                    }
                    if (types[c] == CellType.Charger) throw new InvalidOperationException($"提升机 {lo.Code} 的出入口 {c.Code} 同时是充电位，配置冲突，拒绝发布");
                    served.Add(new CellRef(z, (c.Y - 1) * w + (c.X - 1)));
                }
                if (served.Count < 2) throw new InvalidOperationException($"提升机 {lo.Code} 只在 {served.Count} 层有出入口，至少要两层");
                lifts.Add(new FacilityResource(ResourceKind.Lift, lo.Id, lo.Code, served, lo.SecPerLayer, lo.FixedSec, lo.CarriesLoaded));
                resources.Add(new resource_definition
                {
                    layer = -1, resource_id = lo.Id, resource_kind = (byte)ResourceKind.Lift, name = lo.Code, policy = "Exclusive", capacity = 1,
                    cells_json = JsonSerializer.Serialize(served.Select(s => new { layer = s.Layer, cell_idx = s.CellIdx })),
                    params_json = JsonSerializer.Serialize(new { secPerLayer = lo.SecPerLayer, fixedSec = lo.FixedSec, carriesLoaded = lo.CarriesLoaded }),
                });
            }
            foreach (var c in cells.Where(c => types[c] == CellType.Charger))
                resources.Add(new resource_definition
                {
                    layer = c.Z, resource_id = G(c.Z, c.X, c.Y), resource_kind = (byte)ResourceKind.ChargingPoint, name = $"CP-{c.Code}", policy = "Exclusive",
                    capacity = 1, cells_json = JsonSerializer.Serialize(new[] { new { layer = c.Z, cell_idx = (c.Y - 1) * w + (c.X - 1) } }), params_json = null,
                });

            // shk：巷道（用户确认 C-4）：每层每列连续的货位 / 子轨 / 充电位竖段；两头都接 Road = 普通巷道，只一头接 Road = 尽头巷道（执行期独占），都不接的不建
            var lanes = new List<(Lane, List<int>)>();
            int laneId = 0;
            for (int k = 0; k < layers.Count; k++)
                for (int x = 0; x < w; x++)
                {
                    int y = 0;
                    while (y < h)
                    {
                        bool InRun(int yy) => yy >= 0 && yy < h && metas[k * size + yy * w + x].Type is CellType.Cell or CellType.Lane or CellType.Charger;
                        if (!InRun(y)) { y++; continue; }
                        int y0 = y;
                        while (InRun(y + 1)) y++;
                        int ends = (y0 > 0 && metas[k * size + (y0 - 1) * w + x].Type == CellType.Road ? 1 : 0)
                                 + (y < h - 1 && metas[k * size + (y + 1) * w + x].Type == CellType.Road ? 1 : 0);
                        if (ends > 0)
                        {
                            var local = Enumerable.Range(y0, y - y0 + 1).Select(yy => yy * w + x).ToList();
                            lanes.Add((new Lane(++laneId, layers[k], local.Select(l => k * size + l).ToList(), TravelAxis.Cross, DirectionMask.Both, DeadEnd: ends == 1), local));
                        }
                        y++;
                    }
                }

            var map = new SiteMap(w, h, metas, lanes.Select(l => l.Item1).ToList(), opt.TickMs, null, 0, layers[0],
                KeyCells: cells.Where(keyCells.Contains).Select(c => G(c.Z, c.X, c.Y)).OrderBy(x => x).ToList(),
                Facilities: lifts, Layers: layers);

            // shk：校验①：库里方向码推出的边 = 车型规则推出的边（不经提升机），逐格逐方向
            var model = new FourWayModelAdapter();
            var mismatch = new List<string>();
            (int dx, int dy, char d, char r)[] dirs = { (0, -1, 'U', 'D'), (0, 1, 'D', 'U'), (-1, 0, 'L', 'R'), (1, 0, 'R', 'L') };
            foreach (var c in cells.Where(c => types[c] != CellType.Wall))
            {
                int g = G(c.Z, c.X, c.Y);
                var kernel = new HashSet<int>();
                foreach (TravelAxis axis in Enum.GetValues<TravelAxis>())
                    foreach (var o in model.Expand(map, new Pose(c.Z, g, axis), new MotionContext(axis, HeightState.Low, LoadState.Empty, true)))
                        if (o.Action.Kind != MoveKind.ChangeLayer) kernel.Add(o.Next.CellIdx);
                foreach (var (dx, dy, d, r) in dirs)
                {
                    if (!byPos.TryGetValue((c.Z, c.X + dx, c.Y + dy), out var n)) continue;
                    bool db = types[n] != CellType.Wall && c.Dir.Contains(d) && n.Dir.Contains(r);
                    if (db != kernel.Contains(G(n.Z, n.X, n.Y))) mismatch.Add($"{c.Code}→{n.Code}（库{(db ? "通" : "不通")}，车型规则{(db ? "不通" : "通")}）");
                }
            }
            if (mismatch.Count > 0)
                throw new InvalidOperationException($"方向码与车型规则不一致 {mismatch.Count} 处，拒绝发布：{string.Join("；", mismatch.Take(20))}");

            string layersJson = JsonSerializer.Serialize(layers);
            string rulesJson = JsonSerializer.Serialize(new
            {
                options = opt,
                dicts = opt.NoStopDicts.Concat(opt.KeyCellDicts).Concat(opt.ChargerDicts).Concat(opt.LoadedNoEntryDicts).Concat(opt.LoadedNoStopDicts)
                        .Concat(opt.PolicyDicts).Distinct().Where(dictByCode.ContainsKey).ToDictionary(n => n, n => dictByCode[n]),
            });
            var hash = Sha256(JsonSerializer.Serialize(new
            {
                w, h, layers, opt.TickMs, rulesJson,
                cells = rows.OrderBy(r => r.layer).ThenBy(r => r.cell_idx)
                            .Select(r => new { r.layer, r.cell_idx, r.cell_code, r.cell_type, r.default_axis, r.no_stop, r.key_cell, r.loaded_no_entry, r.loaded_no_stop, r.group_code }),
                lanes = lanes.Select(l => new { l.Item1.LaneId, l.Item1.Layer, l.Item1.DeadEnd, l.Item2 }),
                resources = resources.Select(r => new { r.layer, r.resource_id, r.resource_kind, r.name, r.cells_json, r.params_json }),
            }));
            var codes = cells.Where(c => c.Code.Length > 0).Select(c => (c.Code, G(c.Z, c.X, c.Y))).ToList();
            return new Built(map, codes, rows, lanes, resources, layersJson, rulesJson, hash, warnings);
        }

        // ==================== 实测坐标（线 D） ====================

        /// <summary>shk：读 WCS_CELL 的 x_seer / y_seer（毫米，空按 0），键为格码；只读查询，不改表【迁移方案§2.3.11 D-6】</summary>
        public Task<IReadOnlyDictionary<string, CellSeer>> LoadSeerAsync() => Tx(async (cn, tx) =>
        {
            var rows = await cn.QueryAsync<(string Code, int? X, int? Y)>(Cmd(
                "SELECT cell_code, x_seer, y_seer FROM dbo.WCS_CELL WHERE ISNULL(is_delete, 0) = 0 AND cell_code IS NOT NULL", null, tx)).ConfigureAwait(false);
            var d = new Dictionary<string, CellSeer>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows) d[r.Code.Trim()] = new CellSeer(r.X ?? 0, r.Y ?? 0);   // shk：格码重复时后者覆盖（地图发布已校验格码唯一）
            return (IReadOnlyDictionary<string, CellSeer>)d;
        });

        // ==================== 旧字典（线 E-3） ====================

        /// <summary>shk：读 sys_dict_data 指定键的值（同键多条取第一条，与旧 CommonOption.GetDictValue 一致：按 code 取、不看 status）；只读查询，整表读后内存筛（字典表很小）【迁移方案§2.3.12 E-3】</summary>
        public Task<IReadOnlyDictionary<string, string>> LoadDictAsync(IEnumerable<string> codes) => Tx(async (cn, tx) =>
        {
            var want = new HashSet<string>(codes.Where(c => !string.IsNullOrWhiteSpace(c)), StringComparer.Ordinal);
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            if (want.Count == 0) return (IReadOnlyDictionary<string, string>)d;
            var rows = await cn.QueryAsync<DictRow>(Cmd("SELECT code, value FROM dbo.sys_dict_data", null, tx)).ConfigureAwait(false);
            foreach (var r in rows)
                if (r.code != null && want.Contains(r.code) && !d.ContainsKey(r.code)) d[r.code] = r.value ?? "";
            return (IReadOnlyDictionary<string, string>)d;
        });

        // ==================== 加载 ====================

        /// <summary>shk：从已发布的静态定义重建地图（未发布的位置为 Wall）、巷道、关键格、提升机与格码对照【迁移方案§2.3.9】</summary>
        public Task<SitePublication> LoadAsync(long? buildId = null) => Tx(async (cn, tx) =>
        {
            var sc = (await cn.QueryAsync<site_config>(Cmd(buildId == null
                ? "SELECT TOP 1 * FROM dbo.site_config WHERE site_id = @s ORDER BY config_version DESC"
                : "SELECT TOP 1 * FROM dbo.site_config WHERE site_id = @s AND build_id = @b ORDER BY config_version DESC", new { s = _site, b = buildId ?? 0 }, tx))
                .ConfigureAwait(false)).FirstOrDefault();
            if (sc == null) return null;
            var p = new { s = _site, b = sc.build_id };
            var cellRows = (await cn.QueryAsync<cell>(Cmd("SELECT * FROM dbo.cell WHERE site_id = @s AND build_id = @b", p, tx)).ConfigureAwait(false)).ToList();
            var laneRows = (await cn.QueryAsync<lane>(Cmd("SELECT * FROM dbo.lane WHERE site_id = @s AND build_id = @b ORDER BY lane_id", p, tx)).ConfigureAwait(false)).ToList();
            var laneCells = (await cn.QueryAsync<lane_cell>(Cmd("SELECT * FROM dbo.lane_cell WHERE site_id = @s AND build_id = @b ORDER BY lane_id, seq", p, tx))
                .ConfigureAwait(false)).ToLookup(x => (x.layer, x.lane_id));
            var res = (await cn.QueryAsync<resource_definition>(Cmd("SELECT * FROM dbo.resource_definition WHERE site_id = @s AND build_id = @b", p, tx))
                .ConfigureAwait(false)).ToList();
            var layers = JsonSerializer.Deserialize<List<int>>(sc.layers_json);
            int w = sc.width, h = sc.height, size = w * h;
            int G(int layer, int local) => layers.IndexOf(layer) * size + local;
            var metas = new CellMeta[size * layers.Count];
            for (int i = 0; i < metas.Length; i++) metas[i] = new CellMeta(i, i % size % w, i % size / w, CellType.Wall);
            foreach (var r in cellRows)
            {
                int g = G(r.layer, r.cell_idx);
                metas[g] = new CellMeta(g, r.x, r.y, (CellType)r.cell_type, r.default_axis is byte a ? (TravelAxis)a : null, r.scarcity_weight, r.no_stop,
                                        r.loaded_no_entry, r.loaded_no_stop);
            }
            var lanes = laneRows.Select(l => new Lane(l.lane_id, l.layer, laneCells[(l.layer, l.lane_id)].Select(x => G(x.layer, x.cell_idx)).ToList(),
                                                      (TravelAxis)l.axis, (DirectionMask)l.allowed_directions, l.dead_end)).ToList();
            var lifts = res.Where(r => r.resource_kind == (byte)ResourceKind.Lift).OrderBy(r => r.resource_id).Select(r =>
            {
                using var cj = JsonDocument.Parse(r.cells_json);
                using var pj = JsonDocument.Parse(r.params_json ?? "{}");
                var cellsRef = cj.RootElement.EnumerateArray().Select(e => new CellRef(e.GetProperty("layer").GetInt32(), e.GetProperty("cell_idx").GetInt32())).ToList();
                double Num(string n) => pj.RootElement.TryGetProperty(n, out var v) ? v.GetDouble() : 0;
                bool loaded = pj.RootElement.TryGetProperty("carriesLoaded", out var cl) && cl.GetBoolean();
                return new FacilityResource(ResourceKind.Lift, r.resource_id, r.name, cellsRef, Num("secPerLayer"), Num("fixedSec"), loaded);
            }).ToList();
            var map = new SiteMap(w, h, metas, lanes, (double)sc.tick_ms, null, sc.build_id, layers[0],
                KeyCells: cellRows.Where(r => r.key_cell).Select(r => G(r.layer, r.cell_idx)).OrderBy(x => x).ToList(),
                Facilities: lifts, Layers: layers);
            var codes = cellRows.Select(r => (r.cell_code, G(r.layer, r.cell_idx))).ToList();
            return new SitePublication(sc.build_id, sc.config_version, map, new CellCodeIndex(codes), true, Array.Empty<string>());
        });
    }

    /// <summary>shk：转换用的格行（已去空格、方向码大写；Z / X / Y 为 WCS_CELL 的 f_z / f_x / f_y）【迁移方案§2.3.9】</summary>
    internal sealed record WcsCellRowView(string Code, int Z, int X, int Y, int Type, int? Fork, string Dir, string Group);
}
