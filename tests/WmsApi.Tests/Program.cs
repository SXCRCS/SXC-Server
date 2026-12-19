// dotnet run --project tests/WmsApi.Tests
// WMS 对外接口（下任务、取消、改优先级、AGV）：真实控制器、设备域共享服务、寻路、取消 / 改优先级处理器；仓储和 WMS 表是假的，不连数据库、不连设备。
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Repository;
using Kean.Presentation.Rest;
using Kean.Presentation.Rest.Controllers.Public;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using System.Reflection;
using Route = Kean.Domain.Device.Models.Route;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过 " + what);
    Console.WriteLine("通过 " + what);
}

// ---------- 假数据：1 层、11 层两条巷道，出库站台 12006，入库站台 12004 ----------
var cells = new HashSet<string> { "01-08-03", "01-08-05", "11-04-09" };
Route Edge(int id, string a, string b) => new() { Id = id, Start = a, End = b, Weight = 10, Enabled = true, Healthy = true };
Route[] routes = [Edge(1, "1801", "12006"), Edge(2, "1811", "12006"), Edge(3, "12004", "1801"), Edge(4, "12004", "1811")];
var io = new Dictionary<string, JObject>();            // IO_CONTROL：WMS 任务号 → 行
var instructions = new List<Instruction>();            // T_DEVICE_TASK
var rms = new Dictionary<long, RMSTasks>();            // rms_tasks
var log = new List<string>();
bool saveFails = false;

T Fake<T>(Func<string, object[], object> call) where T : class
{
    var p = DispatchProxy.Create<T, Proxy>();
    ((Proxy)(object)p).Call = call;
    return p;
}
var notification = new Notification();
var devices = Fake<IDeviceRepository>((m, a) => m switch
{
    "GetRoutes" => Task.FromResult<IEnumerable<Route>>(routes),
    "GetDevices" => Task.FromResult<IEnumerable<Device>>([new Device { Id = "1801", Type = DeviceType.Laneway }, new Device { Id = "1811", Type = DeviceType.Laneway }]),
    _ => Task.CompletedTask,
});
var instructionRepo = Fake<IInstructionRepository>((m, a) =>
{
    IEnumerable<Instruction> Hit() { var (p, v) = (((string, object)[])a[0])[0]; return instructions.Where(i => Equals(typeof(Instruction).GetProperty(p)!.GetValue(i), v)).ToList(); }
    switch (m)
    {
        case "GetInstructions": return Task.FromResult(Hit());
        case "GetInstruction": return Task.FromResult(Hit().FirstOrDefault());
        case "DeleteInstruction": instructions.RemoveAll(i => ((int[])a[0]).Contains(i.Id)); return Task.CompletedTask;
        case "PrioritizeInstructions": foreach (var i in instructions.Where(i => i.Task == (int)a[0])) i.Priority = (int)a[1]; return Task.CompletedTask;
        default: throw new NotSupportedException(m);
    }
});
var rmsRepo = Fake<IRMSTaskRepository>((m, a) =>
{
    switch (m)
    {
        case "GetRmsTaskByTaskNo": return Task.FromResult(rms.GetValueOrDefault((long)a[0]));
        case "updateRmsStatusBayHand": rms[(long)a[0]].status = (int)a[1]; return Task.FromResult(true);
        case "UpdateAsyncTaskLevel":
            var t = (RMSTasks)a[0];
            if (rms.TryGetValue(t.Task_no, out var row)) row.task_level = t.task_level;
            return Task.FromResult(row != null);
        default: throw new NotSupportedException(m);
    }
});
var cellRepo = Fake<ICellCommonRepository>((m, a) => m switch
{
    "GetCellFromZXY" => Task.FromResult(cells.Contains((string)a[0]) ? new WCSCELL { cell_code = (string)a[0], cell_type = 1 } : null),
    "UpdateRunStatusRms" => throw new InvalidOperationException("没派车的任务不该清车锁"),
    _ => throw new NotSupportedException(m),
});
var wms = Fake<Kean.Domain.Shared.IInterfaceService>((m, a) =>
{
    log.Add($"{a[0]}.{a[1]} {a[2] ?? a[4]}");
    if ((string)a[1] == "DeleteIO") io.Remove(io.First(x => x.Value.Value<int>("Id") == Convert.ToInt32(a[4])).Key);
    if ((string)a[1] == "Cancel") io.Values.First(x => x.Value<int>("Id") == int.Parse((string)a[2]))["Status"] = 900;
    return Task.FromResult<object>(null);
});
var bus = Fake<ICommandBus>((m, a) => (m, a[0]) switch
{
    ("Execute", ManualDeleteCommand c) => ((IRequestHandler<ManualDeleteCommand>)new ManualDeleteCommandHandler(NullLogger<ManualDeleteCommandHandler>.Instance, null, devices, instructionRepo, wms, rmsRepo, cellRepo, null)).Handle(c, default),
    ("Execute", ManualPrioritizeCommand c) => ((IRequestHandler<ManualPrioritizeCommand>)new ManualPrioritizeCommandHandler(null, instructionRepo, rmsRepo)).Handle(c, default),
    _ => throw new NotSupportedException($"{m} {a[0]}"),
});
var input = Fake<Kean.Application.Command.Interfaces.IInterfaceService>((m, a) =>
{
    object response = null;
    Failure failure = null;
    switch ((string)a[1])
    {
        case "GetTasksWhichWaiting": response = new JArray(); break;
        case "GetByManageId": response = io.GetValueOrDefault((string)a[4]); break;
        case "changePriorityWmsTask": io[(string)a[2]]["Priority"] = (string)a[4]; response = 1; break;
        case "CreateTask":
            if (saveFails) { failure = new NotificationEvent(null, "库里的报错原文", "x", null); break; }
            var msg = JObject.Parse((string)a[3]);
            io[(string)msg["taskId"]] = new JObject { ["Id"] = 100 + io.Count, ["Status"] = 0, ["Start"] = msg["startNode"], ["End"] = msg["endNode"] };
            break;
        default: throw new NotSupportedException((string)a[1]);
    }
    return Task.FromResult((response, failure));
});
var services = new ServiceCollection().AddSingleton(devices).BuildServiceProvider();
var shared = new Kean.Domain.Device.SharedService(bus, services, instructionRepo, new WarehouseRepository(null), cellRepo, wms, notification);
var api = new CreateTaskController(NullLogger<CreateTaskController>.Instance, input, bus, null, shared,
    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["whArea"] = "H1" }).Build());

