using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Rules/DispatchEligibility.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Rules，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>
/// yzc: 【章节12-Shk-策略模块】E-12 §12.2 "可派"口径的唯一映射（纯函数）：内核公开只读视图 VehicleView → 不可派标记 VehicleBlock。
/// yzc: 快照构造（StrategySnapshotBuilder）、置脏签名（IdleVehicleIds）、派车候选（StrictOrderDispatchPolicy.IsCandidate）三处共用，
/// yzc: 内核以后新增"不可派"原因只改这里。只读内核公开字段，不复刻内核内部状态：
/// yzc: · 下发结果未知取独立标志 VehicleView.DispatchUnknown（E-11：与落库待对账可同时成立，Freeze 只投影一个原因，不能只看 Freeze）；
/// yzc: · 已请求取消取 VehicleView.CancelPending（E-11，跨重启保持）；
/// yzc: · 待终点确认（AwaitingFinalConfirm）单独成位，不再混进排队位。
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
        if (v.Freeze == StoreFreeze.PersistFault) b |= VehicleBlock.Frozen;
        if (v.Closing) b |= VehicleBlock.Closing;
        if (v.ManualRequired) b |= VehicleBlock.ManualRequired;
        if (v.AwaitingFinalConfirm) b |= VehicleBlock.AwaitingConfirm;
        return b;
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】内核侧"空闲可派"：空闲、无活跃路线、无任何不可派标记（不看作业库认领，认领由 IsCandidate 再判）</summary>
    public static bool IsIdle(VehicleView v, SiteRunState run) =>
        v.State == VehicleState.Idle && v.RouteId is null && Blocks(v, run) == VehicleBlock.None;

    /// <summary>yzc: 【章节12-Shk-策略模块】派车候选 = 内核侧空闲可派 + 作业库无活动认领（§12.2，每车一个活动意图）</summary>
    public static bool IsCandidate(StrategyVehicle v) =>
        v.State == VehicleState.Idle && v.RouteId is null && v.Blocks == VehicleBlock.None && v.ActiveClaimJobId is null;
}
