// shk：路由工具（只读库，不写库）
//
// 用法（在后端仓库根目录执行）：
//   dotnet run --project tools/RouteTool -- docs/路线链路.txt [--appsettings RCS.Presentation.Rest/appsettings.json] [--sql 输出.sql] [--verbose] [--split [输出.txt]]
//
// 做的事：
//   1. 读链路文件（写法见 docs/路线链路.txt 开头），按层展开，拆成相邻两站一段，去重 → 新的 T_DEVICE_ROUTE。
//   2. 读库里 T_DEVICE_MAIN / T_DEVICE_ROUTE：列出链路里库中没有的设备、新旧路由的增减。
//   3. 用程序里真正的算路算法（RouteStrategy_Dijkstra）在新路由上逐条"起点→终点"试算，
//      和链路文件写的比对；同一起终点文件里有多条写法时，算出其中任意一条都算对。
//   4. 生成替换 SQL（先备份 T_DEVICE_ROUTE 和 DEVICE_ROUTES，再整表替换，并重算各设备的 DEVICE_ROUTES）。
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.Strategies;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json.Linq;

Console.OutputEncoding = Encoding.UTF8;
if (args.Length == 0)
{
    Console.WriteLine("用法：RouteTool <链路文件> [--appsettings <appsettings.json>] [--sql <输出.sql>]");
    return 1;
}
var chainFile = args[0];
string Arg(string name, string fallback)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
}
var settingsFile = Arg("--appsettings", Path.Combine("RCS.Presentation.Rest", "appsettings.json"));
var sqlFile = Arg("--sql", Path.ChangeExtension(chainFile, ".sql"));

// ---------- 1. 解析链路 ----------
var chains = ChainFile.Parse(File.ReadAllLines(chainFile, Encoding.UTF8), out var weight);
var edges = new List<Edge>();
var edgeIndex = new Dictionary<(string, string), Edge>();
foreach (var chain in chains)
{
    for (var i = 1; i < chain.Nodes.Count; i++)
    {
        var key = (chain.Nodes[i - 1], chain.Nodes[i]);
        if (!edgeIndex.TryGetValue(key, out var edge))
        {
            edgeIndex.Add(key, edge = new Edge(edges.Count + 1, key.Item1, key.Item2, chain.Actions[i]));
            edges.Add(edge);
        }
        else if (chain.Actions[i] != null && edge.Action != null && edge.Action != chain.Actions[i])
        {
            Console.WriteLine($"！动作冲突：{key.Item1}→{key.Item2} 配了 [{edge.Action}] 又配了 [{chain.Actions[i]}]（第 {chain.LineNo} 行）");
        }
        else
        {
            edge.Action ??= chain.Actions[i];
        }
    }
}
Console.WriteLine($"链路 {chains.Count} 条（展开后），路由边 {edges.Count} 条，默认权重 {weight}。");

// ---------- 2. 读库 ----------
var connectionString = JObject.Parse(File.ReadAllText(settingsFile))["Database"]?["Default"]?.Value<string>("ConnectionString")
    ?? throw new InvalidOperationException($"{settingsFile} 里没有 Database:Default:ConnectionString");