async Task<(int Code, string Msg)> Send(Func<JToken, Task<string>> action, string json)
{
    var r = JObject.Parse(await action(JToken.Parse(json)));
    return ((int)r["code"], (string)r["msg"]);
}
Task<(int Code, string Msg)> Create(string id, int type, string start, string end) => Send(api.CreateTask,
    $$"""{"priority":1,"tasks":[{"taskId":"{{id}}","taskType":{{type}},"whArea":"H1","startNode":"{{start}}","endNode":"{{end}}","containerCode":"C","batchNo":"B","materialCode":"M","materialName":"N"}]}""");

// ---------- 下任务 ----------
Check(await Create("OUT1", 2, "030801", "12006") is (0, _) && (string)io["OUT1"]["Start"] == "01-08-03" && (string)io["OUT1"]["End"] == "12006", "出库到库里实际的站台");
Check(await Create("OUT11", 2, "090411", "12006") is (0, _), "11 层出库按 1811 巷道找路径");
Check(await Create("IN1", 1, "12004", "090411") is (0, _) && (string)io["IN1"]["Start"] == "12004" && (string)io["IN1"]["End"] == "11-04-09", "入库：起点是站台，终点换算成货位");
Check(await Create("MOVE", 3, "030801", "050801") is (0, _), "同层移库");
int count = io.Count;
Check(await Create("X1", 2, "030801", "12101") is (1, var m1) && m1.Contains("没有可用路径"), "不存在的站台：拒绝");
Check(await Create("X2", 1, "012031", "030801") is (1, _) && await Create("X3", 1, "1", "030801") is (1, _), "入库站台写错：拒绝，不报 500");
Check(await Create("X4", 3, "030801", "010198") is (1, "货位 98-01-01 不存在"), "不存在的货位：拒绝");
Check(await Create("X5", 7, "030801", "050801") is (1, _), "未定义的任务类型：拒绝");
Check(await Create("X6", 2, "99030801", "12006") is (1, _) && await Create("X7", 2, "0308", "12006") is (1, _), "8 位、不足 6 位的货位编码：拒绝");
saveFails = true;
Check(await Create("X8", 2, "030801", "12006") is (1, var m8) && !m8.Contains("原文"), "保存失败：返回失败，不带库里的报错原文");
saveFails = false;
Check(io.Count == count && await Create("X8", 2, "030801", "12006") is (0, _), "被拒的都没写库；保存失败后可以重发");

