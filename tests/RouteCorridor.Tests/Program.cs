using Kean.Application.Query.Implements;

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception($"ASSERT FAILED: {message}");
}

static (List<CorridorDeviceInput> Devices, List<CorridorRouteInput> Routes) BuildSiteFixture()
{
    var devices = new List<CorridorDeviceInput>();
    var routes = new List<CorridorRouteInput>();
    int routeId = 1;

    void AddDev(string id, string type, string status = "Idle", int err = 0, bool enabled = true, string? param = null)
        => devices.Add(new CorridorDeviceInput(id, type, null, param, status, err, enabled));

    void AddChain(params string[] nodes)
    {
        for (int i = 0; i < nodes.Length - 1; i++)
        {
            routes.Add(new CorridorRouteInput(routeId++, nodes[i], nodes[i + 1], true, true, 10));
        }
    }

    // 7 个扫码器绑定的入口站台（12010/32010 通过参数标记空托盘口）
    AddDev("17001", "Scanner", param: "{\"conveyor\":\"12015\"}");
    AddDev("17002", "Scanner", param: "{\"conveyor\":\"12011\"}");
    AddDev("17003", "Scanner", param: "{\"conveyor\":\"12010\",\"role\":\"emptyInbound\"}");
    AddDev("37001", "Scanner", param: "{\"conveyor\":\"32015\"}");
    AddDev("37002", "Scanner", param: "{\"conveyor\":\"32011\"}");
    AddDev("37003", "Scanner", param: "{\"conveyor\":\"32013\"}");
    AddDev("37004", "Scanner", param: "{\"conveyor\":\"32010\",\"emptyPallet\":true}");

    foreach (var id in new[] { "12015", "12017", "12020", "12011", "12013", "12010", "12004", "12008", "12006" })
        AddDev(id, "Conveyor", param: "{\"layer\":1}");
    AddDev("11001", "Rgv", param: "{\"layer\":1}");

    foreach (var id in new[] { "32015", "32017", "32020", "32011", "32012", "32013", "32014", "32010", "32004", "32008" })
        AddDev(id, "Conveyor", param: "{\"layer\":3}");
    AddDev("31001", "Rgv", param: "{\"layer\":3}");

    for (int l = 1; l <= 11; l++)
    {
        AddDev($"18{l:00}", "Laneway", param: $"{{\"layer\":{l}}}");
        AddDev($"{l}2033", "Conveyor");
        AddDev($"{l}2031", "Conveyor");
        AddDev($"{l}2032", "Conveyor");
        AddDev($"{l}2034", "Conveyor");
    }

    AddChain("12015", "12017");
    AddChain("12011", "12013");
    AddChain("32015", "32017");
    AddChain("32011", "32012");
    AddChain("32013", "32014");

    AddChain("12015", "12020", "11001", "12004");
    AddChain("12015", "12020", "11001", "12008");
    AddChain("12011", "11001", "12004");
    AddChain("12011", "11001", "12008");
    AddChain("12015", "12020", "11001", "12010");
    AddChain("12010", "11001", "12004");
    AddChain("12010", "11001", "12008");
    AddChain("12006", "11001", "12011", "12013");

    AddChain("32015", "32020", "31001", "32004");
    AddChain("32015", "32020", "31001", "32008");
    AddChain("32015", "32020", "31001", "32010");
    AddChain("32010", "31001", "32004");
    AddChain("32010", "31001", "32008");
    AddChain("32011", "31001", "32004");
    AddChain("32011", "31001", "32008");
    AddChain("32013", "31001", "32004");
    AddChain("32013", "31001", "32008");

    for (int l = 1; l <= 11; l++)
    {
        AddChain("12004", $"{l}2033", $"18{l:00}");
        AddChain("12008", $"{l}2031", $"18{l:00}");
        AddChain($"18{l:00}", $"{l}2032", "12006");
        AddChain($"18{l:00}", $"{l}2034", "12006");
        AddChain("32004", $"{l}2033", $"18{l:00}");
        AddChain("32008", $"{l}2031", $"18{l:00}");
    }

    AddDev("1001", "FourWayVehicle", status: "Error", err: 999);
    return (devices, routes);
}

var now = DateTimeOffset.Parse("2026-12-21T00:00:00Z");

