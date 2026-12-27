#nullable enable
using Kean.Application.Query.ViewModels;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Kean.Application.Query.Implements;

public sealed record CorridorDeviceInput(
    string Id,
    string Type,
    string? Driver,
    string? ParamsJson,
    string? Status,
    long ErrorCode,
    bool Enabled);

public sealed record CorridorRouteInput(
    int RouteId,
    string Start,
    string End,
    bool Enabled,
    bool Healthy,
    int Weight,
    DateTime? FlagChangedAt = null,
    string? FlagChangeSource = null,
    string? FlagChangedBy = null,
    string? FlagChangeDevice = null,
    DateTime? HealthChangedAt = null,
    string? HealthChangeDevice = null,
    string? HealthChangeState = null,
    int? HealthChangeError = null);

/// <summary>
/// 固定设备出入库通路纯计算器（零数据库依赖、零项目编号硬编码、不依赖 3d.json）。
/// </summary>
public static class RouteCorridorEvaluator
{
    private const int MaxBranchesPerLayer = 4;
    private const int MaxHops = 14;
    private const int MaxSearchGuard = 4000;

    public static RouteCorridorSnapshot Evaluate(
        IReadOnlyList<CorridorDeviceInput> rawDevices,
        IReadOnlyList<CorridorRouteInput> rawRoutes,
        DateTimeOffset nowUtc)
    {
        var devices = rawDevices
            .Where(d => !string.IsNullOrWhiteSpace(d.Id) &&
                        !string.Equals(d.Type, "FourWayVehicle", StringComparison.OrdinalIgnoreCase))
            .GroupBy(d => d.Id.Trim(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var parsedParams = devices.Values.ToDictionary(
            d => d.Id.Trim(),
            d => ParseJsonObject(d.ParamsJson),
            StringComparer.Ordinal);

        var nonPassThrough = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dev in devices.Values)
        {
            var id = dev.Id.Trim();
            var param = parsedParams[id];
            bool isLaneway = IsLaneway(dev);
            bool passThrough = ReadBoolParam(param, "passThrough") ?? !isLaneway;
            if (!passThrough) nonPassThrough.Add(id);
        }

        // 构建完整物理有向图（忽略 ROUTE_FLAG）
        var routeByEdge = new Dictionary<(string Start, string End), CorridorRouteInput>();
        var adjOut = new Dictionary<string, List<CorridorRouteInput>>(StringComparer.Ordinal);
        var inDegree = new Dictionary<string, int>(StringComparer.Ordinal);
        var outDegree = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var r in rawRoutes)
        {
            var s = r.Start?.Trim() ?? string.Empty;
            var e = r.End?.Trim() ?? string.Empty;
            if (s.Length == 0 || e.Length == 0) continue;
            var normalized = r with { Start = s, End = e };
            var key = (s, e);
            if (!routeByEdge.TryGetValue(key, out var existing) || (normalized.Enabled && !existing.Enabled))
            {
                routeByEdge[key] = normalized;
            }
        }

        foreach (var r in routeByEdge.Values.OrderBy(x => x.RouteId))
        {
            if (!adjOut.TryGetValue(r.Start, out var list))
            {
                list = [];
                adjOut[r.Start] = list;
            }
            list.Add(r);
            outDegree[r.Start] = outDegree.GetValueOrDefault(r.Start) + 1;
            inDegree[r.End] = inDegree.GetValueOrDefault(r.End) + 1;
            outDegree.TryAdd(r.End, outDegree.GetValueOrDefault(r.End));
            inDegree.TryAdd(r.Start, inDegree.GetValueOrDefault(r.Start));
        }

        // 正常路段子图，以及派单能走的路段子图（派单只跳过禁用路段，故障路段仍会走，只是权重变大）
        var graphs = new CorridorGraphs(
            Usable: BuildSubgraph(routeByEdge.Values, devices, parsedParams, allowUnhealthy: false),
            Passable: BuildSubgraph(routeByEdge.Values, devices, parsedParams, allowUnhealthy: true));

        // 巷道完全按 DEVICE_TYPE == "Laneway" 识别；层号仅从可选 DEVICE_PARAMS.layer 读取
        var laneways = devices.Values
            .Where(IsLaneway)
            .Select(d =>
            {
                var id = d.Id.Trim();
                var p = parsedParams[id];
                var layer = ReadIntParam(p, "layer");
                var name = ReadDisplayName(p);
                var label = !string.IsNullOrWhiteSpace(name)
                    ? name!
                    : layer.HasValue
                        ? $"{layer.Value} 层 · {id}"
                        : id;
                return (Id: id, Layer: layer, Label: label);
            })
            .OrderBy(x => x.Layer ?? int.MaxValue)
            .ThenBy(x => x.Id, NaturalIdComparer.Instance)
            .ToList();
        var lanewaySet = laneways.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);

