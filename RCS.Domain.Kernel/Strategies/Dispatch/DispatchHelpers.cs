using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Dispatch;

/// <summary>—— 可用能量估算（Wh）。遥测缺失/过期视为未知（仿真可显式 AssumeFullBattery）。</summary>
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
        // 已扣在最新 SoC 中的过去能耗不重复减；只减"遥测时刻至今"的估算耗能（工作中取载货移动功率作上界）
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