// Case 1: 完整拓扑全通（7 入口 + 1 出口，每层 2 条备选路，零硬编码编号规则）
{
    var (devs, routes) = BuildSiteFixture();
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    Assert(snap.Summary.InboundPorts == 7, $"Expected 7 inbound, got {snap.Summary.InboundPorts}");
    Assert(snap.Summary.OutboundPorts == 1, $"Expected 1 outbound, got {snap.Summary.OutboundPorts}");
    Assert(snap.Summary.ClearPorts == 8, $"Expected 8 clear ports, got {snap.Summary.ClearPorts}");
    var p12015 = snap.Ports.Single(p => p.PortId == "12015");
    Assert(p12015.Layers.Count == 11, "12015 should have 11 layers");
    Assert(p12015.Layers.All(l => l.TotalBranches == 2 && l.Status == "clear" && !l.HasOwnIssue), "12015 layers should all be clear");
    Assert(p12015.TrunkNodes.Select(n => n.DeviceId).SequenceEqual(["12015", "12020", "11001"]), "12015 trunk mismatch");
    var p12010 = snap.Ports.Single(p => p.PortId == "12010");
    Assert(p12010.Role == "emptyInbound", "12010 should be emptyInbound from scanner param");
    var p12013 = snap.Ports.Single(p => p.PortId == "12013");
    Assert(p12013.Direction == "outbound", "12013 should be outbound");
    Assert(p12013.Layers.Count == 11 && p12013.Layers.Sum(l => l.TotalBranches) == 22, "12013 should have 11 layers and 22 branches");
    Assert(p12013.TrunkNodes.Select(n => n.DeviceId).SequenceEqual(["12006", "11001", "12011", "12013"]), "12013 trunk mismatch");
}

// Case 2: 无扫码器、非标准编号，完全靠拓扑推导入口/出口/巷道
{
    var devs = new List<CorridorDeviceInput>
    {
        new("PORT_IN_A", "Conveyor", null, "{\"displayName\":\"A区入库口\"}", "Idle", 0, true),
        new("CONV_MID", "Conveyor", null, null, "Idle", 0, true),
        new("AISLE_X", "Laneway", null, "{\"displayName\":\"X巷道\"}", "Idle", 0, true),
        new("PORT_OUT_B", "Conveyor", null, null, "Idle", 0, true)
    };
    var routes = new List<CorridorRouteInput>
    {
        new(1, "PORT_IN_A", "CONV_MID", true, true, 10),
        new(2, "CONV_MID", "AISLE_X", true, true, 10),
        new(3, "AISLE_X", "PORT_OUT_B", true, true, 10)
    };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    Assert(snap.Summary.InboundPorts == 1 && snap.Ports.Any(p => p.PortId == "PORT_IN_A" && p.DisplayName == "A区入库口"), "Root node should be discovered as inbound with displayName");
    Assert(snap.Summary.OutboundPorts == 1 && snap.Ports.Any(p => p.PortId == "PORT_OUT_B"), "Terminal node should be discovered as outbound");
    Assert(snap.Ports[0].Layers[0].Label == "X巷道", "Laneway should use displayName");
}

// Case 3: DEVICE_PARAMS.corridorDirection 显式覆盖
{
    var devs = new List<CorridorDeviceInput>
    {
        new("P1", "Conveyor", null, "{\"corridorDirection\":\"none\"}", "Idle", 0, true),
        new("P2", "Conveyor", null, "{\"corridorDirection\":\"inbound\"}", "Idle", 0, true),
        new("A1", "Laneway", null, null, "Idle", 0, true),
    };
    var routes = new List<CorridorRouteInput>
    {
        new(1, "P1", "P2", true, true, 10),
        new(2, "P2", "A1", true, true, 10),
    };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    Assert(snap.Ports.Count == 1 && snap.Ports[0].PortId == "P2", "corridorDirection override should exclude P1 and include P2");
}

// Case 4: 单条备选路设备故障 → 黄（unhealthy）带报警码
{
    var (devs, routes) = BuildSiteFixture();
    int idx = devs.FindIndex(d => d.Id == "72032");
    devs[idx] = devs[idx] with { Status = "Error", ErrorCode = 105 };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12013 = snap.Ports.Single(p => p.PortId == "12013");
    Assert(p12013.Status == "degraded", "12013 should be degraded");
    Assert(p12013.ProblemLayers == 1 && p12013.NormalLayers == 10, "Only layer 7 should have own issue");
    var l7 = p12013.Layers.Single(l => l.Layer == 7);
    Assert(l7.HasOwnIssue && l7.Status == "degraded", "Layer 7 should be degraded with own issue");
    Assert(l7.Branches.Any(b => b.Status == "unhealthy" && b.Issues.Any(i => i.ReasonCode == "DEVICE_FAULT" && i.ErrorCode == 105)), "Should report yellow unhealthy fault 105");
}

