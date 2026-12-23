using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Dispatch/DispatchHelpers.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Dispatch，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kean.Domain.Kernel.Strategies.Dispatch;

// yzc: 【章节12-Shk-策略模块】原 LaneRules（派车期巷道作业令牌 / LaneBusy 判据）已按规格 §3.2、§13.3 否决删除：
//      派车不按巷道容量限制，巷内不重叠由执行期方向锁 + 判据①保证；派车只保留 LaneCongestionPenalty 软项（ST-25），
//      和“通道里已有车在忙的单往后放”（StrictOrderDispatchPolicy.OrderJobs，没别的单时照样派，不是限制）。

/// <summary>yzc: 策略规格 §4.3 —— 可用能量估算（Wh）。遥测缺失/过期视为未知（仿真可显式 AssumeFullBattery）。</summary>
public static class EnergyEstimator
{
    public sealed record Available(double? Wh, double? SocPercent, string Note);

    public static Available Of(StrategyVehicle v, StrategySnapshot snap, ChargingConfig cfg)
    {
        var p = cfg.EffectivePower;
        if (v.Energy is null)
            return cfg.AssumeFullBattery
                ? new Available(cfg.EffectiveCapacityWh, 100, "假设满电(AssumeFullBattery)")
                : new Available(null, null, "无电量遥测");
        double age = Math.Max(0, (snap.NowUtc - v.Energy.SampleUtc).TotalSeconds);   // 取数时刻之后才到的电量比快照新，照用
        if (age > cfg.MaxTelemetryAgeSec)
            return cfg.AssumeFullBattery
                ? new Available(cfg.EffectiveCapacityWh, 100, "遥测过期，按假设满电")
                : new Available(null, null, $"遥测过期 {age:F0}s");
        // yzc: 已扣在最新 SoC 中的过去能耗不重复减；只减"遥测时刻至今"的估算耗能（工作中取载货移动功率作上界）
        double sinceW = v.State == VehicleState.Working ? p.MoveLoadedW : p.WaitW;
        double wh = v.Energy.SocPercent * cfg.EffectiveCapacityWh / 100.0 - sinceW * age / 3600.0;
        return new Available(wh, v.Energy.SocPercent, "遥测");
    }
}

/// <summary>
/// 任务端点占用：谁长期占着某格（静止车的脚下 / 占用格、别的车路线终点、隔离格）。
/// 口径与试算的"终点被永久占用"一致：取货点看"现在已占"，放货点看"有人要一直停在那"。提前判定，不再逐车白算。
/// </summary>
public sealed class EndpointOccupancy
{
    private readonly ILookup<(int Layer, int Cell), OccupancyWindow> _forever;
    private readonly HashSet<int> _blocked;
    private readonly int _now;

    public EndpointOccupancy(StrategySnapshot snap)
    {
        _forever = snap.Occupancy.Where(o => o.To == Tick.Forever).ToLookup(o => (o.Layer, o.CellIdx));
        _blocked = snap.BlockedCells.ToHashSet();
        _now = snap.NowTick;
    }

    /// <summary>占住起点 / 终点的车（去重升序）、是否被隔离、说明文字；都没有则 Text = null</summary>
    public (IReadOnlyList<int> Vehicles, bool Quarantined, string? Text) Of(PoseGoal pickup, PoseGoal dropoff)
    {
        var p = _forever[(pickup.Layer, pickup.CellIdx)].Where(o => o.From <= _now).Select(o => o.RmsId).Distinct().OrderBy(x => x).ToList();
        var d = _forever[(dropoff.Layer, dropoff.CellIdx)].Select(o => o.RmsId).Distinct().OrderBy(x => x).ToList();
        bool qp = _blocked.Contains(pickup.CellIdx), qd = _blocked.Contains(dropoff.CellIdx);
        var text = new List<string>();
        if (p.Count > 0) text.Add($"起点被车{string.Join("、", p)}占用");
        if (qp) text.Add("起点被隔离");
        if (d.Count > 0) text.Add($"终点被车{string.Join("、", d)}占用");
        if (qd) text.Add("终点被隔离");
        return (p.Union(d).OrderBy(x => x).ToList(), qp || qd, text.Count == 0 ? null : string.Join("，", text));
    }
}

/// <summary>yzc: 输入哈希（ST-5）：只剔非语义字段；OrderTimeUtc 是排序语义，保留在哈希内。集合先规范排序，与输入顺序无关。</summary>
public static class InputHasher
{
    private static readonly JsonSerializerOptions Opt = new() { IncludeFields = true };

    public static string Hash(StrategySnapshot snap, StrategyConfig cfg)
    {
        var canonical = snap with
        {
            Vehicles = snap.Vehicles.OrderBy(v => v.RmsId).ToList(),
            Jobs = snap.Jobs.OrderBy(j => j.JobId, StringComparer.Ordinal).ThenBy(j => j.Segment).ToList(),
            Chargers = snap.Chargers.OrderBy(c => c.Code, StringComparer.Ordinal).ToList(),
            Lanes = snap.Lanes.OrderBy(l => l.LaneId).ToList(),
            PortRemaining = new SortedDictionary<string, int>(snap.PortRemaining.ToDictionary(k => k.Key, k => k.Value), StringComparer.Ordinal),
            Occupancy = snap.Occupancy.OrderBy(o => o.RmsId).ThenBy(o => o.Layer).ThenBy(o => o.CellIdx).ThenBy(o => o.From).ThenBy(o => o.To).ToList(),
            BlockedCells = snap.BlockedCells.OrderBy(c => c).ToList(),
            // yzc: NowUtc 决定电量遥测龄期（影响电量硬项），属语义输入，保留
        };
        // yzc: 并行度只影响执行方式不影响结果（配额先划定），不属语义输入，归一后再入哈希
        var cfgCanon = cfg with { Dispatch = cfg.Dispatch with { Parallelism = 1 } };
        return Sha(JsonSerializer.Serialize(canonical, Opt) + "|" + JsonSerializer.Serialize(cfgCanon, Opt));
    }

    public static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];
}
