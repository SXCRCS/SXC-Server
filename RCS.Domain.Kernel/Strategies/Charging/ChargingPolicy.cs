using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Charging/ChargingPolicy.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies;

// yzc: 策略规格 §4 —— 充电策略（纯决策）。
//      两级触发 + 不可达紧急态（§4.2，【偏离】基础原式）：全部 Wh
//        Eneed        = E到桩 + E排队上界
//        MustCharge   = Eavail ≤ k安全×Eneed + E保底      （等号触发）
//        ShouldCharge = SoC ≤ ChargeThreshold              （等号触发，空闲机会充电）
//        Unreachable  = 无正常可达桩 或 Eavail < Eneed
//      在途车：Eavail − k安全×(E剩余意图 + E意图终点到桩 + E排队上界) − E保底 < 0 → EnergyRisk（只通知业务，不覆盖载货路线）。
//      去抖（§4.6）：迟滞（ResumeThreshold）/ 冷却（只压 ShouldCharge，不压 MustCharge/EnergyRisk）/ 在途抑制 / 不可达告警冷却。
//      【偏离接口】Advise 额外接收试算服务（到桩可达与能耗）与业务侧去抖记忆：纯函数不能自带状态。

public enum ChargingLevel { MustCharge, ShouldCharge, Unreachable, EnergyRisk, EnergyUnknown, EndCharging }

public sealed record ChargingAdvice(int RmsId, ChargingLevel Level, string? ChargerCode, double? EavailWh, double? EneedWh, string Reason);

/// <summary>yzc: 业务侧去抖记忆（由执行器按采纳的建议更新），策略只读。</summary>
public sealed record ChargingMemory(IReadOnlyDictionary<int, int> LastAdviceTick, IReadOnlyDictionary<int, int> LastUnreachableTick)
{
    public static ChargingMemory Empty { get; } = new(new Dictionary<int, int>(), new Dictionary<int, int>());
}

public sealed class DefaultChargingPolicy(StrategyConfig config) : IChargingPolicy
{
    private readonly StrategyConfig _cfg = config.Validate();

    private sealed record Option(ChargerView Charger, double EtoWh);