var devices = new List<Device>();
var oldRoutes = new List<(int Id, string Start, string End, string Check, string Action)>();
using (var connection = new SqlConnection(connectionString))
{
    connection.Open();
    using (var cmd = new SqlCommand("SELECT DEVICE_ID, DEVICE_TYPE, DEVICE_PARAMS, DEVICE_DRIVER, DEVICE_LOADED, DEVICE_FLAG FROM T_DEVICE_MAIN", connection))
    using (var reader = cmd.ExecuteReader())
    {
        while (reader.Read())
        {
            JObject parameter;
            try { parameter = JObject.Parse(reader.IsDBNull(2) ? "{}" : reader.GetString(2)); } catch { parameter = new JObject(); }
            devices.Add(new Device
            {
                Id = reader.GetString(0),
                Type = Enum.TryParse<DeviceType>(reader.IsDBNull(1) ? "" : reader.GetString(1), out var t) ? t : DeviceType.Conveyor,
                Parameter = parameter,
                Driver = reader.IsDBNull(3) ? null : Kean.Domain.Device.Drivers.Factory.LoadDriverType(reader.GetString(3)),
                Loaded = reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                Enabled = !reader.IsDBNull(5) && reader.GetBoolean(5),
                Routes = [],
                Locked = []
            });
        }
    }
    using (var cmd = new SqlCommand("SELECT ROUTE_ID, ROUTE_START, ROUTE_END, ROUTE_CHECK, ROUTE_ACTION FROM T_DEVICE_ROUTE", connection))
    using (var reader = cmd.ExecuteReader())
    {
        while (reader.Read())
        {
            oldRoutes.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
    }
}
var deviceIds = devices.Select(d => d.Id).ToHashSet();
var nodes = edges.SelectMany(e => new[] { e.Start, e.End }).Select(n => n.TrimEnd('*')).Distinct().ToList();
var missing = nodes.Where(n => !deviceIds.Contains(n)).ToList();
Console.WriteLine();
Console.WriteLine(missing.Count == 0 ? "链路里的设备在 T_DEVICE_MAIN 里都有。" : $"！T_DEVICE_MAIN 里没有的设备（{missing.Count}）：{string.Join("、", missing)}");
var rgv = nodes.Where(n => devices.FirstOrDefault(d => d.Id == n)?.Type == DeviceType.Rgv).ToList();
Console.WriteLine($"链路里的穿梭车：{(rgv.Count > 0 ? string.Join("、", rgv) : "无（DEVICE_TYPE 不是 Rgv）")}");

var oldSet = oldRoutes.Select(r => (r.Start, r.End)).ToHashSet();
var newSet = edges.Select(e => (e.Start, e.End)).ToHashSet();
Console.WriteLine($"库里现有路由 {oldRoutes.Count} 条：保留 {oldSet.Count(newSet.Contains)} 条（编号、权重、启用状态、ROUTE_CHECK、ROUTE_ACTION 都不动；链路文件里写了 [动作] 的边会改 ROUTE_ACTION），删除 {oldSet.Count(r => !newSet.Contains(r))} 条；新增 {newSet.Count(r => !oldSet.Contains(r))} 条。");
// 已有的边沿用原编号，新边接着最大编号往后排
var oldIds = oldRoutes.GroupBy(r => (r.Start, r.End)).ToDictionary(g => g.Key, g => g.Min(r => r.Id));
var nextId = oldRoutes.Count == 0 ? 0 : oldRoutes.Max(r => r.Id);
var oldByKey = oldRoutes.GroupBy(r => (r.Start, r.End)).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).First());
foreach (var e in edges)
{
    e.Id = oldIds.TryGetValue((e.Start, e.End), out var id) ? id : ++nextId;
    if (oldByKey.TryGetValue((e.Start, e.End), out var old))
    {
        e.Check = old.Check;
        e.DbAction = old.Action;
    }
}

