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
        };
    }

    public async Task<LayerConfig> BuildLayerConfigAsync(LayerConfig baseline, SiteMap map, CellCodeIndex codes)
    {
        if (!baseline.LayerRebalanceEnabled) return baseline;
        var layers = map.Layers is { Count: > 0 } ls ? ls.ToList() : new List<int> { map.Layer };
        string? ParkKey(int ly) => ly is >= 1 and <= 10 ? "一二三四五六七八九十"[ly - 1] + "层自由避让点" : null;
        var keys = new List<string>
        {
            "允许换层电量", "允许换层", "MaxVehiclesPerLayerInScarce", "HighLoadThreshold", "LowLoadThreshold", "MaxVehiclesPerLayer",
            "CriticalTaskThreshold", "MinIdleVehiclesOnTaskLayer", "PeakTaskLimit", "reservedVehicleLayer",
        };
        foreach (var ly in layers) if (ParkKey(ly) is { } pk) keys.Add(pk);
        var dict = await maps.LoadDictAsync(keys).ConfigureAwait(false);
        string? Raw(string key) => dict.TryGetValue(key, out var rv) && !string.IsNullOrWhiteSpace(rv) ? rv.Trim() : null;
        int PosInt(string key, int def)
        {
            if (int.TryParse(Raw(key), out var n) && n > 0) return n;
            logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有有效值，按缺省 {Default}。", key, def);
            return def;
        }
        double PosDouble(string key, double def)
        {
            if (double.TryParse(Raw(key), out var d) && d > 0) return d;
            logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有有效值，按缺省 {Default}。", key, def);
            return def;
        }
        double? soc = null;
        if (double.TryParse(Raw("允许换层电量"), out var socV) && socV >= 0 && socV <= 100) soc = socV;
        else logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 允许换层电量 没有有效值（0~100），层均衡不选车，请先配置。");
        int? limit = null;
        if (int.TryParse(Raw("允许换层"), out var limitV) && limitV >= 0) limit = limitV;
        else logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 允许换层 没有有效值，层均衡不选车，请先配置。");
        var reserved = (Raw("reservedVehicleLayer") ?? "").Split(new[] { ';', ',', '；', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, out var rn) ? rn : 0).Where(x => x > 0).Distinct().ToList();
        if (reserved.Count == 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 reservedVehicleLayer 没有有效值，保留车层按第 1 层。");
        var parking = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var ly in layers)
        {
            if (ParkKey(ly) is not { } key)
            {
                logger.LogWarning(DomainParameter.LogEventId, "层均衡：第 {Layer} 层没有对应的自由避让点字典名，不向该层调车。", ly);
                continue;
            }
            var cells = new List<int>();
            int unknown = 0;
            foreach (var code in (Raw(key) ?? "").Split(new[] { ';', ',', '；', '，', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (codes.TryGetCell(code, out int cell) && map.LayerOf(cell) == ly) { if (!cells.Contains(cell)) cells.Add(cell); }
                else unknown++;
            }
            if (unknown > 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 有 {Count} 个格码不在第 {Layer} 层地图上，已忽略。", key, unknown, ly);
            if (cells.Count == 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有可用的格，层均衡不会向第 {Layer} 层调车。", key, ly);
            else parking[ly] = cells;
        }
        return baseline with
        {
            AllowChangeLayerSoc = soc, AllowChangeLayerTaskLimit = limit,
            MaxVehiclesPerLayerInScarce = PosInt("MaxVehiclesPerLayerInScarce", baseline.MaxVehiclesPerLayerInScarce),
            HighLoadThreshold = PosDouble("HighLoadThreshold", baseline.HighLoadThreshold),
            LowLoadThreshold = PosDouble("LowLoadThreshold", baseline.LowLoadThreshold),
            MaxVehiclesPerLayer = PosInt("MaxVehiclesPerLayer", baseline.MaxVehiclesPerLayer),
            CriticalTaskThreshold = PosInt("CriticalTaskThreshold", baseline.CriticalTaskThreshold),
            MinIdleVehiclesOnTaskLayer = PosInt("MinIdleVehiclesOnTaskLayer", baseline.MinIdleVehiclesOnTaskLayer),
            PeakTaskLimit = PosInt("PeakTaskLimit", baseline.PeakTaskLimit),
            ReservedLayers = reserved.Count > 0 ? reserved : null,
            FreeParkingCells = parking,
        };
    }
}
