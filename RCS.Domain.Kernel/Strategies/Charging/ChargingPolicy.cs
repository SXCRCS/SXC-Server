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
//      档位规则（用户 2026-12-11 确定，数值全部在 ChargingConfig）：
//        SoC < 保护线          不派车、不自动充，告警等人工遥控去充电
//        SoC < 低电量线        不派新任务；空闲立即充，有任务的做完（转空闲）再充
//        SoC < 工作电量        空闲满 IdleWaitLowSec 秒去充
//        SoC < 再充线          空闲满 IdleWaitHighSec 秒去充（闲时充电）
//        本层没有空桩时换桩（SwapOut）：低电量的车来充，桩上电量够了的车让出来，见 Swap
//        SoC < 同层充电线      且开关打开才允许跨层充电，否则只选同层桩
//        结束：满电电量（LeaveWhenFull，随后离桩）/ 100%（不离桩，或本次为强制充满）
//      能量安全口径保留：Eneed = E到桩 + E排队上界；Eavail ≤ k安全×Eneed + E保底 → 不等空闲时间立即充；Eavail < Eneed → Unreachable。
//      在途车：Eavail − k安全×(E剩余意图 + E意图终点到桩) − E保底 < 0 → EnergyRisk（只通知业务，不覆盖载货路线）。
//      【偏离接口】Advise 额外接收试算服务（到桩可达与能耗）与业务侧去抖记忆：纯函数不能自带状态。

public enum ChargingLevel { MustCharge, ShouldCharge, Unreachable, EnergyRisk, EnergyUnknown, EndCharging, LeaveCharger, SwapOut }

/// <param name="FullCharge">本次必须充到 100%（强制充满，或配置为满电不离桩）</param>
public sealed record ChargingAdvice(int RmsId, ChargingLevel Level, string? ChargerCode, double? EavailWh, double? EneedWh, string Reason, bool FullCharge = false);