// ---------- 3. 试算 ----------
var routes = edges.Select(e => new Route { Id = e.Id, Start = e.Start, End = e.End, Weight = weight, Load = 0, Healthy = true, Enabled = true, Check = e.Check, Action = e.Action ?? e.DbAction }).ToList();
var strategy = new RouteStrategy_Dijkstra(FakeDeviceRepository.Create(routes, devices));
var expected = chains.GroupBy(c => (c.Nodes[0], c.Nodes[^1])).ToDictionary(g => g.Key, g => g.Select(c => string.Join("-", c.Nodes)).ToHashSet());
int ok = 0, bad = 0, alternative = 0;
var verbose = args.Contains("--verbose");
Console.WriteLine();
Console.WriteLine("试算（起点→终点，用程序里的算路算法）：");
foreach (var chain in chains)
{
    var path = (await strategy.FindRoutes(chain.Nodes[0], chain.Nodes[^1])).ToList();
    var text = path.Count == 0 ? "" : string.Join("-", new[] { path[0].Start }.Concat(path.Select(p => p.End)));
    var mine = string.Join("-", chain.Nodes);
    if (text == mine)
    {
        ok++;
    }
    else if (expected[(chain.Nodes[0], chain.Nodes[^1])].Contains(text))
    {
        ok++;
        alternative++;
        if (verbose)
        {
            Console.WriteLine($"  第{chain.LineNo}行 {mine}\n      同起终点有多条写法，算出的是另一条：{text}");
        }
    }
    else
    {
        bad++;
        Console.WriteLine($"  ✗ 第{chain.LineNo}行 期望 {mine}\n      算出 {(text == "" ? "（无路径）" : text)}");
    }
}
Console.WriteLine($"试算结果：符合 {ok} 条（其中 {alternative} 条同起终点文件里有多条写法，算出的是另一条，加 --verbose 列出），不符合 {bad} 条。");

// ---------- 4. 生成 SQL ----------
var stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
var sql = new StringBuilder();
sql.AppendLine($"-- 由 tools/RouteTool 根据 {Path.GetFileName(chainFile)} 生成，{DateTime.Now:yyyy-MM-dd HH:mm}");
sql.AppendLine($"-- 路由 {edges.Count} 条：库里已有的边保留不动（含 ROUTE_CHECK），删掉链路里没有的边，只插入新边；并重算 T_DEVICE_MAIN.DEVICE_ROUTES（起点、终点设备都登记）。");
sql.AppendLine("SET XACT_ABORT ON;");
sql.AppendLine($"IF OBJECT_ID('T_DEVICE_ROUTE_BAK_{stamp}') IS NULL SELECT * INTO T_DEVICE_ROUTE_BAK_{stamp} FROM T_DEVICE_ROUTE;");
sql.AppendLine($"IF OBJECT_ID('T_DEVICE_MAIN_ROUTES_BAK_{stamp}') IS NULL SELECT DEVICE_ID, DEVICE_ROUTES INTO T_DEVICE_MAIN_ROUTES_BAK_{stamp} FROM T_DEVICE_MAIN;");
sql.AppendLine("BEGIN TRAN;");
var keepIds = edges.Where(e => oldSet.Contains((e.Start, e.End))).Select(e => e.Id).ToList();
sql.AppendLine(keepIds.Count == 0
    ? "DELETE FROM T_DEVICE_ROUTE;"
    : $"DELETE FROM T_DEVICE_ROUTE WHERE ROUTE_ID NOT IN ({string.Join(",", keepIds)});");
foreach (var e in edges.Where(e => !oldSet.Contains((e.Start, e.End))))
{
    sql.AppendLine($"INSERT INTO T_DEVICE_ROUTE (ROUTE_ID, ROUTE_START, ROUTE_END, ROUTE_WEIGHT, ROUTE_LOAD, ROUTE_STATUS, ROUTE_FLAG, ROUTE_ACTION, CREATE_TIME, UPDATE_TIME) VALUES ({e.Id}, '{e.Start}', '{e.End}', {weight}, 0, 1, 1, {(e.Action != null ? $"'{e.Action}'" : "NULL")}, GETDATE(), GETDATE());");
}
// 链路文件里写了 [动作] 的已有边：更新动作配方
foreach (var e in edges.Where(e => oldSet.Contains((e.Start, e.End)) && e.Action != null && e.Action != e.DbAction))
{
    sql.AppendLine($"UPDATE T_DEVICE_ROUTE SET ROUTE_ACTION = '{e.Action}', UPDATE_TIME = GETDATE() WHERE ROUTE_ID = {e.Id};");
}
sql.AppendLine("UPDATE T_DEVICE_MAIN SET DEVICE_ROUTES = '';");
foreach (var group in edges
    .SelectMany(e => new[] { (Device: e.Start.TrimEnd('*'), e.Id), (Device: e.End.TrimEnd('*'), e.Id) })
    .GroupBy(x => x.Device)
    .Where(g => deviceIds.Contains(g.Key)))
{
    sql.AppendLine($"UPDATE T_DEVICE_MAIN SET DEVICE_ROUTES = '{string.Join(",", group.Select(x => x.Id).Distinct().OrderBy(i => i))}' WHERE DEVICE_ID = '{group.Key}';");
}
sql.AppendLine("COMMIT;");
File.WriteAllText(sqlFile, sql.ToString(), new UTF8Encoding(true));
Console.WriteLine();
Console.WriteLine($"SQL 已生成：{Path.GetFullPath(sqlFile)}（未执行）");