// Case 5: 单条备选路人工禁用 → 红（disabled）带变化记录
{
    var (devs, routes) = BuildSiteFixture();
    int idx = routes.FindIndex(r => r.Start == "22034" && r.End == "12006");
    routes[idx] = routes[idx] with
    {
        Enabled = false,
        FlagChangedAt = new DateTime(2026, 12, 21, 10, 0, 0),
        FlagChangeSource = "route",
        FlagChangedBy = "admin"
    };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12013 = snap.Ports.Single(p => p.PortId == "12013");
    var l2 = p12013.Layers.Single(l => l.Layer == 2);
    var badEdge = l2.Branches.SelectMany(b => b.Edges).First(e => e.Start == "22034" && e.End == "12006");
    Assert(badEdge.Status == "disabled" && badEdge.History?.FlagChangedBy == "admin", "Should mark disabled red edge with history");
    Assert(p12013.ProblemLayers == 1 && p12013.NormalLayers == 10, "Only layer 2 should have own issue");
}

// Case 6: 单层双接驳口均坏 → 仅该层 blocked，端口 degraded
{
    var (devs, routes) = BuildSiteFixture();
    int i1 = devs.FindIndex(d => d.Id == "52033");
    int i2 = devs.FindIndex(d => d.Id == "52031");
    devs[i1] = devs[i1] with { Status = "Error", ErrorCode = 201 };
    devs[i2] = devs[i2] with { Enabled = false };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12015 = snap.Ports.Single(p => p.PortId == "12015");
    Assert(p12015.Status == "degraded", "12015 should stay degraded");
    Assert(p12015.BlockedLayers == 1 && p12015.ClearLayers == 10, "Only layer 5 should be blocked");
}

// Case 7: 共用段设备离线 → TrunkStatus=unhealthy、全层 blocked，但各层 HasOwnIssue == false（不触发各层展开）
{
    var (devs, routes) = BuildSiteFixture();
    int idx = devs.FindIndex(d => d.Id == "11001");
    devs[idx] = devs[idx] with { Status = "Offline" };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12013 = snap.Ports.Single(p => p.PortId == "12013");
    Assert(p12013.Status == "blocked" && p12013.TrunkStatus == "unhealthy", "12013 trunk should be unhealthy and port blocked");
    Assert(p12013.ProblemLayers == 0 && p12013.NormalLayers == 11, "Shared trunk fault must NOT mark individual layers as HasOwnIssue");
    Assert(snap.Ports.Single(p => p.PortId == "32015").Status == "clear", "32015 should remain clear");
}

// Case 8: 手动 Hand 仅提醒不算不通
{
    var (devs, routes) = BuildSiteFixture();
    int idx = devs.FindIndex(d => d.Id == "12020");
    devs[idx] = devs[idx] with { Status = "Hand" };
    var snap = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12015 = snap.Ports.Single(p => p.PortId == "12015");
    Assert(p12015.Status == "clear" && p12015.HasManual, "Hand status should warn without blocking");
}

// Case 9: 入库跨层共用边（11001→12004）标记 IsShared=true，且非干线共用节点 12004 故障仍触发展开
{
    var (devs, routes) = BuildSiteFixture();
    var snapOk = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12010Ok = snapOk.Ports.Single(p => p.PortId == "12010");
    var edge11001To12004 = p12010Ok.Layers
        .SelectMany(l => l.Branches)
        .SelectMany(b => b.Edges)
        .First(e => e.Start == "11001" && e.End == "12004");
    Assert(edge11001To12004.IsShared, "11001 -> 12004 must be marked IsShared because it serves all 11 layers");

    int idx = devs.FindIndex(d => d.Id == "12004");
    devs[idx] = devs[idx] with { Status = "Error", ErrorCode = 302 };
    var snapFault = RouteCorridorEvaluator.Evaluate(devs, routes, now);
    var p12010Fault = snapFault.Ports.Single(p => p.PortId == "12010");
    Assert(p12010Fault.ProblemLayers == 11, $"Expected 12004 fault to expose affected layers (11), got {p12010Fault.ProblemLayers}");
    Assert(p12010Fault.Layers.All(l => l.HasOwnIssue), "All layers routed through faulty non-trunk 12004 should have HasOwnIssue=true");
}

Console.WriteLine("RouteCorridor.Tests passed: 9/9 scenarios verified.");