/// <summary>yzc: 业务侧去抖记忆（由执行器按采纳的建议更新），策略只读。</summary>
/// <param name="IdleSinceUtc">各车从何时起空闲；整体不传 = 不计空闲时间（按已满足处理）</param>
/// <param name="ForceFull">充电次数已满、下一次必须充到 100% 的车</param>
/// <param name="ChargingSinceUtc">正在充电的车从何时开始充</param>
public sealed record ChargingMemory(IReadOnlyDictionary<int, int> LastAdviceTick, IReadOnlyDictionary<int, int> LastUnreachableTick,
    IReadOnlyDictionary<int, DateTime>? IdleSinceUtc = null, IReadOnlySet<int>? ForceFull = null, IReadOnlyDictionary<int, DateTime>? ChargingSinceUtc = null)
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
        var pending = new List<(StrategyVehicle V, ChargingLevel Level, double Eavail, double Soc, string Why, List<Option> Options)>();
        var capacity = new LayerCapacity(snap, _cfg.Layer);   // 跨层充电也受每层车数上限限制
        var chargerCells = snap.Chargers.Select(ch => (ch.Layer, ch.CellIdx)).ToHashSet();

        foreach (var v in snap.Vehicles.OrderBy(v => v.RmsId))
        {
            var e = EnergyEstimator.Of(v, snap, c);
            bool atCharger = chargerCells.Contains((v.Pose.Layer, v.Pose.CellIdx)) && v.RouteId is null;
            // yzc: 告警类建议共用一个冷却，不每轮重复报
            void Warn(ChargingLevel level, string? charger, double? need, string reason)
            {
                if (!Cooling(memory.LastUnreachableTick, v.RmsId, snap.NowTick, c.CooldownTicks))
                    advices.Add(new ChargingAdvice(v.RmsId, level, charger, e.Wh, need, reason));
            }
            // yzc: 在途抑制 + 迟滞：已有充电意图的车不再建议；在桩上充到本次目标才建议结束
            if (v.ActivePurpose == DispatchPurpose.Charging)
            {
                double target = !c.LeaveWhenFull || JobRules.IsFullChargeJob(v.ActiveClaimJobId) ? 100 : c.ResumeThreshold;
                if (atCharger && e.SocPercent is double s && s >= target)
                    advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.EndCharging, null, e.Wh, null, $"SoC {s:F1} ≥ 本次充电目标 {target}"));
                continue;
            }
            if (v.State is VehicleState.Fault or VehicleState.Offline or VehicleState.Maintenance or VehicleState.Locating) continue;
            if (e.Wh is not double avail || e.SocPercent is not double soc)
            {
                Warn(ChargingLevel.EnergyUnknown, null, null, e.Note);   // yzc: 未知不当满电
                continue;
            }

            bool busy = v.RouteId is not null || v.ActiveClaimJobId is not null || v.Blocks != VehicleBlock.None;
            if (busy)
            {
                // yzc: 在途车 EnergyRisk：与派车硬项同一安全系数口径；不能自动删除载货作业或覆盖载货路线
                var end = v.RemainingIntentEndPose ?? v.Pose;
                var eto = ChargerReach.MinEnergyToCharger(snap, planner, v, end, c);
                double margin = eto is null ? double.NegativeInfinity
                    : avail - c.SafetyFactor * (v.RemainingIntentEnergyWh + eto.Value) - c.ReserveWh;
                if (margin < 0)
                    Warn(ChargingLevel.EnergyRisk, null, eto is null ? null : v.RemainingIntentEnergyWh + eto,
                        eto is null ? "意图终点无可达正常桩" : $"余量 {margin:F1}Wh < 0：停止接新单，通知业务安全结束后转充电");
                continue;
            }

            // ---------- 空闲车 ----------
            if (atCharger && c.LeaveWhenFull && soc >= c.ResumeThreshold)
            {
                advices.Add(new ChargingAdvice(v.RmsId, ChargingLevel.LeaveCharger, null, avail, null, $"SoC {soc:F1} 已满电，离桩让位"));
                continue;
            }
            if (soc < c.ShutdownSoc && !atCharger)
            {
                Warn(ChargingLevel.EnergyRisk, null, null, $"SoC {soc:F1} 低于关机保护线 {c.ShutdownSoc}：车辆将关机，需人工处理");
                continue;
            }
            double idleSec = memory.IdleSinceUtc is null ? double.PositiveInfinity
                : memory.IdleSinceUtc.TryGetValue(v.RmsId, out var since) ? (snap.NowUtc - since).TotalSeconds : 0;
            bool low = soc < c.ChargeThreshold;
            // yzc: 冷却只压闲时充电，不压低电量
            bool cooling = Cooling(memory.LastAdviceTick, v.RmsId, snap.NowTick, c.CooldownTicks);
            string? why =
                low ? $"SoC {soc:F1} < 低电量线 {c.ChargeThreshold}"
                : cooling ? null
                : atCharger && soc < c.ResumeThreshold ? $"空闲停在桩上，SoC {soc:F1} 未满电"
                : soc < c.WorkSoc ? (idleSec >= c.IdleWaitLowSec ? $"SoC {soc:F1} < 工作电量 {c.WorkSoc}，已空闲 {idleSec:F0}s" : null)
                : soc < c.RechargeBelowSoc && soc < c.ResumeThreshold && idleSec >= c.IdleWaitHighSec ? $"闲时充电：SoC {soc:F1}，已空闲 {idleSec:F0}s"
                : null;

            // yzc: 枚举正常可用桩（可达性/电量安全优先于层偏好）；本车停在桩上时可原地充电
            bool cross = _cfg.Layer.AllowChangeLayer && c.CrossLayerCharge && soc < c.EffectiveSameLayerOnlySoc;
            var options = new List<Option>();
            foreach (var ch in ChargerReach.Usable(snap, c, v.RmsId))
            {
                if (!cross && ch.Layer != v.Pose.Layer) continue;
                if (capacity.FullLayer(v.RmsId, ch.Layer) is not null) continue;
                var r = planner.StaticDuration(v.ModelId, v.TimingMultiplier, v.Pose, new PoseGoal(ch.Layer, ch.CellIdx, new[] { ch.EntryAxis }),
                    new MotionContext(v.Pose.Axis, v.Context.Height, LoadState.Empty, true, v.TimingMultiplier), new SearchLimit(snap.Budget.SearchNodeLimit));
                if (ch.OccupiedByRmsId == v.RmsId) options.Add(new Option(ch, 0));
                else if (r.Status == TrialStatus.Ok) options.Add(new Option(ch, r.EnergyWh * c.ChargerReachCongestionFactor));
            }
            // yzc: 选位顺序（§4.4）：本车所在桩 → 当前层 → 空闲 → 排队最少；平局按预计到桩耗能、Code
            options = options
                .OrderBy(o => o.Charger.OccupiedByRmsId == v.RmsId ? 0 : 1)
                .ThenBy(o => o.Charger.Layer == v.Pose.Layer ? 0 : 1)
                .ThenBy(o => o.Charger.OccupiedByRmsId is null ? 0 : 1)
                .ThenBy(o => o.Charger.QueueLength)
                .ThenBy(o => o.EtoWh)
                .ThenBy(o => o.Charger.Code, StringComparer.Ordinal)
                .ToList();
            if (options.Count == 0 && !low)
            {
                if (why is not null) Warn(ChargingLevel.Unreachable, null, null, cross ? "无正常可达充电位（含别层车数已到上限的）" : "本层无正常可达充电位（当前不允许跨层充电）");
                continue;
            }
            if (options.Count == 0)
            {
                pending.Add((v, ChargingLevel.MustCharge, avail, soc, why!, options));   // 低电量：没有空桩也往下走，看能不能换桩
                continue;
            }
            var best = options[0];
            bool inPlace = best.Charger.OccupiedByRmsId == v.RmsId;
            double eneed = inPlace ? 0 : best.EtoWh + ChargerReach.QueueWh(best.Charger, c);
            if (avail < eneed)
            {
                Warn(ChargingLevel.Unreachable, best.Charger.Code, eneed, "已无法保证到桩：安全停稳并人工");
                continue;
            }
            bool risky = !inPlace && avail <= c.SafetyFactor * eneed + c.ReserveWh;
            if (why is null && !risky) continue;
            pending.Add((v, low || risky ? ChargingLevel.MustCharge : ChargingLevel.ShouldCharge, avail, soc,
                why ?? $"Eavail {avail:F1} ≤ k×Eneed+保底 {c.SafetyFactor * eneed + c.ReserveWh:F1}", options));
        }

        // yzc: 选车（§4.4）：MustCharge 先于 ShouldCharge；同级低电量优先；平局 RmsId。每桩 1 台 + 有界排队
        var swapped = new HashSet<int>();   // 这一轮已经要让桩的车
        var load = snap.Chargers.ToDictionary(ch => ch.Code, ch => (ch.OccupiedByRmsId is null ? 0 : 1) + ch.QueueLength, StringComparer.Ordinal);
        foreach (var p in pending.OrderBy(p => p.Level == ChargingLevel.MustCharge ? 0 : 1).ThenBy(p => p.Soc).ThenBy(p => p.V.RmsId))
        {
            // yzc: 本车自己停着的桩不算被占
            var pick = p.Options.FirstOrDefault(o => load[o.Charger.Code] - (o.Charger.OccupiedByRmsId == p.V.RmsId ? 1 : 0) < 1 + c.MaxQueueLength
                && capacity.FullLayer(p.V.RmsId, o.Charger.Layer) is null);
            // 本层没有空桩：先看本层桩上的车能不能让，换桩比跨层快；正在让的就等它走
            if (p.Soc < c.ChargeThreshold && pick?.Charger.Layer != p.V.Pose.Layer && Swap(p.V, p.Soc) is { } swap)
            {
                if (swap.Out is { } o) advices.Add(o);
                continue;
            }
            if (pick is null)
            {
                if (!Cooling(memory.LastUnreachableTick, p.V.RmsId, snap.NowTick, c.CooldownTicks))
                    advices.Add(new ChargingAdvice(p.V.RmsId, ChargingLevel.Unreachable, null, p.Eavail, null, p.Options.Count > 0 ? "可用桩已满（有界排队）" : _cfg.Layer.AllowChangeLayer && c.CrossLayerCharge ? "无正常可达充电位（含别层车数已到上限的），桩上的车也还不能让" : "本层无正常可达充电位（当前不允许跨层充电），桩上的车也还不能让"));
                continue;
            }
            load[pick.Charger.Code]++;
            capacity.Enter(p.V.RmsId, pick.Charger.Layer);
            bool full = !c.LeaveWhenFull || memory.ForceFull?.Contains(p.V.RmsId) == true;
            advices.Add(new ChargingAdvice(p.V.RmsId, p.Level, pick.Charger.Code, p.Eavail, pick.EtoWh + ChargerReach.QueueWh(pick.Charger, c), p.Why, full));
        }
        return advices.OrderBy(a => a.RmsId).ToList();

        // 来车低于保护线：桩上的车到 SwapUrgentSoc 就让；低于低电量线：到 SwapSoc 又充够时间才让，免得两台车来回换，强制充满的不让。返回 null = 换不了；Out 为 null = 桩上的车正要走，等着就行
        (ChargingAdvice? Out, int Rms)? Swap(StrategyVehicle v, double soc)
        {
            bool urgent = soc < c.ProtectSoc;
            foreach (var ch in snap.Chargers.Where(ch => ch.Healthy && ch.Layer == v.Pose.Layer).OrderBy(ch => ch.Code, StringComparer.Ordinal))
            {
                if (snap.Vehicles.FirstOrDefault(x => x.RmsId != v.RmsId && x.RmsId == ch.OccupiedByRmsId && (x.Pose.Layer, x.Pose.CellIdx) == (ch.Layer, ch.CellIdx)) is not { } on || swapped.Contains(on.RmsId)) continue;
                if (on.ActiveClaimJobId is not null && on.ActivePurpose != DispatchPurpose.Charging) return (null, on.RmsId);
                if (on.ActivePurpose != DispatchPurpose.Charging || on.RouteId is not null || on.State is not (VehicleState.Idle or VehicleState.Working) || EnergyEstimator.Of(on, snap, c).SocPercent is not double has) continue;
                bool full = JobRules.IsFullChargeJob(on.ActiveClaimJobId);
                double minutes = memory.ChargingSinceUtc?.TryGetValue(on.RmsId, out var since) == true ? (snap.NowUtc - since).TotalMinutes : 0;
                if (urgent ? has < c.SwapUrgentSoc : full || has < c.SwapSoc || minutes < c.SwapMinMinutes) continue;
                swapped.Add(on.RmsId);
                return (new ChargingAdvice(on.RmsId, ChargingLevel.SwapOut, ch.Code, null, null, $"电量 {has:F0}%，桩 {ch.Code} 让给电量 {soc:F0}% 的车{v.RmsId}"), on.RmsId);
            }
            return null;
        }
    }

    private static bool Cooling(IReadOnlyDictionary<int, int> last, int rms, int now, int cooldown) =>
        last.TryGetValue(rms, out var t) && now - t < cooldown;
}
