// dotnet run --project tests/WmsApi.Tests
// WMS 对外接口（下任务、取消、改优先级）：真实控制器、设备域共享服务、寻路、取消 / 改优先级处理器；仓储和 WMS 表是假的，不连数据库、不连设备。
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

// ---------- 取货空：在 RCS 完成指令组，WMS 收到完成 ----------
var rejected = new List<string>();
var completeBus = Fake<ICommandBus>((m, a) => { rejected.Add(m); return Task.CompletedTask; });
var kernel = Fake<Kean.Domain.Shared.IKernelManualPort>((m, a) => m is "get_IsActive" or "Manages" ? true : throw new NotSupportedException(m));
Task Complete(int id) => ((IRequestHandler<ManualCompleteCommand>)new ManualCompleteCommandHandler(NullLogger<ManualCompleteCommandHandler>.Instance, completeBus, devices, instructionRepo, wms, rmsRepo, cellRepo, kernel))
    .Handle(new ManualCompleteCommand { Id = id }, default);
Accepted("OUT11", 2001, rmsId: 1001);
await Complete(-2001);
Check(rejected.Count == 1 && instructions.Count == 1 && rms[2001].status == 0, "车还在做的任务：不能人工完成");
rms[2001].Rms_Id = 0;   // 取货空后内核已解绑
rms[2001].status = 2;
await Complete(-2001);
Check(rejected.Count == 1 && instructions.Count == 0 && rms[2001].status == 900 && log.Last() == $"WMS.Complete {io["OUT11"]["Id"]}", "取货空已解绑：完成指令组，作业作废，WMS 收到完成");

// ---------- 扫码申请：PLC 报条码 → 写申请表，应答 DB2 第 0 字节 = 2 ----------
{
    var applies = new List<object[]>();
    var wmsClient = Fake<Kean.Domain.Interface.RemoteClients.IWmsClient>((m, a) => { if (m != "ApplyTask") throw new NotSupportedException(m); applies.Add(a); return Task.CompletedTask; });
    var apply = new Kean.Domain.Interface.EventHandlers.SyncOutputExecutingEventHandler_Wms_Apply(null, wmsClient, null);
    var events = Fake<IEventBus>((m, a) => apply.Handle(new Kean.Domain.Interface.Events.SyncOutputExecutingEvent { Scope = "WMS", Function = "Apply", Data = JObject.FromObject(a[1]) }, default));
    var scan = new Kean.Domain.Device.EventHandlers.AutoReceiveSuccessEventHandler_Scanner(NullLogger<Kean.Domain.Device.EventHandlers.AutoReceiveSuccessEventHandler_Scanner>.Instance, events);
    var scanner = new Device
    {
        Id = "17001", Type = DeviceType.Scanner, Driver = typeof(Kean.Domain.Device.Drivers.ScannerStandardDriver), Data = new JObject { ["flag"] = 0 },
        Parameter = JObject.Parse("""{"conveyor":12011,"trigger":1,"warehouse":1}""")
    };
    var scanDevices = Fake<IDeviceRepository>((m, a) => m == "GetDevice" ? Task.FromResult(scanner) : Task.CompletedTask);
    var scanBus = Fake<ICommandBus>((m, a) => scan.Handle((Kean.Domain.Device.Events.AutoReceiveSuccessEvent)a[0], default));
    async Task<byte[]> Receive(byte flag)
    {
        var frame = new byte[30];
        frame[0] = flag; frame[1] = 1; frame[5] = 120;
        System.Text.Encoding.ASCII.GetBytes("TP000123").CopyTo(frame, 6);
        var command = new AutoReceiveCommand { Device = "17001", Data = frame };
        await ((IRequestHandler<AutoReceiveCommand>)new AutoReceiveCommandHandler(NullLogger<AutoReceiveCommandHandler>.Instance, services, scanBus, new Notification(), scanDevices)).Handle(command, default);
        scanner.Data = new JObject { ["flag"] = flag };
        return command.Acknowledgment;
    }
    Check(await Receive(0) is null && applies.Count == 0, "扫码器没有新条码：不申请、不应答");
    var ack = await Receive(1);
    Check(applies.Count == 1 && (int)applies[0][0] == 1 && (int)applies[0][1] == 1 && (string)applies[0][2] == "12011" &&
        ((JObject)applies[0][3]).Value<string>("barcode") == "TP000123" && (DateTime)applies[0][4] > DateTime.Now.AddMinutes(-1), "扫码上报：按输送机站台申请一次，带条码和时间");
    Check(ack is { Length: 30 } && ack[0] == 2 && ack.Skip(1).All(b => b == 0), "扫码应答：第 0 字节写 2，其余清零");
    Check(await Receive(1) is [2, ..] && applies.Count == 1, "PLC 还没清标志：只补应答，不重复申请");
    await Receive(2);
    await Receive(1);
    Check(applies.Count == 2, "应答后再次扫码：重新申请");
}

