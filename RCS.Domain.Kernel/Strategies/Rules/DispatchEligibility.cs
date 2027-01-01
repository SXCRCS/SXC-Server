using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>
/// "可派"口径的唯一映射（纯函数）：内核公开只读视图 VehicleView → 不可派标记 VehicleBlock。
/// 快照构造（StrategySnapshotBuilder）、置脏签名（IdleVehicleIds）、派车候选（StrictOrderDispatchPolicy.IsCandidate）三处共用，
/// 内核以后新增"不可派"原因只改这里。只读内核公开字段，不复刻内核内部状态：
/// · 下发结果未知取独立标志 VehicleView.DispatchUnknown（与落库待对账可同时成立，Freeze 只投影一个原因，不能只看 Freeze）；
/// · 已请求取消取 VehicleView.CancelPending（跨重启保持）；
/// · 待终点确认（AwaitingFinalConfirm）单独成位，不再混进排队位。
/// </summary>
public static class DispatchEligibility
{
    public static VehicleBlock Blocks(VehicleView v, SiteRunState run)
    {
        var b = VehicleBlock.None;
        if (run == SiteRunState.Recovering) b |= VehicleBlock.Recovering;
        if (v.ContinuationGoal is not null) b |= VehicleBlock.Continuation;
        if (v.PendingGoal is not null) b |= VehicleBlock.Pending;
        if (v.CancelPending) b |= VehicleBlock.CancelRequested;
        if (v.DispatchUnknown || v.Freeze == StoreFreeze.DispatchUnknown) b |= VehicleBlock.DispatchUnknown;
        if (v.Freeze == StoreFreeze.PersistFault || v.Overlap is not null) b |= VehicleBlock.Frozen;
        if (v.Closing) b |= VehicleBlock.Closing;
        if (v.ManualRequired) b |= VehicleBlock.ManualRequired;
        if (v.AwaitingFinalConfirm) b |= VehicleBlock.AwaitingConfirm;
        return b;
    }

    /// <summary>车上有没有货说不清：托板在低位、上方有货但账上没有，或托板升着却没检测到货。不派新任务，也不叫它让路。ownGoods = 正做着自己那一单，托板升着是正常的</summary>
    public static bool GoodsUnclear(VehicleView v, bool ownGoods) => v.UnknownGoods || !ownGoods && v is { IdleConfirmed: true, Carrying: null };

    /// <summary>内核侧"空闲可派"：空闲、无活跃路线、无任何不可派标记（不看作业库认领，认领由 IsCandidate 再判）</summary>
    public static bool IsIdle(VehicleView v, SiteRunState run) =>
        v.State == VehicleState.Idle && v.RouteId is null && Blocks(v, run) == VehicleBlock.None;

    /// <summary>派车候选 = 内核侧空闲可派 + 作业库无活动认领（每车一个活动意图）</summary>
    public static bool IsCandidate(StrategyVehicle v) =>
        v.State == VehicleState.Idle && v.RouteId is null && v.Blocks == VehicleBlock.None && v.ActiveClaimJobId is null;

    /// <summary>能干活的车，手上正忙的、驮着货在等的也算：在线、没故障、不用人处理、不在充电（闲充可叫走的不算在充电）、电量够接单</summary>
    public static bool CanWork(StrategyVehicle v, double? soc, ChargingConfig charging) =>
        Fit(v) && v.ActivePurpose != DispatchPurpose.Charging && (!charging.Enabled || soc >= charging.ChargeThreshold);

    private static bool Fit(StrategyVehicle v) =>
        v.State is VehicleState.Idle or VehicleState.Working && (v.Blocks & (VehicleBlock.ManualRequired | VehicleBlock.Frozen | VehicleBlock.DispatchUnknown)) == 0;

    /// <summary>这一层有没有车，保留层用：能干活的，加上在这一层充电的（充着电也还在这一层，不用再调一台来）；正在过来的算要去的那一层。except = 不算这些车</summary>
    public static bool Staffed(StrategySnapshot snap, int layer, ChargingConfig charging, IReadOnlySet<int>? except = null) =>
        snap.Vehicles.Any(v => except?.Contains(v.RmsId) != true && FinalLayer(v) == layer
            && (Fit(v) && v.ActivePurpose == DispatchPurpose.Charging || CanWork(v, EnergyEstimator.Of(v, snap, charging).SocPercent, charging)));

    /// <summary>全场能干活的车</summary>
    public static List<StrategyVehicle> Able(StrategySnapshot snap, ChargingConfig charging) =>
        snap.Vehicles.Where(v => CanWork(v, EnergyEstimator.Of(v, snap, charging).SocPercent, charging)).ToList();

    /// <summary>哪些层的车都因为电量干不了活：有好的车，但每一台都在充电、低于低电量线，或读不到电量</summary>
    public static IReadOnlySet<int> NoPower(StrategySnapshot snap, ChargingConfig charging) =>
        snap.Vehicles.Where(Fit).GroupBy(FinalLayer).Where(g => !g.Any(v => CanWork(v, EnergyEstimator.Of(v, snap, charging).SocPercent, charging))).Select(g => g.Key).ToHashSet();

    /// <summary>车手上的事做完以后在哪一层：正在换层的算要去的那一层</summary>
    public static int FinalLayer(StrategyVehicle v) => v.HeadingLayers is { Count: > 0 } h ? h[^1] : v.Pose.Layer;
}