    public IReadOnlyList<ChargingAdvice> Advise(StrategySnapshot snap, ITrialPlanner planner, ChargingMemory memory)
    {
        var c = _cfg.Charging;
        var advices = new List<ChargingAdvice>();
        if (!c.Enabled) return advices;
        var pending = new List<(StrategyVehicle V, ChargingLevel Level, double Eavail, double Soc, List<Option> Options)>();
        var chargerCells = snap.Chargers.Select(ch => (ch.Layer, ch.CellIdx)).ToHashSet();

        foreach (var v in snap.Vehicles.OrderBy(v => v.RmsId))
        {
            var e = EnergyEstimator.Of(v, snap, c);
            // yzc: 在途抑制 + 迟滞：已有充电意图的车不再建议；在桩上充到 ResumeThreshold 才建议结束
            if (v.ActivePurpose == DispatchPurpose.Charging)
            {
                bool atCharger = chargerCells.Contains((v.Pose.Layer, v.Pose.CellIdx)) && v.RouteId is null;
                if (atCharger && e.SocPercent is double s && s >= c.ResumeThreshold)
                    advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.EndCharging, null, e.Wh, null, $"SoC {s:F1} ≥ 恢复阈值 {c.ResumeThreshold}"));
                continue;
            }
            if (e.Wh is null)
            {
                advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.EnergyUnknown, null, null, null, e.Note));   // yzc: 未知不当满电
                continue;
            }
            if (v.State is VehicleState.Fault or VehicleState.Offline or VehicleState.Maintenance or VehicleState.Locating) continue;

            bool busy = v.RouteId is not null || v.ActiveClaimJobId is not null || v.Blocks != VehicleBlock.None;
            if (busy)
            {
                // yzc: 在途车 EnergyRisk：与派车硬项同一安全系数口径；不能自动删除载货作业或覆盖载货路线
                var end = v.RemainingIntentEndPose ?? v.Pose;
                var eto = ChargerReach.MinEnergyToCharger(snap, planner, v, end, c);
                double margin = eto is null ? double.NegativeInfinity
                    : e.Wh.Value - c.SafetyFactor * (v.RemainingIntentEnergyWh + eto.Value) - c.ReserveWh;
                if (margin < 0)
                    advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.EnergyRisk, null, e.Wh, eto is null ? null : v.RemainingIntentEnergyWh + eto,
                        eto is null ? "意图终点无可达正常桩" : $"余量 {margin:F1}Wh < 0：停止接新单，通知业务安全结束后转充电"));
                continue;
            }

            // yzc: 空闲车：枚举正常可用桩（可达性/电量安全优先于层偏好）
            var options = new List<Option>();
            foreach (var ch in ChargerReach.Usable(snap, c, v.RmsId))   // yzc: 本车停在桩上时可原地充电
            {
                if (!_cfg.Layer.AllowChangeLayer && ch.Layer != v.Pose.Layer) continue;
                var r = planner.StaticDuration(v.ModelId, v.TimingMultiplier, v.Pose, new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }),
                    new MotionContext(v.Pose.Axis, v.Context.Height, LoadState.Empty, true, v.TimingMultiplier), new SearchLimit(snap.Budget.SearchNodeLimit));
                if (r.Status == TrialStatus.Ok) options.Add(new Option(ch, r.EnergyWh * c.ChargerReachCongestionFactor));
            }
            // yzc: 选位顺序（§4.4）：当前层 → 空闲 → 排队最少；平局按预计到桩耗能、Code
            options = options
                .OrderBy(o => o.Charger.Layer == v.Pose.Layer ? 0 : 1)
                .ThenBy(o => o.Charger.OccupiedByRmsId is null ? 0 : 1)
                .ThenBy(o => o.Charger.QueueLength)
                .ThenBy(o => o.EtoWh)
                .ThenBy(o => o.Charger.Code, StringComparer.Ordinal)
                .ToList();
            double soc = e.SocPercent ?? 100;
            if (options.Count == 0)
            {
                // yzc: 全不可达 → 告警并冷却，不每拍重试
                if (!Cooling(memory.LastUnreachableTick, v.RmsId, snap.NowTick, c.CooldownTicks))
                    advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.Unreachable, null, e.Wh, null, "无正常可达充电位"));
                continue;
            }
            var best = options[0];
            double eneed = best.EtoWh + ChargerReach.QueueWh(best.Charger, c);
            if (e.Wh.Value < eneed)
            {
                if (!Cooling(memory.LastUnreachableTick, v.RmsId, snap.NowTick, c.CooldownTicks))
                    advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.Unreachable, best.Charger.Code, e.Wh, eneed, "已无法保证到桩：安全停稳并人工"));
                continue;
            }
            bool must = e.Wh.Value <= c.SafetyFactor * eneed + c.ReserveWh;
            bool should = soc <= c.ChargeThreshold;
            // yzc: 冷却只压 ShouldCharge，不能压住新出现的 MustCharge
            if (must) pending.Add((v, ChargingLevel.MustCharge, e.Wh.Value, soc, options));
            else if (should && !Cooling(memory.LastAdviceTick, v.RmsId, snap.NowTick, c.CooldownTicks))
                pending.Add((v, ChargingLevel.ShouldCharge, e.Wh.Value, soc, options));
        }

        // yzc: 选车（§4.4）：MustCharge 先于 ShouldCharge；同级低电量优先；平局 RmsId。每桩 1 台 + 有界排队
        var load = snap.Chargers.ToDictionary(ch => ch.Code, ch => (ch.OccupiedByRmsId is null ? 0 : 1) + ch.QueueLength, StringComparer.Ordinal);
        foreach (var p in pending.OrderBy(p => p.Level == ChargingLevel.MustCharge ? 0 : 1).ThenBy(p => p.Soc).ThenBy(p => p.V.RmsId))
        {
            var pick = p.Options.FirstOrDefault(o => load[o.Charger.Code] < 1 + c.MaxQueueLength);
            if (pick is null)
            {
                advices.Add(new ChargingAdvice(p.V.RmsId, ChargingLevel.Unreachable, null, p.Eavail, null, "可用桩已满（有界排队）"));
                continue;
            }
            load[pick.Charger.Code]++;
            double eneed = pick.EtoWh + ChargerReach.QueueWh(pick.Charger, c);
            advices.Add(new ChargingAdvice(p.V.RmsId, p.Level, pick.Charger.Code, p.Eavail, eneed,
                p.Level == ChargingLevel.MustCharge ? $"Eavail {p.Eavail:F1} ≤ k×Eneed+保底 {c.SafetyFactor * eneed + c.ReserveWh:F1}" : $"SoC {p.Soc:F1} ≤ {c.ChargeThreshold}"));
        }
        return advices.OrderBy(a => a.RmsId).ToList();
    }

    private static bool Cooling(IReadOnlyDictionary<int, int> last, int rms, int now, int cooldown) =>
        last.TryGetValue(rms, out var t) && now - t < cooldown;
}