// ---------- 5. 拆分试算（--split）：用库里的设备配置和程序里的驱动，模拟生成 T_DEVICE_TASK，不写库 ----------
var splitIndex = Array.IndexOf(args, "--split");
if (splitIndex >= 0)
{
    var splitFile = splitIndex + 1 < args.Length && !args[splitIndex + 1].StartsWith("--") ? args[splitIndex + 1] : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(chainFile)), "拆分试算.txt");
    var services = new ToolServices(FakeDeviceRepository.Create(routes, devices));
    var byId = devices.ToDictionary(d => d.Id);
    var report = new StringBuilder();
    report.AppendLine($"拆分试算（{DateTime.Now:yyyy-MM-dd HH:mm}）：按库里当前的 T_DEVICE_MAIN 配置和程序里的驱动，模拟 AutoGenerateCommandHandler 生成 T_DEVICE_TASK，不写库。");
    report.AppendLine("巷道起终点用示例货位（层-05-05）代替 WMS 给的真实货位。");
    var problems = 0;
    foreach (var chain in chains.DistinctBy(c => (c.Nodes[0], c.Nodes[^1])))
    {
        var start = chain.Nodes[0];
        var end = chain.Nodes[^1];
        string Key(string id) => byId.TryGetValue(id.TrimEnd('*'), out var d) && d.Type == DeviceType.Laneway
            ? $"{d.Parameter.Value<int?>("layer") ?? 0:00}-05-05"
            : id;
        var path = (await strategy.FindRoutes(start, end)).ToList();
        report.AppendLine();
        report.AppendLine($"【{start} → {end}】路线：{(path.Count == 0 ? "无" : string.Join("-", new[] { path[0].Start }.Concat(path.Select(p => p.End))))}");
        try
        {
            var list = await Splitter.Split(path, Key(start), Key(end), byId, services);
            if (list.Count == 0)
            {
                report.AppendLine("  ！未生成任何指令");
                problems++;
            }
            for (var i = 0; i < list.Count; i++)
            {
                list[i].Index = i;
            }
            for (var i = 0; i < list.Count; i++)
            {
                var ins = list[i];
                var check = await Kean.Domain.Device.Checks.SendCheckRules.Build(ins, list, id => Task.FromResult(routes.FirstOrDefault(r => r.Id == id)), id => Task.FromResult(byId.GetValueOrDefault(id ?? "")));
                var warn = Splitter.Warn(ins, byId);
                if (warn != null) problems++;
                report.AppendLine($"  {i + 1}. 执行【{ins.OriginalDevice}】 {ins.Type}（命令字 {(int)ins.Type % 10}） 目标【{ins.DestinationDevice}】"
                    + (string.IsNullOrEmpty(ins.OriginalCoordinate) ? "" : $" 起点坐标 {ins.OriginalCoordinate}")
                    + (string.IsNullOrEmpty(ins.DestinationCoordinate) ? "" : $" 终点坐标 {ins.DestinationCoordinate}")
                    + $" 路由边 {ins.Route}" + (warn != null ? $"   ！{warn}" : ""));
                if (!string.IsNullOrEmpty(check))
                {
                    report.AppendLine($"       发送检测：{check}");
                }
            }
        }
        catch (Exception ex)
        {
            problems++;
            report.AppendLine($"  ！拆分出错：{ex.GetBaseException().Message}");
        }
    }
    File.WriteAllText(splitFile, report.ToString(), new UTF8Encoding(true));
    Console.WriteLine();
    Console.WriteLine($"拆分试算：{chains.DistinctBy(c => (c.Nodes[0], c.Nodes[^1])).Count()} 组起终点，可疑 {problems} 处，结果在 {Path.GetFullPath(splitFile)}");
}
return bad == 0 && missing.Count == 0 ? 0 : 2;