        // 扫码器绑定入口（来自 DEVICE_PARAMS.conveyor）
        var scannerByPort = new Dictionary<string, string>(StringComparer.Ordinal);
        var roleOverrideByPort = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dev in devices.Values.Where(d => string.Equals(d.Type, "Scanner", StringComparison.OrdinalIgnoreCase)))
        {
            var param = parsedParams[dev.Id.Trim()];
            var conveyor = ReadStringParam(param, "conveyor");
            if (string.IsNullOrEmpty(conveyor)) continue;
            scannerByPort.TryAdd(conveyor, dev.Id.Trim());
            if (ReadBoolParam(param, "emptyPallet") == true ||
                string.Equals(ReadStringParam(param, "role"), "emptyInbound", StringComparison.OrdinalIgnoreCase))
            {
                roleOverrideByPort[conveyor] = "emptyInbound";
            }
        }

        // 显式方向覆盖（来自 DEVICE_PARAMS.corridorDirection: inbound / outbound / none）
        var dirOverride = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dev in devices.Values)
        {
            var p = parsedParams[dev.Id.Trim()];
            var dir = ReadStringParam(p, "corridorDirection")?.ToLowerInvariant();
            if (dir is "inbound" or "outbound" or "none")
            {
                dirOverride[dev.Id.Trim()] = dir;
            }
            var r = ReadStringParam(p, "role");
            if (string.Equals(r, "emptyInbound", StringComparison.OrdinalIgnoreCase) || ReadBoolParam(p, "emptyPallet") == true)
            {
                roleOverrideByPort[dev.Id.Trim()] = "emptyInbound";
            }
        }

        // 入口发现 = Scanner 绑定 ∪ 无上游且能到任意 Laneway 的非 Laneway/Scanner 设备 ∪ 显式标为 inbound
        var inboundSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in scannerByPort.Keys)
        {
            if (dirOverride.GetValueOrDefault(candidate) == "none" || dirOverride.GetValueOrDefault(candidate) == "outbound") continue;
            if (devices.ContainsKey(candidate) && CanReachAnyLaneway(candidate, adjOut, lanewaySet, nonPassThrough))
            {
                inboundSet.Add(candidate);
            }
        }
        foreach (var dev in devices.Values)
        {
            var id = dev.Id.Trim();
            if (IsLaneway(dev) || string.Equals(dev.Type, "Scanner", StringComparison.OrdinalIgnoreCase)) continue;
            var ov = dirOverride.GetValueOrDefault(id);
            if (ov is "none" or "outbound") continue;
            bool isRoot = inDegree.GetValueOrDefault(id) == 0 && outDegree.GetValueOrDefault(id) > 0;
            if ((ov == "inbound" || isRoot) && CanReachAnyLaneway(id, adjOut, lanewaySet, nonPassThrough))
            {
                inboundSet.Add(id);
            }
        }

        // 出口发现 = Laneway 可达且无下游的非 Laneway/Scanner 设备 ∪ 显式标为 outbound
        var outboundSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var lw in laneways)
        {
            foreach (var terminal in ReachableTerminals(lw.Id, adjOut, outDegree, lanewaySet, nonPassThrough, devices))
            {
                var ov = dirOverride.GetValueOrDefault(terminal);
                if (ov is "none" or "inbound") continue;
                if (!inboundSet.Contains(terminal) || ov == "outbound")
                {
                    outboundSet.Add(terminal);
                }
            }
        }
        foreach (var (id, ov) in dirOverride)
        {
            if (ov == "outbound" && devices.TryGetValue(id, out var dev) && !IsLaneway(dev) &&
                !string.Equals(dev.Type, "Scanner", StringComparison.OrdinalIgnoreCase))
            {
                outboundSet.Add(id);
                inboundSet.Remove(id);
            }
        }

        var inboundPorts = inboundSet
            .OrderBy(id => ReadIntParam(parsedParams.GetValueOrDefault(id), "layer") ?? int.MaxValue)
            .ThenBy(id => id, NaturalIdComparer.Instance)
            .ToList();
        var outboundPorts = outboundSet
            .OrderBy(id => ReadIntParam(parsedParams.GetValueOrDefault(id), "layer") ?? int.MaxValue)
            .ThenBy(id => id, NaturalIdComparer.Instance)
            .ToList();

        var portViews = new List<CorridorPortView>(inboundPorts.Count + outboundPorts.Count);

        foreach (var portId in inboundPorts)
        {
            var role = roleOverrideByPort.GetValueOrDefault(portId) ?? "inbound";
            var view = EvaluatePort(
                portId,
                direction: "inbound",
                role: role,
                scannerId: scannerByPort.GetValueOrDefault(portId),
                laneways: laneways,
                adjOut: adjOut,
                graphs: graphs,
                nonPassThrough: nonPassThrough,
                devices: devices,
                parsedParams: parsedParams);
            if (view != null) portViews.Add(view);
        }

        foreach (var portId in outboundPorts)
        {
            var view = EvaluatePort(
                portId,
                direction: "outbound",
                role: "outbound",
                scannerId: null,
                laneways: laneways,
                adjOut: adjOut,
                graphs: graphs,
                nonPassThrough: nonPassThrough,
                devices: devices,
                parsedParams: parsedParams);
            if (view != null) portViews.Add(view);
        }

        var summary = new CorridorSummary(
            TotalPorts: portViews.Count,
            InboundPorts: portViews.Count(p => p.Direction == "inbound"),
            OutboundPorts: portViews.Count(p => p.Direction == "outbound"),
            ClearPorts: portViews.Count(p => p.Status == "clear"),
            DegradedPorts: portViews.Count(p => p.Status == "degraded"),
            UnhealthyPorts: portViews.Count(p => p.Status == "unhealthy"),
            BlockedPorts: portViews.Count(p => p.Status == "blocked"),
            ManualPorts: portViews.Count(p => p.HasManual));

        return new RouteCorridorSnapshot(
            nowUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            summary,
            portViews);
    }

    private sealed record CorridorGraphs(
        Dictionary<string, List<CorridorRouteInput>> Usable,
        Dictionary<string, List<CorridorRouteInput>> Passable);

    private static CorridorPortView? EvaluatePort(
        string portId,
        string direction,
        string role,
        string? scannerId,
        IReadOnlyList<(string Id, int? Layer, string Label)> laneways,
        Dictionary<string, List<CorridorRouteInput>> adjOut,
        CorridorGraphs graphs,
        HashSet<string> nonPassThrough,
        Dictionary<string, CorridorDeviceInput> devices,
        Dictionary<string, JObject?> parsedParams)
    {
        var pathsByLaneway = new List<((string Id, int? Layer, string Label) Laneway, List<List<CorridorRouteInput>> Paths)>();
        var allPaths = new List<List<CorridorRouteInput>>();

        foreach (var lw in laneways)
        {
            var start = direction == "inbound" ? portId : lw.Id;
            var end = direction == "inbound" ? lw.Id : portId;
            var rawPaths = FindSimplePaths(start, end, adjOut, nonPassThrough);
            if (!IncludePath(rawPaths, start, end, graphs.Usable, nonPassThrough))
                IncludePath(rawPaths, start, end, graphs.Passable, nonPassThrough);
            if (rawPaths.Count == 0) continue;
            pathsByLaneway.Add((lw, rawPaths));
            allPaths.AddRange(rawPaths);
        }

        if (pathsByLaneway.Count == 0) return null;

        // 提取共用干线（入库取所有路径公共前缀，出库取所有路径公共后缀）
        var trunkEdgesRaw = direction == "inbound"
            ? CommonPrefixEdges(allPaths)
            : CommonSuffixEdges(allPaths);
        var trunkEdgeIds = trunkEdgesRaw.Select(e => e.RouteId).ToHashSet();

        // 统计每条边被多少条不同巷道经过；出现次数 > 1 的跨层共用边（如入库 11001→12004）同样标记 IsShared=true
        var edgeLanewayCount = new Dictionary<int, int>();
        foreach (var (_, rawPaths) in pathsByLaneway)
        {
            var seenInLaneway = new HashSet<int>();
            foreach (var path in rawPaths)
            {
                foreach (var edge in path)
                {
                    if (seenInLaneway.Add(edge.RouteId))
                    {
                        edgeLanewayCount[edge.RouteId] = edgeLanewayCount.GetValueOrDefault(edge.RouteId) + 1;
                    }
                }
            }
        }

        var sharedEdgeIds = new HashSet<int>(trunkEdgeIds);
        foreach (var (routeId, count) in edgeLanewayCount)
        {
            if (count > 1) sharedEdgeIds.Add(routeId);
        }

        var (trunkNodes, trunkEdges, trunkIssues) = EvaluateEdgeSequence(
            trunkEdgesRaw, portId, devices, parsedParams, sharedEdgeIds, treatAllAsShared: true);

        // 干线共用节点（仅在判定巷道“自身问题”时排除干线共用节点，避免共用干线故障触发全部楼层展开）
        var trunkNodeIds = trunkNodes.Select(n => n.DeviceId).ToHashSet(StringComparer.Ordinal);

        string trunkStatus = trunkEdges.Any(e => e.Status == "disabled") || trunkNodes.Any(n => n.Status == "disabled")
            ? "disabled"
            : trunkEdges.Any(e => e.Status == "unhealthy") || trunkNodes.Any(n => n.Status == "unhealthy")
                ? "unhealthy"
                : "ok";

        var layerViews = new List<CorridorLayerView>(pathsByLaneway.Count);
        foreach (var (lw, rawPaths) in pathsByLaneway)
        {
            var start = direction == "inbound" ? portId : lw.Id;
            var end = direction == "inbound" ? lw.Id : portId;
            var branchLabels = BuildBranchLabels(rawPaths, start, end);
            var branchViews = new List<CorridorBranchView>(rawPaths.Count);
            bool hasOwnIssue = false;

            for (int i = 0; i < rawPaths.Count; i++)
            {
                var (nodes, edges, issues) = EvaluateEdgeSequence(
                    rawPaths[i], start, devices, parsedParams, sharedEdgeIds, treatAllAsShared: false);

                bool hasDisabled = edges.Any(e => e.Status == "disabled") || nodes.Any(n => n.Status == "disabled");
                bool hasUnhealthy = edges.Any(e => e.Status == "unhealthy") || nodes.Any(n => n.Status == "unhealthy");
                bool brHasManual = nodes.Any(n => n.Status == "manual");
                string brStatus = hasDisabled ? "disabled" : hasUnhealthy ? "unhealthy" : "clear";

                // 仅检查非干线共用段与非干线共用节点，确保干线故障不会把各层标为“有问题”而全部展开；
                // 同时共用但未画在干线上的节点/边（如入库 11001→12004）故障时仍会触发展开展示
                if (edges.Any(e => !trunkEdgeIds.Contains(e.RouteId) && e.Status != "ok") ||
                    nodes.Any(n => !trunkNodeIds.Contains(n.DeviceId) && n.Status is "disabled" or "unhealthy"))
                {
                    hasOwnIssue = true;
                }

                branchViews.Add(new CorridorBranchView(
                    Label: branchLabels[i],
                    Status: brStatus,
                    HasManual: brHasManual,
                    Nodes: nodes,
                    Edges: edges,
                    Issues: issues));
            }

            int available = branchViews.Count(b => b.Status == "clear");
            string layerStatus = available == branchViews.Count
                ? "clear"
                : available > 0
                    ? "degraded"
                    : branchViews.Any(b => b.Status == "unhealthy") ? "unhealthy" : "blocked";
            bool layerManual = branchViews.Any(b => b.HasManual);

            layerViews.Add(new CorridorLayerView(
                Layer: lw.Layer,
                LanewayId: lw.Id,
                Label: lw.Label,
                Status: layerStatus,
                HasManual: layerManual,
                HasOwnIssue: hasOwnIssue,
                AvailableBranches: available,
                TotalBranches: branchViews.Count,
                Branches: branchViews));
        }

        int clearLayers = layerViews.Count(l => l.Status == "clear");
        int degradedLayers = layerViews.Count(l => l.Status == "degraded");
        int unhealthyLayers = layerViews.Count(l => l.Status == "unhealthy");
        int blockedLayers = layerViews.Count(l => l.Status == "blocked");
        int problemLayers = layerViews.Count(l => l.HasOwnIssue);
        int normalLayers = layerViews.Count - problemLayers;

        string portStatus = clearLayers == layerViews.Count
            ? "clear"
            : clearLayers + degradedLayers > 0
                ? "degraded"
                : unhealthyLayers > 0 ? "unhealthy" : "blocked";
        bool hasManual = trunkNodes.Any(n => n.Status == "manual") || layerViews.Any(l => l.HasManual);

        var portParams = parsedParams.GetValueOrDefault(portId);
        return new CorridorPortView(
            PortId: portId,
            DisplayName: ReadDisplayName(portParams),
            Direction: direction,
            Role: role,
            PortLayer: ReadIntParam(portParams, "layer"),
            ScannerId: scannerId,
            Status: portStatus,
            TrunkStatus: trunkStatus,
            HasManual: hasManual,
            ClearLayers: clearLayers,
            DegradedLayers: degradedLayers,
            UnhealthyLayers: unhealthyLayers,
            BlockedLayers: blockedLayers,
            ProblemLayers: problemLayers,
            NormalLayers: normalLayers,
            TrunkNodes: trunkNodes,
            TrunkEdges: trunkEdges,
            TrunkIssues: trunkIssues,
            Layers: layerViews);
    }

    private static (List<CorridorNodeView> Nodes, List<CorridorEdgeView> Edges, List<CorridorIssueView> Issues)
        EvaluateEdgeSequence(
            List<CorridorRouteInput> edgeList,
            string fallbackSingleNodeId,
            Dictionary<string, CorridorDeviceInput> devices,
            Dictionary<string, JObject?> parsedParams,
            HashSet<int> sharedEdgeIds,
            bool treatAllAsShared)
    {
        var nodes = new List<CorridorNodeView>();
        var edges = new List<CorridorEdgeView>();
        var issues = new List<CorridorIssueView>();

        if (edgeList.Count == 0)
        {
            nodes.Add(BuildNode(fallbackSingleNodeId, devices, parsedParams, issues));
            return (nodes, edges, issues);
        }

        nodes.Add(BuildNode(edgeList[0].Start, devices, parsedParams, issues));
        foreach (var r in edgeList)
        {
            bool isShared = treatAllAsShared || sharedEdgeIds.Contains(r.RouteId);
            edges.Add(BuildEdge(r, isShared, devices, issues));
            nodes.Add(BuildNode(r.End, devices, parsedParams, issues));
        }
        return (nodes, edges, issues);
    }

    private static CorridorNodeView BuildNode(
        string id,
        Dictionary<string, CorridorDeviceInput> devices,
        Dictionary<string, JObject?> parsedParams,
        List<CorridorIssueView> issues)
    {
        if (!devices.TryGetValue(id, out var dev))
        {
            const string unknownMsg = "设备不存在或未上报";
            issues.Add(new CorridorIssueView("device", id, "unhealthy", "DEVICE_OFFLINE", unknownMsg));
            return new CorridorNodeView(id, null, "Unknown", "Offline", true, 0, "unhealthy", "DEVICE_OFFLINE", unknownMsg);
        }

        var displayName = ReadDisplayName(parsedParams.GetValueOrDefault(id));
        var type = dev.Type ?? "Unknown";
        var state = dev.Status?.Trim() ?? string.Empty;

        // 巷道为逻辑终起点，不按物理设备状态误报故障或离线
        if (IsLaneway(dev))
        {
            return new CorridorNodeView(id, displayName, type, state, dev.Enabled, dev.ErrorCode, "ok", null, null);
        }

        if (!dev.Enabled)
        {
            const string text = "设备被禁用";
            issues.Add(new CorridorIssueView("device", id, "disabled", "DEVICE_DISABLED", text));
            return new CorridorNodeView(id, displayName, type, state, false, dev.ErrorCode, "disabled", "DEVICE_DISABLED", text);
        }

        if (string.Equals(state, "Error", StringComparison.OrdinalIgnoreCase))
        {
            var text = dev.ErrorCode != 0 ? $"设备故障（报警码 {dev.ErrorCode}）" : "设备故障";
            issues.Add(new CorridorIssueView("device", id, "unhealthy", "DEVICE_FAULT", text, ErrorCode: dev.ErrorCode != 0 ? dev.ErrorCode : null));
            return new CorridorNodeView(id, displayName, type, state, true, dev.ErrorCode, "unhealthy", "DEVICE_FAULT", text);
        }

        if (state.Length == 0 || string.Equals(state, "Offline", StringComparison.OrdinalIgnoreCase))
        {
            const string text = "设备离线";
            issues.Add(new CorridorIssueView("device", id, "unhealthy", "DEVICE_OFFLINE", text));
            return new CorridorNodeView(id, displayName, type, state.Length == 0 ? "Offline" : state, true, dev.ErrorCode, "unhealthy", "DEVICE_OFFLINE", text);
        }

        if (string.Equals(state, "Hand", StringComparison.OrdinalIgnoreCase))
        {
            const string text = "手动状态（仅提醒）";
            issues.Add(new CorridorIssueView("device", id, "warning", "DEVICE_MANUAL", text));
            return new CorridorNodeView(id, displayName, type, state, true, dev.ErrorCode, "manual", "DEVICE_MANUAL", text);
        }

        return new CorridorNodeView(id, displayName, type, state, true, dev.ErrorCode, "ok", null, null);
    }

    private static CorridorEdgeView BuildEdge(
        CorridorRouteInput r,
        bool isShared,
        Dictionary<string, CorridorDeviceInput> devices,
        List<CorridorIssueView> issues)
    {
        var history = BuildHistory(r);
        bool startDisabled = devices.TryGetValue(r.Start, out var sDev) && !IsLaneway(sDev) && !sDev.Enabled;
        bool endDisabled = devices.TryGetValue(r.End, out var eDev) && !IsLaneway(eDev) && !eDev.Enabled;

        if (!r.Enabled || startDisabled || endDisabled)
        {
            string reasonCode;
            string text;
            if (!r.Enabled)
            {
                if (string.Equals(r.FlagChangeSource, "device", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(r.FlagChangeDevice))
                {
                    reasonCode = "DEVICE_DISABLED";
                    text = $"设备 {r.FlagChangeDevice} 停用连带禁用";
                }
                else
                {
                    reasonCode = "ROUTE_DISABLED";
                    text = !string.IsNullOrWhiteSpace(r.FlagChangedBy)
                        ? $"路径被人工禁用（{r.FlagChangedBy}）"
                        : "路径被人工禁用";
                }
            }
            else
            {
                var who = startDisabled ? r.Start : r.End;
                reasonCode = "DEVICE_DISABLED";
                text = $"设备 {who} 被禁用";
            }
            issues.Add(new CorridorIssueView("route", $"{r.Start} → {r.End}", "disabled", reasonCode, text, RouteId: r.RouteId));
            return new CorridorEdgeView(r.RouteId, r.Start, r.End, r.Enabled, r.Healthy, isShared, "disabled", reasonCode, text, history);
        }

        // 不健康判定（黄虚线）：ROUTE_STATUS == false 或两端任一非 Laneway 设备 Error/Offline
        var badDev = FindUnhealthyEndpoint(r, devices);
        if (!r.Healthy || badDev != null)
        {
            string reasonCode;
            string text;
            long? errCode = null;
            if (badDev != null)
            {
                bool isErr = string.Equals(badDev.Status, "Error", StringComparison.OrdinalIgnoreCase);
                reasonCode = isErr ? "DEVICE_FAULT" : "DEVICE_OFFLINE";
                errCode = isErr && badDev.ErrorCode != 0 ? badDev.ErrorCode : null;
                text = isErr
                    ? errCode.HasValue ? $"设备 {badDev.Id} 故障（报警码 {errCode.Value}）" : $"设备 {badDev.Id} 故障"
                    : $"设备 {badDev.Id} 离线";
            }
            else
            {
                reasonCode = string.Equals(r.HealthChangeState, "offline", StringComparison.OrdinalIgnoreCase)
                    ? "DEVICE_OFFLINE"
                    : "DEVICE_FAULT";
                errCode = r.HealthChangeError;
                var devLabel = !string.IsNullOrWhiteSpace(r.HealthChangeDevice) ? $"设备 {r.HealthChangeDevice} " : "路径 ";
                text = errCode.HasValue
                    ? $"{devLabel}不健康（报警码 {errCode.Value}）"
                    : $"{devLabel}不健康";
            }
            issues.Add(new CorridorIssueView("route", $"{r.Start} → {r.End}", "unhealthy", reasonCode, text, ErrorCode: errCode, RouteId: r.RouteId));
            return new CorridorEdgeView(r.RouteId, r.Start, r.End, true, r.Healthy, isShared, "unhealthy", reasonCode, text, history);
        }

        return new CorridorEdgeView(r.RouteId, r.Start, r.End, true, true, isShared, "ok", null, null, history);
    }

    private static CorridorDeviceInput? FindUnhealthyEndpoint(
        CorridorRouteInput r,
        Dictionary<string, CorridorDeviceInput> devices)
    {
        foreach (var id in new[] { r.Start, r.End })
        {
            if (!devices.TryGetValue(id, out var d) || IsLaneway(d)) continue;
            var st = d.Status?.Trim() ?? string.Empty;
            if (string.Equals(st, "Error", StringComparison.OrdinalIgnoreCase) ||
                st.Length == 0 ||
                string.Equals(st, "Offline", StringComparison.OrdinalIgnoreCase))
            {
                return d;
            }
        }
        return null;
    }

    private static CorridorEdgeHistoryView? BuildHistory(CorridorRouteInput r)
    {
        if (!r.FlagChangedAt.HasValue && !r.HealthChangedAt.HasValue &&
            string.IsNullOrWhiteSpace(r.FlagChangeSource) && string.IsNullOrWhiteSpace(r.HealthChangeState))
        {
            return null;
        }
        return new CorridorEdgeHistoryView(
            FlagChangedAt: FormatTime(r.FlagChangedAt),
            FlagChangeSource: r.FlagChangeSource,
            FlagChangedBy: r.FlagChangedBy,
            FlagChangeDevice: r.FlagChangeDevice,
            HealthChangedAt: FormatTime(r.HealthChangedAt),
            HealthChangeDevice: r.HealthChangeDevice,
            HealthChangeState: r.HealthChangeState,
            HealthChangeError: r.HealthChangeError);
    }

    private static string? FormatTime(DateTime? value) =>
        value is DateTime dt && dt != default
            ? dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
            : null;

    private static List<CorridorRouteInput> CommonPrefixEdges(List<List<CorridorRouteInput>> paths)
    {
        if (paths.Count == 0) return [];
        var first = paths[0];
        var result = new List<CorridorRouteInput>();
        for (int i = 0; i < first.Count; i++)
        {
            var edge = first[i];
            if (paths.All(p => i < p.Count && p[i].Start == edge.Start && p[i].End == edge.End))
                result.Add(edge);
            else
                break;
        }
        return result;
    }

    private static List<CorridorRouteInput> CommonSuffixEdges(List<List<CorridorRouteInput>> paths)
    {
        if (paths.Count == 0) return [];
        var first = paths[0];
        var reversed = new List<CorridorRouteInput>();
        for (int offset = 1; offset <= first.Count; offset++)
        {
            var edge = first[^offset];
            if (paths.All(p => offset <= p.Count && p[^offset].Start == edge.Start && p[^offset].End == edge.End))
                reversed.Add(edge);
            else
                break;
        }
        reversed.Reverse();
        return reversed;
    }

    private static List<string> BuildBranchLabels(
        List<List<CorridorRouteInput>> paths,
        string start,
        string end)
    {
        if (paths.Count == 1) return ["主通路"];
        var nodeSets = paths.Select(p =>
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in p)
            {
                if (e.Start != start && e.Start != end) set.Add(e.Start);
                if (e.End != start && e.End != end) set.Add(e.End);
            }
            return set;
        }).ToList();

        var commonNodes = new HashSet<string>(nodeSets[0], StringComparer.Ordinal);
        for (int i = 1; i < nodeSets.Count; i++)
        {
            commonNodes.IntersectWith(nodeSets[i]);
        }

        var labels = new List<string>(paths.Count);
        for (int i = 0; i < paths.Count; i++)
        {
            var unique = paths[i]
                .Select(e => e.Start)
                .Concat(paths[i].Select(e => e.End))
                .FirstOrDefault(n => n != start && n != end && !commonNodes.Contains(n));
            labels.Add(unique != null ? $"经 {unique}" : $"备选路 {i + 1}");
        }
        return labels;
    }

    private static List<List<CorridorRouteInput>> FindSimplePaths(
        string start,
        string end,
        Dictionary<string, List<CorridorRouteInput>> adjOut,
        HashSet<string> nonPassThrough)
    {
        var results = new List<List<CorridorRouteInput>>();
        if (start == end) return results;

        var queue = new Queue<(string Node, List<string> Nodes, List<CorridorRouteInput> Edges)>();
        queue.Enqueue((start, [start], []));
        int shortestHops = int.MaxValue;
        int guard = 0;

        while (queue.Count > 0 && results.Count < MaxBranchesPerLayer && guard < MaxSearchGuard)
        {
            guard++;
            var (node, nodes, edges) = queue.Dequeue();
            if (edges.Count > MaxHops || (shortestHops < int.MaxValue && edges.Count > shortestHops + 1)) continue;
            if (!adjOut.TryGetValue(node, out var nextEdges)) continue;

            foreach (var edge in nextEdges)
            {
                var next = edge.End;
                if (nodes.Contains(next, StringComparer.Ordinal)) continue;

                var nextEdgesList = new List<CorridorRouteInput>(edges) { edge };
                if (next == end)
                {
                    if (shortestHops == int.MaxValue) shortestHops = nextEdgesList.Count;
                    results.Add(nextEdgesList);
                    if (results.Count >= MaxBranchesPerLayer) break;
                    continue;
                }

                if (nonPassThrough.Contains(next)) continue;
                if (nextEdgesList.Count < MaxHops && (shortestHops == int.MaxValue || nextEdgesList.Count <= shortestHops))
                {
                    var nextNodes = new List<string>(nodes) { next };
                    queue.Enqueue((next, nextNodes, nextEdgesList));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// 备选路只列最短的几条。它们都不在给定子图里、但绕远或排在后面还有路时，把最短的那条补进来，避免误报。
    /// 返回子图里是否有路。
    /// </summary>
    private static bool IncludePath(
        List<List<CorridorRouteInput>> paths,
        string start,
        string end,
        Dictionary<string, List<CorridorRouteInput>> graph,
        HashSet<string> nonPassThrough)
    {
        if (paths.Any(p => p.All(e => graph.TryGetValue(e.Start, out var edges) && edges.Contains(e)))) return true;
        var path = FindShortestPath(start, end, graph, nonPassThrough);
        if (path == null) return false;
        if (paths.Count >= MaxBranchesPerLayer) paths.RemoveAt(paths.Count - 1);
        paths.Add(path);
        return true;
    }

    /// <summary>去掉禁用的路段和设备；allowUnhealthy 为 false 时故障、离线的也去掉（手动状态仍算正常）</summary>
    private static Dictionary<string, List<CorridorRouteInput>> BuildSubgraph(
        IEnumerable<CorridorRouteInput> routes,
        Dictionary<string, CorridorDeviceInput> devices,
        Dictionary<string, JObject?> parsedParams,
        bool allowUnhealthy)
    {
        bool Allowed(string status) => status != "disabled" && (allowUnhealthy || status != "unhealthy");
        bool NodeAllowed(string id) => Allowed(BuildNode(id, devices, parsedParams, []).Status);
        return routes
            .Where(r => Allowed(BuildEdge(r, false, devices, []).Status) && NodeAllowed(r.Start) && NodeAllowed(r.End))
            .OrderBy(r => r.RouteId)
            .GroupBy(r => r.Start, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }

    private static List<CorridorRouteInput>? FindShortestPath(
        string start,
        string end,
        Dictionary<string, List<CorridorRouteInput>> adjOut,
        HashSet<string> nonPassThrough)
    {
        var arrivedBy = new Dictionary<string, CorridorRouteInput>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.Count > 0 && !arrivedBy.ContainsKey(end))
        {
            if (!adjOut.TryGetValue(queue.Dequeue(), out var nextEdges)) continue;
            foreach (var edge in nextEdges)
            {
                if (edge.End == start || (edge.End != end && nonPassThrough.Contains(edge.End))) continue;
                if (arrivedBy.TryAdd(edge.End, edge)) queue.Enqueue(edge.End);
            }
        }
        if (!arrivedBy.ContainsKey(end)) return null;

        var path = new List<CorridorRouteInput>();
        for (var node = end; node != start; node = arrivedBy[node].Start) path.Add(arrivedBy[node]);
        path.Reverse();
        return path;
    }

    private static bool CanReachAnyLaneway(
        string start,
        Dictionary<string, List<CorridorRouteInput>> adjOut,
        HashSet<string> lanewaySet,
        HashSet<string> nonPassThrough)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { start };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!adjOut.TryGetValue(cur, out var nextEdges)) continue;
            foreach (var e in nextEdges)
            {
                if (lanewaySet.Contains(e.End)) return true;
                if (nonPassThrough.Contains(e.End)) continue;
                if (visited.Add(e.End)) queue.Enqueue(e.End);
            }
        }
        return false;
    }

    private static IEnumerable<string> ReachableTerminals(
        string startLaneway,
        Dictionary<string, List<CorridorRouteInput>> adjOut,
        Dictionary<string, int> outDegree,
        HashSet<string> lanewaySet,
        HashSet<string> nonPassThrough,
        Dictionary<string, CorridorDeviceInput> devices)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { startLaneway };
        var queue = new Queue<string>();
        queue.Enqueue(startLaneway);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!adjOut.TryGetValue(cur, out var nextEdges)) continue;
            foreach (var e in nextEdges)
            {
                var next = e.End;
                if (lanewaySet.Contains(next)) continue;
                if (outDegree.GetValueOrDefault(next) == 0)
                {
                    if (devices.TryGetValue(next, out var dev) &&
                        !string.Equals(dev.Type, "Scanner", StringComparison.OrdinalIgnoreCase) &&
                        !IsLaneway(dev))
                    {
                        yield return next;
                    }
                    continue;
                }
                if (nonPassThrough.Contains(next)) continue;
                if (visited.Add(next)) queue.Enqueue(next);
            }
        }
    }

    private static bool IsLaneway(CorridorDeviceInput dev) =>
        string.Equals(dev.Type, "Laneway", StringComparison.OrdinalIgnoreCase);

    private static JObject? ParseJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JObject.Parse(json); }
        catch { return null; }
    }

    private static string? ReadDisplayName(JObject? param)
    {
        return ReadStringParam(param, "displayName") ?? ReadStringParam(param, "name");
    }

    // 设备参数是现场手工维护的 JSON：类型写错时当作没配，不能因为一台设备让整页读不出来
    private static string? ReadStringParam(JObject? param, string key)
    {
        var text = (param?[key] as JValue)?.ToString(CultureInfo.InvariantCulture).Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    // 派单读同一参数时 1 / 0 也算真假，保持一致
    private static bool? ReadBoolParam(JObject? param, string key) => ReadStringParam(param, key)?.ToLowerInvariant() switch
    {
        "true" or "1" => true,
        "false" or "0" => false,
        _ => null
    };

    private static int? ReadIntParam(JObject? param, string key)
    {
        var token = param?[key];
        if (token == null) return null;
        if (int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) && val > 0)
            return val;
        return null;
    }

    private sealed class NaturalIdComparer : IComparer<string>
    {
        public static readonly NaturalIdComparer Instance = new();
        public int Compare(string? x, string? y)
        {
            if (x == y) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            if (long.TryParse(x, out var lx) && long.TryParse(y, out var ly)) return lx.CompareTo(ly);
            return string.Compare(x, y, StringComparison.Ordinal);
        }
    }
}
