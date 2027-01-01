using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.Legacy;

/// <summary>
/// 旧业务字典（sys_dict_data）到内核策略配置的适配器契约：
/// 将历史中文键名（如“不分配任务的电量”、“允许换层电量”、“X层自由避让点”）隔离在 Legacy 防腐层内。
/// </summary>
public interface ILegacyDictConfigAdapter
{
    /// <summary>地图发布配置：格类型码 / 拍长沿用 appsettings 的 Kernel:Map，地图字典名按旧字典固定填入，提升机清单由 T_DEVICE_MAIN 的提升机设备生成</summary>
    Task<SiteMapOptions> BuildSiteMapOptionsAsync(SiteMapOptions baseline);
    Task<ChargingConfig> BuildChargingConfigAsync(ChargingConfig baseline);
    Task<LayerConfig> BuildLayerConfigAsync(LayerConfig baseline, SiteMap map, CellCodeIndex codes);
}

/// <summary>
/// 旧业务字典到内核充电 / 层均衡策略配置的适配器实现。
/// </summary>
public sealed class LegacyDictConfigAdapter(
    ISiteMapService maps,
    KernelOptions options,
    ILogger<LegacyDictConfigAdapter> logger
) : ILegacyDictConfigAdapter
{
    // 提升机耗时 / 能否载载货车：T_DEVICE_MAIN 里没有这几项，先用固定值（耗时待现场标定；载货车不能乘，用户 2026-12-07 确认）
    private const double LiftSecPerLayer = 5;
    private const double LiftFixedSec = 10;
    private const bool LiftCarriesLoaded = false;

    public async Task<SiteMapOptions> BuildSiteMapOptionsAsync(SiteMapOptions baseline)
    {
        return new SiteMapOptions
        {
            StorageCellType = baseline.StorageCellType,
            TrackCellType = baseline.TrackCellType,
            DisabledCellType = baseline.DisabledCellType,
            SubTrackFork = baseline.SubTrackFork,
            TickMs = baseline.TickMs,
            NoStopDicts = new() { "直角节点", "固定起点", "主轨固定起点", "层间线固定起点", "不能停车" },
            KeyCellDicts = new() { "出库物流线", "入库物流线", "回库物流线", "安全门站台" },
            ChargerDicts = new() { "AllChargingPositions" },
            LoadedNoEntryDicts = new() { "载货不能通行" },
            LoadedNoStopDicts = new(),
            EmptyNoEntryDicts = new() { "空载不能通行", "空载轨道的其他车也不能通行" },
            PolicyDicts = new()
            {
                "一层自由避让点", "二层自由避让点", "三层自由避让点", "四层自由避让点", "五层自由避让点", "六层自由避让点",
                "七层自由避让点", "八层自由避让点", "九层自由避让点", "十层自由避让点", "十一层自由避让点", "小黑屋1", "小黑屋2", "小黑屋3", "1层安全区", "2层安全区", "3层安全区",
                "不分配任务的电量", "完全不分配任务的电量", "空闲车电量", "允许换层电量", "MaxVehiclesPerLayer", "MaxVehiclesPerLayerInScarce",
                "HighLoadThreshold", "LowLoadThreshold", "CriticalTaskThreshold", "PeakTaskLimit", "MinIdleVehiclesOnTaskLayer", "reservedVehicleLayer",
                "每层入库口最大车辆数", "出库最大等待百分比", "空车权重增加",
            },
            Lifts = await BuildLiftsAsync().ConfigureAwait(false),
        };
    }

    /// <summary>
    /// T_DEVICE_MAIN 的提升机设备 → 内核提升机清单：DEVICE_PARAMS 的 coord{层} 是该层出入口格码（WCS_CELL.cell_code，层-X-Y），
    /// 由它反推服务层与 X-Y（各层 X-Y 必须相同）；参数解析不了、不足两层的跳过并告警。停用的留在清单里、标成停用：它的轿厢格还是井道，不能当普通轨道开进去。
    /// 编号 = 按设备号升序排第几台，跳过的也占着号：换层记录按编号记，停用、改好参数以后别的提升机编号都不变（资源号不与充电位全局格号混用）
    /// </summary>
    private async Task<List<LiftOptions>> BuildLiftsAsync()
    {
        var lifts = new List<LiftOptions>();
        var devices = await maps.LoadLiftDevicesAsync().ConfigureAwait(false);
        int no = 0;
        foreach (var d in devices.OrderBy(d => int.TryParse(d.DeviceId, out var n) ? n : int.MaxValue).ThenBy(d => d.DeviceId))
        {
            no++;
            var id = d.DeviceId?.Trim();
            if (!int.TryParse(id, out var deviceId) || deviceId <= 0)
            {
                logger.LogWarning(DomainParameter.LogEventId, "提升机设备号 {DeviceId} 不是正整数，跳过。", id);
                continue;
            }
            if (!d.Enabled) logger.LogWarning(DomainParameter.LogEventId, "提升机 {DeviceId} 在 T_DEVICE_MAIN 已停用（DEVICE_FLAG = 0），不派车去乘。", deviceId);
            var coords = new SortedDictionary<int, (int X, int Y)>();
            var conveyors = new Dictionary<int, string>();   // 层 → 层间线设备号（conveyor{层}），用来取层间线格
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(d.Params) ? "{}" : d.Params);
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Name.StartsWith("conveyor", StringComparison.OrdinalIgnoreCase) && int.TryParse(p.Name.AsSpan(8), out var cl))
                    {
                        var cv = (p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : p.Value.ToString())?.Trim();
                        if (!string.IsNullOrEmpty(cv)) conveyors[cl] = cv;
                        continue;
                    }
                    if (!p.Name.StartsWith("coord", StringComparison.OrdinalIgnoreCase) || !int.TryParse(p.Name.AsSpan(5), out var layer)) continue;
                    var parts = (p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : p.Value.ToString())?.Split('-') ?? [];
                    if (parts.Length == 3 && int.TryParse(parts[0], out var z) && int.TryParse(parts[1], out var x) && int.TryParse(parts[2], out var y) && z == layer)
                        coords[layer] = (x, y);
                    else
                        logger.LogWarning(DomainParameter.LogEventId, "提升机 {DeviceId} 的 {Key} = {Value} 不是“层-X-Y”格码或层号对不上，忽略这一层。", deviceId, p.Name, p.Value.ToString());
                }
            }
            catch (System.Text.Json.JsonException ex)
            {
                logger.LogWarning(DomainParameter.LogEventId, ex, "提升机 {DeviceId} 的 DEVICE_PARAMS 不是合法 JSON，跳过。", deviceId);
                continue;
            }
            if (coords.Count < 2)
            {
                logger.LogWarning(DomainParameter.LogEventId, "提升机 {DeviceId} 只有 {Count} 层 coord，至少要两层，不参与换层。", deviceId, coords.Count);
                continue;
            }
            var pos = coords.Values.First();
            if (coords.Values.Any(c => c != pos))
            {
                logger.LogWarning(DomainParameter.LogEventId, "提升机 {DeviceId} 各层 coord 的 X-Y 不一致（{Coords}），不参与换层。",
                    deviceId, string.Join(';', coords.Select(c => $"{c.Key}:{c.Value.X}-{c.Value.Y}")));
                continue;
            }
            lifts.Add(new LiftOptions
            {
                Id = no,
                Code = $"LIFT-{deviceId}",
                X = pos.X,
                Y = pos.Y,
                Layers = coords.Keys.ToList(),
                SecPerLayer = LiftSecPerLayer,
                FixedSec = LiftFixedSec,
                CarriesLoaded = LiftCarriesLoaded,
                DeviceId = deviceId,
                Disabled = !d.Enabled,
                Approach = await BuildApproachAsync(deviceId, coords.Keys, conveyors).ConfigureAwait(false),
            });
        }
        logger.LogInformation(DomainParameter.LogEventId, "内核提升机清单（T_DEVICE_MAIN）：{Count} 台 {Lifts}。", lifts.Count,
            string.Join(", ", lifts.Select(l => $"{l.Id}={l.Code}{(l.Disabled ? "（停用）" : "")}@X{l.X}-Y{l.Y} 层[{string.Join(',', l.Layers!)}]")));
        return lifts;
    }

    /// <summary>
    /// 提升机各层层间线格：conveyor{层} 设备（T_DEVICE_MAIN）参数的 pickCoordinate（取货格，列-03）和 dropCoordinate（放货格，列-02），
    /// 格码"层-X-Y"、层号要与本层一致；取不到的层只告警（那一层车停在层间线时会被当成已离开）
    /// </summary>
    private async Task<List<LiftApproachCell>> BuildApproachAsync(int liftDeviceId, IEnumerable<int> layers, IReadOnlyDictionary<int, string> conveyors)
    {
        var result = new List<LiftApproachCell>();
        var devices = (await maps.LoadDevicesAsync(conveyors.Values.Distinct().ToList()).ConfigureAwait(false))
            .Where(x => x.DeviceId != null).GroupBy(x => x.DeviceId!.Trim()).ToDictionary(g => g.Key, g => g.First());
        foreach (var layer in layers)
        {
            if (!conveyors.TryGetValue(layer, out var conveyor) || !devices.TryGetValue(conveyor, out var dev))
            {
                logger.LogWarning(DomainParameter.LogEventId, "提升机 {DeviceId}：第 {Layer} 层的 conveyor{Layer} 没配或 T_DEVICE_MAIN 里找不到，这一层没有层间线格。", liftDeviceId, layer, layer);
                continue;
            }
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(dev.Params) ? "{}" : dev.Params);
                foreach (var key in new[] { "pickCoordinate", "dropCoordinate" })
                {
                    var parts = doc.RootElement.TryGetProperty(key, out var v) ? (v.ToString() ?? "").Split('-') : [];
                    if (parts.Length == 3 && int.TryParse(parts[0], out var z) && int.TryParse(parts[1], out var x) && int.TryParse(parts[2], out var y) && z == layer)
                        result.Add(new LiftApproachCell(layer, x, y));
                    else
                        logger.LogWarning(DomainParameter.LogEventId, "提升机 {DeviceId}：层间线设备 {Conveyor} 的 {Key} 不是本层“层-X-Y”格码，忽略。", liftDeviceId, conveyor, key);
                }
            }
            catch (System.Text.Json.JsonException ex)
            {
                logger.LogWarning(DomainParameter.LogEventId, ex, "提升机 {DeviceId}：层间线设备 {Conveyor} 的 DEVICE_PARAMS 不是合法 JSON。", liftDeviceId, conveyor);
            }
        }
        return result;
    }

    public async Task<ChargingConfig> BuildChargingConfigAsync(ChargingConfig baseline)
    {
        var c = options.Charging;
        double threshold = 30;
        if (c.ChargeThreshold is double t) threshold = t;
        else if (!string.IsNullOrWhiteSpace(c.ChargeThresholdDict))
        {
            var dict = await maps.LoadDictAsync(new[] { c.ChargeThresholdDict }).ConfigureAwait(false);
            if (dict.TryGetValue(c.ChargeThresholdDict, out var v) && double.TryParse(v?.Trim(), out var d)) threshold = d;
            else logger.LogWarning(DomainParameter.LogEventId, "旧字典 {Key} 没有有效值，充电触发线按 30%。", c.ChargeThresholdDict);
        }
        return baseline with
        {
            Enabled = c.Enabled, ChargeThreshold = threshold, ResumeThreshold = c.ResumeThreshold, MaxQueueLength = c.MaxQueueLength,
            EffectiveCapacityWh = c.EffectiveCapacityWh, ReserveWh = c.ReserveWh, SafetyFactor = c.SafetyFactor,
            MaxTelemetryAgeSec = c.MaxTelemetryAgeSec, CooldownTicks = c.CooldownTicks,
            ShutdownSoc = c.ShutdownSoc, ProtectSoc = c.ProtectSoc, WorkSoc = c.WorkSoc, SameLayerOnlySoc = c.SameLayerOnlySoc,
            CrossLayerCharge = c.CrossLayerCharge, LeaveWhenFull = c.LeaveWhenFull, RechargeBelowSoc = c.RechargeBelowSoc,
            IdleWaitLowSec = c.IdleWaitLowSec, IdleWaitHighSec = c.IdleWaitHighSec, ForceFullEvery = c.ForceFullEvery,
            EvalPeriodSeconds = c.EvalPeriodSeconds,
            SwapUrgentSoc = c.SwapUrgentSoc, SwapSoc = c.SwapSoc, SwapMinMinutes = c.SwapMinMinutes,
        };
    }

    /// <summary>
    /// 某层自由避让点的字典名：一层自由避让点 … 十层自由避让点、十一层自由避让点 … 十九层自由避让点；超出 1~19 层没有对应的名字
    /// </summary>
    public static string? ParkingDictName(int layer) => layer switch
    {
        >= 1 and <= 10 => $"{"一二三四五六七八九十"[layer - 1]}层自由避让点",
        > 10 and < 20 => $"十{"一二三四五六七八九"[layer - 11]}层自由避让点",
        _ => null,
    };

    public async Task<LayerConfig> BuildLayerConfigAsync(LayerConfig baseline, SiteMap map, CellCodeIndex codes)
    {
        var layers = map.Layers is { Count: > 0 } ls ? ls.ToList() : new List<int> { map.Layer };
        var keys = new List<string>
        {
            "允许换层电量", "MaxVehiclesPerLayer", "reservedVehicleLayer",
        };
        foreach (var ly in layers) if (ParkingDictName(ly) is { } pk) keys.Add(pk);
        var dict = await maps.LoadDictAsync(keys).ConfigureAwait(false);
        string? Raw(string key) => dict.TryGetValue(key, out var rv) && !string.IsNullOrWhiteSpace(rv) ? rv.Trim() : null;
        int PosInt(string key, int def)
        {
            if (int.TryParse(Raw(key), out var n) && n > 0) return n;
            logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有有效值，按缺省 {Default}。", key, def);
            return def;
        }
        Dictionary<int, IReadOnlyList<int>> Parking()
        {
            var parking = new Dictionary<int, IReadOnlyList<int>>();
            var spots = new SpotMap(map);
            foreach (var ly in layers)
            {
                if (ParkingDictName(ly) is not { } key)
                {
                    logger.LogWarning(DomainParameter.LogEventId, "层均衡：第 {Layer} 层没有对应的自由避让点字典名，不向该层调车。", ly);
                    continue;
                }
                var cells = new List<int>();
                int unknown = 0;
                foreach (var code in (Raw(key) ?? "").Split(new[] { ';', ',', '；', '，', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!codes.TryGetCell(code, out int cell) || map.LayerOf(cell) != ly) unknown++;
                    else if (spots.IsLiftLine(cell) || spots.IsMouth(cell)) logger.LogWarning(DomainParameter.LogEventId, "旧字典 {Key} 的 {Code} 是层间线，或正对着层间线口，车停在那里会挡住进出，已忽略。", key, code);
                    else if (!cells.Contains(cell)) cells.Add(cell);
                }
                if (unknown > 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 有 {Count} 个格码不在第 {Layer} 层地图上，已忽略。", key, unknown, ly);
                if (cells.Count == 0) logger.LogWarning(DomainParameter.LogEventId, "旧字典 {Key} 没有可用的格：层均衡不会向第 {Layer} 层调车，该层满电的车也不能自动离桩。", key, ly);
                else parking[ly] = cells;
            }
            return parking;
        }
        // 每层车数上限和派车排序不依赖提升机，先填好
        var o = options.Layer;
        var caps = o.DefaultMaxVehicles > 0 ? layers.ToDictionary(l => l, _ => o.DefaultMaxVehicles) : new Dictionary<int, int>();
        foreach (var (key, n) in o.MaxVehicles)
        {
            if (int.TryParse(key, out int ly) && layers.Contains(ly) && n >= 0) caps[ly] = n;
            else logger.LogWarning(DomainParameter.LogEventId, "Kernel:Layer:MaxVehicles 的 {Key} = {Value} 无效（层号不在地图上或台数为负），这一项不生效。", key, n);
        }
        foreach (var (ly, _) in caps.Where(x => x.Value == 0))
            logger.LogWarning(DomainParameter.LogEventId, "第 {Layer} 层车数上限设成了 0：系统不会派车去这一层，这一层的任务要等本层的车做。", ly);
        logger.LogInformation(DomainParameter.LogEventId, "每层车数上限：{Caps}。",
            caps.Count == 0 ? "没有设置" : string.Join("，", caps.OrderBy(x => x.Key).Select(x => $"第 {x.Key} 层 {x.Value} 台")));
        baseline = baseline with { MaxVehicles = caps.Count > 0 ? caps : null, NoCarWaitSeconds = o.NoCarWaitSeconds, DebounceSeconds = o.DebounceSeconds };
        // 自由避让点不只给层均衡用：满电离桩也停到这里，没有提升机时同样要读
        if (!baseline.LayerRebalanceEnabled) return baseline with { FreeParkingCells = Parking() };
        double? soc = null;
        if (double.TryParse(Raw("允许换层电量"), out var socV) && socV >= 0 && socV <= 100) soc = socV;
        else logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 允许换层电量 没有有效值（0~100），层均衡不选车，请先配置。");
        // 保留层：Kernel:Layer:ReservedLayers 写了就以它为准，没写沿用旧字典
        var reserved = o.ReservedLayers ?? (Raw("reservedVehicleLayer") ?? "").Split(new[] { ';', ',', '；', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, out var rn) ? rn : 0).Where(x => x > 0).ToList();
        if (o.ReservedLayers is null && reserved.Count == 0)
        {
            logger.LogWarning(DomainParameter.LogEventId, "Kernel:Layer:ReservedLayers 没写，旧字典 reservedVehicleLayer 也没有有效值，保留层按第 1 层。");
            reserved = [1];
        }
        foreach (int ly in reserved.Where(l => !layers.Contains(l))) logger.LogWarning(DomainParameter.LogEventId, "保留层里的第 {Layer} 层不在地图上，这一项不生效。", ly);
        reserved = reserved.Where(layers.Contains).Distinct().ToList();
        logger.LogInformation(DomainParameter.LogEventId, "保留层（一直要有 1 台车）：{Layers}。", reserved.Count == 0 ? "没有" : string.Join("、", reserved.Select(l => $"第 {l} 层")));
        return baseline with
        {
            AllowChangeLayerSoc = soc,
            MaxVehiclesPerLayer = PosInt("MaxVehiclesPerLayer", baseline.MaxVehiclesPerLayer),
            EvalPeriodSeconds = o.EvalPeriodSeconds, MinStaySeconds = o.MinStaySeconds,
            MaxConcurrentMoves = o.MaxConcurrentMoves,
            ReservedLayers = reserved,
            FreeParkingCells = Parking(),
        };
    }
}