// ---------- 取消 / 改优先级 ----------
void Accepted(string id, long no, int rmsId = 0)
{
    int task = (int)io[id]["Id"];
    io[id]["Status"] = 7;
    instructions.Add(new Instruction { Id = (int)no, Number = (int)no, Task = task, Type = InstructionType.LanewayVirtual, OriginalDevice = "1801", Route = 1 });
    rms[no] = new RMSTasks { Task_no = no, Rms_Id = rmsId, status = 0 };
}
// 别的任务的指令号正好等于 OUT1 的任务号：取消 OUT1 不能误删它
Accepted("MOVE", (int)io["OUT1"]["Id"]);
Check(await Send(api.CancelWmsTask, """{"taskId":"OUT1"}""") is (0, _) && !io.ContainsKey("OUT1") && instructions.Count == 1, "没拆指令的任务：直接删，不误删同号指令");
Check(await Send(api.ChangePriority, """{"taskId":"MOVE","priority":9}""") is (0, _) && instructions[0].Priority == 9 && rms.Values.Single().task_level == 9, "排队中的任务：指令和四向车任务一起改优先级");
Check(await Send(api.CancelWmsTask, """{"taskId":"MOVE"}""") is (0, _) && instructions.Count == 0 && rms.Values.Single().status == 900 && (int)io["MOVE"]["Status"] == 900, "排队中、没派车的任务：删指令，四向车任务标取消");
io["IN1"]["Status"] = 11;
Check(await Send(api.CancelWmsTask, """{"taskId":"IN1"}""") is (1, "当前任务已经执行了") && await Send(api.ChangePriority, """{"taskId":"IN1","priority":3}""") is (1, "当前任务已经执行了"), "已开始执行的不能取消、不能改");
Check(await Send(api.CancelWmsTask, """{"taskId":"NONE"}""") is (1, "任务不存在或已结束") && await Send(api.ChangePriority, """{"taskId":"NONE","priority":3}""") is (1, "任务不存在或已结束"), "不存在的任务：明确返回失败");

// ---------- 非法请求体、异常文本 ----------
foreach (var (name, action) in new (string, Func<JToken, Task<string>>)[] { ("接收", api.CreateTask), ("取消", api.CancelWmsTask), ("改优先级", api.ChangePriority), ("getStationStatus", api.GetStationStatus),
             ("submitAgvStatus", api.SubmitAgvStatus), ("updateStationModel", api.updateStationMode), ("updateTaskPointBack", api.updateTaskPointBack) })
    Check(await Send(action, "[]") is (1, "请求内容格式不对"), $"{name}：请求体是数组时正常返回失败");
Check(await Send(api.ChangePriority, """{"taskId":"IN1","priority":"高"}""") is (1, "请求内容格式不对"), "字段类型不对：正常返回失败");
Check(!(await api.SubmitAgvStatus(JToken.Parse("{}"))).Contains("This word is null"), "submitAgvStatus 不返回占位文字");
Check(await Send(api.SubmitAgvStatus, """{"whArea":"H1","toStation":"1,121"}""") is (1, _), "submitAgvStatus 站台要整个匹配");
var ctx = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor { EndpointMetadata = [] }), []) { Exception = new Exception("内部细节") };
new ExceptionFilter(NullLogger<ExceptionFilter>.Instance).OnException(ctx);
Check(ctx.Result is ContentResult { StatusCode: 500 } r500 && !r500.Content.Contains("内部细节"), "500 不返回异常原文");
Console.WriteLine("WMS 接口检查通过。");

public class Proxy : DispatchProxy
{
    internal Func<string, object[], object> Call;
    protected override object Invoke(MethodInfo m, object[] a) => Call(m!.Name, a);
}