/// <summary>和 AutoGenerateCommandHandler 里"拆分指令"那段一致（改那边要同步改这里）</summary>
static class Splitter
{
    public static async Task<List<Instruction>> Split(List<Route> path, string originalKey, string destinationKey, Dictionary<string, Device> devices, IServiceProvider services)
    {
        var instructions = new List<Instruction>();
        Device backward = null;
        Route backwardRoute = null;
        string pickupWithoutSend = null;
        foreach (var item in path)
        {
            var device = devices[item.Start.TrimEnd('*')];
            var forward = devices[item.End.TrimEnd('*')];
            var driver = Kean.Domain.Device.Drivers.Factory.CreateDriverInstance(device.Driver ?? throw new InvalidOperationException($"{device.Id} 的 DEVICE_DRIVER 找不到"), services);
            var action = !string.IsNullOrWhiteSpace(item.Action) ? item.Action
                : device.Type == DeviceType.Rgv && pickupWithoutSend == device.Id ? "S3" : null;
            if (action != null)
            {
                var built = Kean.Domain.Device.Checks.RouteAction.Build(item, device, forward, action, out var actionError)
                    ?? throw new InvalidOperationException($"路由边 {item.Start}→{item.End} 的动作配方 {action} 有误：{actionError}");
                instructions.AddRange(built);
                foreach (var b in built)
                {
                    if (b.Type == InstructionType.RgvPickup)
                    {
                        pickupWithoutSend = b.OriginalDevice;
                    }
                    else if (b.Type == InstructionType.RgvSend && b.OriginalDevice == pickupWithoutSend)
                    {
                        pickupWithoutSend = null;
                    }
                }
                backward = device;
                backwardRoute = item;
                continue;
            }
            pickupWithoutSend = null;
            if (driver is Kean.Domain.Device.Drivers.IBackwardAwareDriver backwardAware)
            {
                foreach (var i in await backwardAware.GenerateInstructions(new(originalKey, device), new(destinationKey, forward), backward))
                {
                    i.Route = backward != null && backwardRoute != null && i.DestinationDevice == backward.Id ? backwardRoute.Id : item.Id;
                    instructions.Add(i);
                }
            }
            else
            {
                foreach (var i in await driver.GenerateInstructions(new(originalKey, device), new(destinationKey, forward)))
                {
                    i.Route = item.Id;
                    instructions.Add(i);
                }
            }
            backward = device;
            backwardRoute = item;
        }
        return instructions;
    }

    /// <summary>看起来不对的指令</summary>
    public static string Warn(Instruction i, Dictionary<string, Device> devices)
    {
        devices.TryGetValue(i.DestinationDevice ?? "", out var target);
        if (i.Type == InstructionType.ConveyorSend && target?.Type == DeviceType.Laneway)
        {
            return $"输送机直接送出到巷道 {target.Id}，四向车不会接；入库接驳口要用 ConveyorStationDualDriver / ConveyorStationInDriver 并配 pickCoordinate";
        }
        if (i.Type == InstructionType.LanewayVirtual && (string.IsNullOrEmpty(i.OriginalCoordinate) || string.IsNullOrEmpty(i.DestinationCoordinate)))
        {
            return "四向车指令缺坐标：接驳口输送机要配 pickCoordinate / dropCoordinate";
        }
        return null;
    }
}