// ---------- 非法请求体、异常文本 ----------
foreach (var (name, action) in new (string, Func<JToken, Task<string>>)[] { ("接收", api.CreateTask), ("取消", api.CancelWmsTask), ("改优先级", api.ChangePriority), ("updateStationModel", api.updateStationMode) })
    Check(await Send(action, "[]") is (1, "请求内容格式不对"), $"{name}：请求体是数组时正常返回失败");
Check(await Send(api.ChangePriority, """{"taskId":"IN1","priority":"高"}""") is (1, "请求内容格式不对"), "字段类型不对：正常返回失败");
var ctx = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor { EndpointMetadata = [] }), []) { Exception = new Exception("内部细节") };
new ExceptionFilter(NullLogger<ExceptionFilter>.Instance).OnException(ctx);
Check(ctx.Result is ContentResult { StatusCode: 500 } r500 && !r500.Content.Contains("内部细节"), "500 不返回异常原文");

// ---------- 手动换层：内核的说明（已下发 / 排队）要一路带到接口 ----------
{
    const string queued = "还没下发：车 1012 的请求在排队";
    var port = Fake<Kean.Domain.Shared.IKernelManualPort>((m, a) => m switch
    {
        "Manages" => true,
        "MoveToLayer" => Task.FromResult((true, queued)),
        _ => throw new NotSupportedException(m),
    });
    var send = new ManualSendCommand { Id = 0, Device = "1012", Type = InstructionType.ElevatorChangeLayer, DestinationCoordinate = "4" };
    await ((IRequestHandler<ManualSendCommand>)new ManualSendCommandHandler(NullLogger<ManualSendCommandHandler>.Instance, null, completeBus, devices, instructionRepo, null, port, null)).Handle(send, default);
    Check(send.Message == queued, "手动换层排队：处理器带出内核的说明");
    var service = Fake<Kean.Application.Command.Interfaces.IDeviceService>((m, a) => m == "ManualInstruction" ? Task.FromResult(((Failure)null, queued)) : throw new NotSupportedException(m));
    var created = (ObjectResult)await new Kean.Presentation.Rest.Controllers.InstructionsController(service, null).ManualCreate("1012", "ElevatorChangeLayer", 0, "", "", "4", null, "");
    Check(created.StatusCode == 201 && JObject.FromObject(created.Value).Value<string>("message") == queued, "手动换层排队：接口 201 返回说明");
}

// ---------- 调度台顶栏：库里的 run_state / paused 是启动时的旧值，接口要给内核实时状态 ----------
async Task<(string, bool)> SiteRuntime(bool running, string runState, bool paused)
{
    var query = Fake<Kean.Application.Query.Interfaces.IKernelQueryService>((m, a) => m == "GetSiteRuntime"
        ? Task.FromResult(new Kean.Application.Query.ViewModels.KernelSiteRuntimeView { SiteId = "SXC", RunState = "Recovering", Paused = false }) : throw new NotSupportedException(m));
    var service = Fake<Kean.Application.Command.Interfaces.IKernelService>((m, a) => m == "Status"
        ? Task.FromResult(new Kean.Domain.Kernel.KernelStatus(running ? "Active" : "Off", running, runState, running, 1, [], [], paused, [], [], null)) : throw new NotSupportedException(m));
    var view = (Kean.Application.Query.ViewModels.KernelSiteRuntimeView)((OkObjectResult)await new Kean.Presentation.Rest.Controllers.KernelController(service, query, null, null).GetSiteRuntime()).Value;
    return (view.RunState, view.Paused);
}
Check(await SiteRuntime(true, "Running", false) is ("Running", false), "恢复结束后显示 Running，不再停在 Recovering");
Check(await SiteRuntime(true, "Running", true) is ("Running", true), "暂停派车后显示已暂停，页面能点恢复");
Check(await SiteRuntime(false, null, false) is ("Stopped", false), "内核没运行时显示 Stopped");
Console.WriteLine("WMS 接口检查通过。");

public class Proxy : DispatchProxy
{
    internal Func<string, object[], object> Call;
    protected override object Invoke(MethodInfo m, object[] a) => Call(m!.Name, a);
}
