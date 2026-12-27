#nullable enable
using System.Collections.Generic;

namespace Kean.Application.Query.ViewModels;

/// <summary>固定设备出入库通路只读快照（完全由 T_DEVICE_ROUTE + T_DEVICE_MAIN 推导，零项目专用硬编码）</summary>
public sealed record RouteCorridorSnapshot(
    string GeneratedAtUtc,
    CorridorSummary Summary,
    IReadOnlyList<CorridorPortView> Ports);

public sealed record CorridorSummary(
    int TotalPorts,
    int InboundPorts,
    int OutboundPorts,
    int ClearPorts,
    int DegradedPorts,
    int UnhealthyPorts,
    int BlockedPorts,
    int ManualPorts);

/// <summary>单段路径最近一次状态变化记录（启停与健康两组分开记，上线前无记录为 null）</summary>
public sealed record CorridorEdgeHistoryView(
    string? FlagChangedAt,
    string? FlagChangeSource,
    string? FlagChangedBy,
    string? FlagChangeDevice,
    string? HealthChangedAt,
    string? HealthChangeDevice,
    string? HealthChangeState,
    int? HealthChangeError);

/// <summary>
/// 单个入库口或出库口的整条通路评估。出入口与楼层状态：
/// clear 全部正常 / degraded 还有正常的路 / unhealthy 只剩故障或离线的路，派单仍会走 / blocked 全部禁用，派单走不了
/// </summary>
public sealed record CorridorPortView(
    string PortId,
    string? DisplayName,
    string Direction,
    string Role,
    int? PortLayer,
    string? ScannerId,
    string Status,
    string TrunkStatus,
    bool HasManual,
    int ClearLayers,
    int DegradedLayers,
    int UnhealthyLayers,
    int BlockedLayers,
    int ProblemLayers,
    int NormalLayers,
    IReadOnlyList<CorridorNodeView> TrunkNodes,
    IReadOnlyList<CorridorEdgeView> TrunkEdges,
    IReadOnlyList<CorridorIssueView> TrunkIssues,
    IReadOnlyList<CorridorLayerView> Layers);

/// <summary>某个出入口到某一巷道的独立通路状态</summary>
public sealed record CorridorLayerView(
    int? Layer,
    string LanewayId,
    string Label,
    string Status,
    bool HasManual,
    bool HasOwnIssue,
    int AvailableBranches,
    int TotalBranches,
    IReadOnlyList<CorridorBranchView> Branches);

/// <summary>单条备选通路（状态：clear / unhealthy / disabled）</summary>
public sealed record CorridorBranchView(
    string Label,
    string Status,
    bool HasManual,
    IReadOnlyList<CorridorNodeView> Nodes,
    IReadOnlyList<CorridorEdgeView> Edges,
    IReadOnlyList<CorridorIssueView> Issues);

/// <summary>节点状态：ok / manual / unhealthy / disabled</summary>
public sealed record CorridorNodeView(
    string DeviceId,
    string? DisplayName,
    string DeviceType,
    string State,
    bool Enabled,
    long ErrorCode,
    string Status,
    string? ReasonCode,
    string? ReasonText);

/// <summary>路径段状态：ok（绿实线）/ unhealthy（黄虚线）/ disabled（红点线）</summary>
public sealed record CorridorEdgeView(
    int RouteId,
    string Start,
    string End,
    bool Enabled,
    bool Healthy,
    bool IsShared,
    string Status,
    string? ReasonCode,
    string? ReasonText,
    CorridorEdgeHistoryView? History);

public sealed record CorridorIssueView(
    string Kind,
    string TargetId,
    string Severity,
    string ReasonCode,
    string Message,
    long? ErrorCode = null,
    int? RouteId = null);