/// <summary>给驱动用的服务（只有设备仓库）</summary>
class ToolServices(IDeviceRepository repository) : IServiceProvider
{
    public object GetService(Type serviceType) => serviceType == typeof(IDeviceRepository) ? repository : null;
}

/// <summary>链路文件解析</summary>
static class ChainFile
{
    public static List<Chain> Parse(string[] lines, out int weight)
    {
        var result = new List<Chain>();
        var layers = Enumerable.Range(1, 1).ToList();
        weight = 10;
        for (var no = 1; no <= lines.Length; no++)
        {
            var line = lines[no - 1];
            var hash = line.IndexOf('#');
            if (hash >= 0) line = line[..hash];
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("@layers", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(line, @"(\d+)\s*-\s*(\d+)");
                layers = Enumerable.Range(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value) - int.Parse(m.Groups[1].Value) + 1).ToList();
                continue;
            }
            if (line.StartsWith("@weight", StringComparison.OrdinalIgnoreCase))
            {
                weight = int.Parse(Regex.Match(line, @"\d+").Value);
                continue;
            }
            var perLayer = line.Contains("{L}") || line.Contains("{LL}");
            foreach (var layer in perLayer ? layers : [0])
            {
                var text = line.Replace("{LL}", layer.ToString("00")).Replace("{L}", layer.ToString());
                var chain = new Chain { LineNo = no };
                foreach (var raw in text.Split('-', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var m = Regex.Match(raw, @"^(?:\[([^\]]*)\])?\s*(\d+\*?)$");
                    if (!m.Success)
                    {
                        throw new FormatException($"第 {no} 行无法识别：{raw}");
                    }
                    chain.Nodes.Add(m.Groups[2].Value);
                    chain.Actions.Add(m.Groups[1].Success ? m.Groups[1].Value : null);
                }
                if (chain.Nodes.Count < 2)
                {
                    throw new FormatException($"第 {no} 行至少要有起点和终点");
                }
                result.Add(chain);
            }
        }
        return result;
    }
}

class Chain
{
    public int LineNo;
    public List<string> Nodes = [];
    public List<string> Actions = [];
}

class Edge(int id, string start, string end, string action)
{
    public string Check;
    public string DbAction;
    public int Id = id;
    public string Start = start;
    public string End = end;
    public string Action = action;
}

/// <summary>只实现算路要用的两个方法的设备仓库</summary>
public class FakeDeviceRepository : DispatchProxy
{
    private List<Route> _routes;
    private List<Device> _devices;

    public static IDeviceRepository Create(List<Route> routes, List<Device> devices)
    {
        var proxy = Create<IDeviceRepository, FakeDeviceRepository>();
        var fake = (FakeDeviceRepository)(object)proxy;
        fake._routes = routes;
        fake._devices = devices;
        return proxy;
    }

    protected override object Invoke(MethodInfo method, object[] args) => method.Name switch
    {
        nameof(IDeviceRepository.GetRoutes) when args.Length == 0 => Task.FromResult<IEnumerable<Route>>(_routes
            .Select(r => new Route { Id = r.Id, Start = r.Start, End = r.End, Weight = r.Weight, Load = r.Load, Healthy = r.Healthy, Enabled = r.Enabled, Check = r.Check, Action = r.Action })
            .ToList()),
        nameof(IDeviceRepository.GetDevices) when args.Length == 0 => Task.FromResult<IEnumerable<Device>>(_devices),
        nameof(IDeviceRepository.GetDevice) when args.Length == 1 && args[0] is string id => Task.FromResult(_devices.FirstOrDefault(d => d.Id == id)),
        nameof(IDeviceRepository.GetRoute) when args.Length == 1 && args[0] is int rid => Task.FromResult(_routes.FirstOrDefault(r => r.Id == rid)),
        _ => throw new NotSupportedException(method.Name)
    };
}
