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

if (args is ["db"]) { await DbParameterTests.RunAsync(Check); return; }   // 只跑数据库参数这一组
if (args is ["round3"]) { await FifthRound3Tests.RunAsync(Check); return; }   // 只跑第五轮第 3 轮（出错怎么处理）这一组
if (args is ["round5"]) { await FifthRound5Tests.RunAsync(Check); return; }   // 只跑第五轮第 5 轮（输送机、穿梭车、连接）这一组
if (args is ["flow"]) { await InstructionFlowTests.RunAsync(Check); return; }   // 只跑设备指令状态、整单完成和取消、后台事件这一组
// ---------- 假数据：1 层、11 层两条巷道，出库站台 12006，入库站台 12004 ----------
var cells = new HashSet<string> { "01-08-03", "01-08-05", "11-04-09" };
Route Edge(int id, string a, string b) => new() { Id = id, Start = a, End = b, Weight = 10, Enabled = true, Healthy = true };
Route[] routes = [Edge(1, "1801", "12006"), Edge(2, "1811", "12006"), Edge(3, "12004", "1801"), Edge(4, "12004", "1811")];
var io = new Dictionary<string, JObject>();            // IO_CONTROL：WMS 任务号 → 行
var instructions = new List<Instruction>();            // T_DEVICE_TASK
var rms = new Dictionary<long, RMSTasks>();            // rms_tasks
var log = new List<string>();
bool saveFails = false;
TaskCompletionSource slowFind = null;                  // 不为空：下一次按任务号查控制单先不返回
int inserted = 0;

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
        case "UpdateState": var hit = instructions.FirstOrDefault(i => i.Id == (int)a[0] && ((InstructionState[])a[2]).Contains(i.State)); if (hit != null) hit.State = (InstructionState)a[1]; return Task.FromResult(hit != null);
        case "PrioritizeInstructions": foreach (var i in instructions.Where(i => i.Task == (int)a[0])) i.Priority = (int)a[1]; return Task.CompletedTask;
        default: throw new NotSupportedException(m);
    }
});
var rmsRepo = Fake<IRMSTaskRepository>((m, a) =>
{
    switch (m)
    {
        case "GetRmsTaskByTaskNo": return Task.FromResult(rms.GetValueOrDefault((long)a[0]));
        case "updateRmsStatusBayHand": rms[(long)a[0]].status = (int)a[1]; if (a[2] != null) rms[(long)a[0]].remark = (string)a[2]; return Task.FromResult(true);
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
    if ((string)a[1] == "changePriorityWmsTask") { io[(string)a[2]]["Priority"] = (string)a[4]; return Task.FromResult<object>(1); }
    if ((string)a[1] == "Cancel") io.Values.First(x => x.Value<int>("Id") == int.Parse((string)a[2]))["Status"] = 900;
    return Task.FromResult<object>(null);
});
var bus = Fake<ICommandBus>((m, a) => (m, a[0]) switch
{
    ("Execute", ManualDeleteCommand c) => ((IRequestHandler<ManualDeleteCommand>)new ManualDeleteCommandHandler(NullLogger<ManualDeleteCommandHandler>.Instance, null, devices, instructionRepo, wms, rmsRepo, cellRepo, null)).Handle(c, default),
    ("Execute", ManualPrioritizeCommand c) => ((IRequestHandler<ManualPrioritizeCommand>)new ManualPrioritizeCommandHandler(null, instructionRepo, rmsRepo, wms)).Handle(c, default),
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
        case "CreateTask":
            if (saveFails) { failure = new NotificationEvent(null, "库里的报错原文", "x", null); break; }
            inserted++;
            var msg = JObject.Parse((string)a[3]);
            io[(string)msg["taskId"]] = new JObject { ["Id"] = 100 + io.Count, ["Status"] = 0, ["Start"] = msg["startNode"], ["End"] = msg["endNode"] };
            break;
        default: throw new NotSupportedException((string)a[1]);
    }
    if ((string)a[1] == "GetByManageId" && slowFind is { } slow)
    {
        slowFind = null;
        return Task.Run(async () => { await slow.Task; return (response, failure); });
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

// 同一单同时推两次：第一次查完还没建，第二次就来了
inserted = 0;
var finding = slowFind = new TaskCompletionSource();
var first = Create("TWICE", 2, "030801", "12006");
var second = await Create("TWICE", 2, "030801", "12006");
finding.SetResult();
Check(await first is (0, _) && second is (1, var again) && again.Contains("重发") && inserted == 1, $"同一单同时推两次：只建一张控制单，后到的回“请重发”（建了 {inserted} 张）");
slowFind = null;
Check(await Create("TWICE", 2, "030801", "12006") is (0, _) && inserted == 1, "重发时已经建好了：回成功，不再建");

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
    .Handle(new ManualCompleteCommand { Id = id, Operator = "zhang" }, default);
Accepted("OUT11", 2001, rmsId: 1001);
await Complete(-2001);
Check(rejected.Count == 1 && instructions.Count == 1 && rms[2001].status == 0, "车还在做的任务：不能人工完成");
rms[2001].Rms_Id = 0;   // 取货空后内核已解绑
rms[2001].status = 2;
await Complete(-2001);
Check(rejected.Count == 1 && instructions.Count == 0 && rms[2001].status == 901 && rms[2001].remark == "完成人：zhang" && log.Last() == $"WMS.Complete {io["OUT11"]["Id"]}", "取货空已解绑：完成指令组，作业作废，WMS 收到完成");

// ---------- 出库已解绑，货已人工放到输送机：完成四向车段，后面的输送段继续 ----------
{
    int order = (int)io["OUT11"]["Id"];
    instructions.Clear(); log.Clear();
    instructions.Add(new Instruction { Id = 2001, Number = 2001, Task = order, Index = 0, Type = InstructionType.LanewayVirtual, State = InstructionState.Sent, OriginalDevice = "1801" });
    instructions.Add(new Instruction { Id = 2002, Number = 2002, Task = order, Index = 1, Type = InstructionType.ConveyorSend, State = InstructionState.Created, OriginalDevice = "12004" });
    rms[2001].status = 3; rms[2001].remark = null;
    await Complete(2001);
    Check(instructions.Select(i => i.State).SequenceEqual([InstructionState.Completed, InstructionState.Ready]) && rms[2001].status == 901 && log.SequenceEqual([$"WMS.VehicleComplete {order}"]),
        "完成本段：输送段置 Ready，工单记人工完成，WMS 收到四向车已放货（12），不报整单完成");
    // 入库：四向车是最后一段，完成本段就是整单完成
    instructions.Clear(); log.Clear();
    instructions.Add(new Instruction { Id = 2002, Number = 2002, Task = order, Index = 0, Type = InstructionType.ConveyorSend, State = InstructionState.Completed, OriginalDevice = "12004" });
    instructions.Add(new Instruction { Id = 2001, Number = 2001, Task = order, Index = 1, Type = InstructionType.LanewayVirtual, State = InstructionState.Sent, OriginalDevice = "1801" });
    await Complete(2001);
    Check(instructions.Count == 0 && log.SequenceEqual([$"WMS.Complete {order}"]), "四向车是最后一段：完成后整组结束，WMS 收到完成");
}

// ---------- 固定设备任务页：取消本段 / 取消整单 ----------
{
    const int Order = 7000;
    var cancelBus = Fake<ICommandBus>((m, a) => { rejected.Add($"{a[1]} {a[2]}"); return Task.CompletedTask; });
    string operatorName = null;
    var cancelWms = Fake<Kean.Domain.Shared.IInterfaceService>((m, a) => { log.Add($"{a[0]}.{a[1]} {a[2]}"); operatorName = (string)a[3]; return Task.FromResult<object>(null); });
    async Task<ManualDeleteCommand> Cancel(int id)
    {
        rejected.Clear(); log.Clear(); operatorName = null;
        var c = new ManualDeleteCommand { Id = id, Operator = "admin" };
        await ((IRequestHandler<ManualDeleteCommand>)new ManualDeleteCommandHandler(NullLogger<ManualDeleteCommandHandler>.Instance, cancelBus, devices, instructionRepo, cancelWms, rmsRepo, cellRepo, kernel)).Handle(c, default);
        return c;
    }
    void Group(int vehicle, params (bool Car, InstructionState State)[] legs)
    {
        instructions.Clear(); rms.Clear();
        for (int i = 0; i < legs.Length; i++)
        {
            bool sent = legs[i].State is not (InstructionState.Created or InstructionState.Ready);
            instructions.Add(new Instruction { Id = 51 + i, Index = i, Task = Order, Number = sent ? 5001 + i : 0, Barcode = "TP7", OriginalDevice = "D" + i, State = legs[i].State,
                Type = legs[i].Car ? InstructionType.LanewayVirtual : InstructionType.ConveyorSend });
            if (legs[i].Car && sent && legs[i].State != InstructionState.Completed) rms[5001 + i] = new RMSTasks { Task_no = 5001 + i, Rms_Id = vehicle };
        }
    }
    bool Ended() => instructions.Count == 0 && rejected.Count == 0 && log.SequenceEqual([$"WMS.Cancel {Order}"]) && operatorName == "取消人：admin";
    const InstructionState Created = InstructionState.Created, Ready = InstructionState.Ready, Sent = InstructionState.Sent, Finished = InstructionState.Completed;

    Group(0, (false, Ready), (true, Created));
    var done = await Cancel(51);
    Check(Ended() && done is { Whole: true, Control: Order, Barcode: "TP7" }, "入库取消输送段：整单取消，不激活四向车，WMS 收到 900 和取消人");
    Group(0, (false, Finished), (true, Sent));
    await Cancel(-52);
    Check(Ended() && rms[5002].status == 900, "四向车段取消整单：还没派车的工单一起作废");
    Group(0, (true, Sent));
    await Cancel(-51);
    Check(Ended() && rms[5001].status == 900, "移库任务取消整单");
    Group(1001, (true, Sent), (false, Created));
    await Cancel(-52);
    Check(instructions.Count == 2 && rms[5001].status == 0 && log.Count == 0 && rejected.Single().Contains("1001"), "已派车：拒绝取消整单，什么都不改");
    await Cancel(52);
    Check(instructions.Count == 2 && log.Count == 0 && rejected.Count == 1, "出库最后一段，四向车还没做完：拒绝取消本段");
    Group(0, (true, Finished), (false, Ready));
    await Cancel(52);
    Check(Ended(), "出库最后一段，前面都做完：整单取消");
    Group(0, (true, Finished), (false, Ready), (false, Created));
    done = await Cancel(52);
    Check(!done.Whole && log.Count == 0 && instructions.Select(i => (i.Id, i.State)).SequenceEqual([(51, Finished), (53, Ready)]), "出库中间段：只取消本段，激活下一段，不通知 WMS");
    Group(1001, (true, Sent), (false, Created), (false, Created));
    await Cancel(52);
    Check(instructions.Select(i => (i.Id, i.State)).SequenceEqual([(51, Sent), (53, Created)]), "前面没做完：取消中间段不提前激活后面的段");
    await Complete(51);
    Check(instructions[1].State == Created, "车还在做：不能人工完成");
    rms.Clear();
    await Complete(51);
    Check(instructions.Select(i => (i.Id, i.State)).SequenceEqual([(51, Finished), (53, Ready)]), "中间段取消后，前一段完成时跳过空号激活后面的段");
    await Cancel(-999);
    Check(rejected.Count == 1 && log.Count == 0, "指令已不存在：提示不存在，不拿指令号去删控制单");
    instructions.Clear(); rms.Clear();
}

// ---------- 四向车工单结束：取消和完成都先归档再删行 ----------
{
    var steps = new List<string>();
    var his = Fake<IRMSTaskHisRepository>((m, a) => { steps.Add($"{m} {a[0]} {a[2]}"); return Task.CompletedTask; });
    var legs = Fake<IRmsInstructionsRepository>((m, a) => { steps.Add(m); return m == "DeleteInstructionsFinshTask" || m == "CompleteInstructionsTask" ? Task.FromResult(1) : throw new NotSupportedException(m); });
    var rows = Fake<IRMSTaskRepository>((m, a) => { steps.Add(m); return m == "DeleteRmsTask" ? Task.FromResult(1) : throw new NotSupportedException(m); });
    var repo = new BusinessTaskRepository(null, null, null!, NullLogger<BusinessTaskRepository>.Instance, null, legs, rows, his, null, null);
    var ended = new Kean.Domain.Kernel.Models.BusinessTask(3001, -1, 1, 900, "01-08-03", "01-08-05", "TP1", 0, null, 0, "RMS-3001");
    await repo.CancelTaskRecordsAsync(ended);
    Check(steps.SequenceEqual(["ArchiveRmsTask 3001 900", "DeleteInstructionsFinshTask", "DeleteRmsTask"]), "取消工单：先按已取消（900）归档，再删行");
    steps.Clear();
    await repo.CompleteTaskAndAdvanceInstructionsAsync(ended);
    Check(steps.SequenceEqual(["ArchiveRmsTask 3001 999", "CompleteInstructionsTask", "DeleteRmsTask"]), "完成工单：按已完成（999）归档，再删行");
    steps.Clear();
    await repo.CancelTaskRecordsAsync(ended with { Status = 901 });
    Check(steps[0] == "ArchiveRmsTask 3001 901", "人工完成的工单：按人工完成（901）归档，不记成取消");

    // 内核取消：指令组和业务单一起结束；人工删除 / 完成指令引起的取消不再动指令组
    var freed = new List<string>();
    var lockDevices = Fake<IDeviceRepository>((m, a) =>
    {
        freed.Add(m == "UnlockDevice" ? $"解锁 {a[0]}:{string.Join(',', (int[])a[1])}" : $"{m} {a[0]} {a[1]}");
        return Task.CompletedTask;
    });
    var groupRepo = new BusinessTaskRepository(null, null, null!, NullLogger<BusinessTaskRepository>.Instance, null, legs, rows, his, instructionRepo, lockDevices);
    bool deleteFails = false;
    var order = new List<string>();   // 通知 WMS、删本地；“提交”= 一次提交完
    var tracked = Fake<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository>((m, a) =>
    {
        if (m == "CancelTaskRecordsAsync") { if (deleteFails) throw new TimeoutException("测试：本地删不掉"); order.Add(log.Count == 0 ? "删本地" : "WMS 之后才删本地"); }
        return typeof(Kean.Domain.Kernel.Repositories.IBusinessTaskRepository).GetMethod(m)!.Invoke(groupRepo, a)!;
    });
    var uow = Fake<Kean.Domain.IBackgroundWorkUnit<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository, Kean.Domain.Shared.IInterfaceService>>((m, a) => CommitAsync((Func<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository, Kean.Domain.Shared.IInterfaceService, Task>)a[0]));
    async Task CommitAsync(Func<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository, Kean.Domain.Shared.IInterfaceService, Task> work)
    {
        int told = log.Count;
        try { await work(tracked, wms); }
        catch { log.RemoveRange(told, log.Count - told); throw; }   // 没提交的一起回滚
        if (log.Count > told) order.Add("通知 WMS");
        order.Add("提交");
    }
    var service = new Kean.Domain.Kernel.Services.BusinessTaskService(uow, null!);
    int control = (int)io["OUT11"]["Id"];
    var cancelled = ended with { TaskNo = 4002, RelativeTaskNo = control, JobId = "RMS-4002" };
    async Task Cancel(params Instruction[] group)
    {
        instructions.Clear(); freed.Clear(); steps.Clear(); log.Clear(); order.Clear();
        instructions.Add(new Instruction { Id = 9, Number = 4002, Task = control + 1000, Type = InstructionType.LanewayVirtual, State = InstructionState.Running });   // 别的单，指令号相同
        foreach (var i in group) { i.Task = control; instructions.Add(i); }
        await service.CancelledAsync(cancelled);
        Check(steps.SequenceEqual(["ArchiveRmsTask 4002 900", "DeleteInstructionsFinshTask", "DeleteRmsTask"]) && instructions.Any(i => i.Id == 9), "内核取消：工单归档删行，不动别的业务单");
    }
    Instruction Belt(int id, int number, int route, InstructionState state) => new() { Id = id, Number = number, Type = InstructionType.ConveyorSend, OriginalDevice = "12004", Route = route, State = state };
    Instruction Car(InstructionState state) => new() { Id = 2, Number = 4002, Index = 1, Type = InstructionType.LanewayVirtual, OriginalDevice = "1801", Route = 6, State = state };

    await Cancel(Belt(1, 4001, 5, InstructionState.Completed), Car(InstructionState.Running), Belt(3, 4003, 6, InstructionState.Created));
    Check(instructions.Count == 1 && log.SequenceEqual([$"WMS.Cancel {control}"]), "内核取消：整组指令删除，WMS 收到一次取消");
    Check(freed.SequenceEqual(["解锁 12004:1,3", "解锁 1801:2", "LoadRoute 6 -1"]), "内核取消：设备解锁，路径负载只减没完成的、每条一次");
    Check(order.SequenceEqual(["删本地", "通知 WMS", "提交"]), $"内核取消：通知 WMS 和删本地是一次提交（{string.Join("，", order)}）");
    deleteFails = true;
    try { await Cancel(Car(InstructionState.Running)); } catch (TimeoutException) { }
    Check(instructions.Count == 2 && log.Count == 0, "内核取消：本地没删掉，WMS 也不算取消，指令组还在");
    deleteFails = false;
    await service.CancelledAsync(cancelled);
    Check(instructions.Count == 1 && log.Count == 1, "内核取消：下一轮重做，WMS 和本地一起取消");
    await Cancel(Belt(3, 4003, 6, InstructionState.Ready));
    Check(instructions.Count == 2 && freed.Count == 0 && log.Count == 0, "虚拟段已被单条删除：后续指令保留，不通知 WMS");
    await Cancel(Car(InstructionState.Completed), Belt(3, 4003, 6, InstructionState.Ready));
    Check(instructions.Count == 3 && freed.Count == 0 && log.Count == 0, "虚拟段已单条完成：后续指令保留，不通知 WMS");
    await Cancel();
    Check(freed.Count == 0 && log.Count == 0, "指令组已被整组删除：不重复通知 WMS");

    // 回告“开始执行”：先写开始时间、再告诉 WMS（和人工操作同一个先后，不互相等锁），一次提交；写过开始时间的不再回告
    bool notStarted = true, wmsDown = false;
    var wmsFails = Fake<Kean.Domain.Shared.IInterfaceService>((_, _) => Task.FromException<object>(new TimeoutException("测试：WMS 写不了")));
    var startRepo = Fake<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository>((m, a) =>
    {
        log.Add(m);
        return Task.FromResult(notStarted);
    });
    var starting = new Kean.Domain.Kernel.Services.BusinessTaskService(Fake<Kean.Domain.IBackgroundWorkUnit<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository, Kean.Domain.Shared.IInterfaceService>>((m, a) =>
        ((Func<Kean.Domain.Kernel.Repositories.IBusinessTaskRepository, Kean.Domain.Shared.IInterfaceService, Task>)a[0])(startRepo, wmsDown ? wmsFails : wms)), null!);
    log.Clear();
    await starting.StartedAsync(cancelled);
    Check(log.SequenceEqual(["TryMarkStartedAsync", $"WMS.VehicleExecute {control}"]), $"回告开始执行：先写开始时间，再告诉 WMS（{string.Join("，", log)}）");
    wmsDown = true;
    log.Clear();
    bool failed = false;
    try { await starting.StartedAsync(cancelled); } catch (TimeoutException) { failed = true; }
    Check(failed, "回告开始执行：WMS 没写成，错误抛给工作单元，开始时间跟着撤销，下次接着回告");
    (wmsDown, notStarted) = (false, false);
    log.Clear();
    await starting.StartedAsync(cancelled);
    Check(log.SequenceEqual(["TryMarkStartedAsync"]), "回告开始执行：写过开始时间的不再回告");
}

// ---------- 扫码申请：PLC 报条码 → 写申请表，应答 DB2 第 0 字节 = 2 ----------
{
    var applies = new List<object[]>();
    var wmsClient = Fake<Kean.Domain.Interface.RemoteClients.IWmsClient>((m, a) => { if (m != "ApplyTask") throw new NotSupportedException(m); applies.Add(a); return Task.CompletedTask; });
    var apply = new Kean.Domain.Interface.EventHandlers.SyncOutputExecutingEventHandler_Wms_Apply(wmsClient, null);
    var events = Fake<Kean.Domain.Shared.IInterfaceService>((m, a) => ApplyAsync(a));
    async Task<object> ApplyAsync(object[] a)
    {
        await apply.Handle(new Kean.Domain.Interface.Events.SyncOutputExecutingEvent { Scope = (string)a[0], Function = (string)a[1], Data = JObject.FromObject(a[4]) }, default);
        return null;
    }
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
    var login = Fake<Kean.Application.Query.Interfaces.IIdentityService>((_, _) => Task.FromResult(new Kean.Application.Query.ViewModels.User { Account = "zhang" }));
    var created = (ObjectResult)await new Kean.Presentation.Rest.Controllers.InstructionsController(service, null, login, null, null).ManualCreate("1012", "ElevatorChangeLayer", 0, "", "", "4", null, "", 0);
    Check(created.StatusCode == 201 && JObject.FromObject(created.Value).Value<string>("message") == queued, "手动换层排队：接口 201 返回说明");
}

// ---------- 取消的操作日志：执行完才写，带控制单号、条码、结果；被拒也要记 ----------
{
    Failure refused = null;
    string cancelledBy = null;
    object[] written = null;
    var service = Fake<Kean.Application.Command.Interfaces.IDeviceService>((m, a) =>
    {
        if (m != "DeleteInstruction") throw new NotSupportedException(m);
        cancelledBy = (string)a[1];
        return Task.FromResult((refused, 1855, "TP7", true));
    });
    var users = Fake<Kean.Application.Query.Interfaces.IIdentityService>((m, a) => Task.FromResult(new Kean.Application.Query.ViewModels.User { Id = (int)a[0], Account = "admin" }));
    var app = Fake<Kean.Application.Command.Interfaces.IAppService>((m, a) => { written = a; return Task.CompletedTask; });
    var scopes = new ServiceCollection().AddScoped(_ => app).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    var controller = new Kean.Presentation.Rest.Controllers.InstructionsController(service, null, users, scopes, NullLogger<Kean.Presentation.Rest.Controllers.InstructionsController>.Instance)
    { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
    var ok = (StatusCodeResult)await controller.ManualDelete(51, false, 8, "10.0.0.1");
    var data = JObject.Parse((string)written[5]);
    Check(ok.StatusCode == 204 && cancelledBy == "admin" && (string)written[1] == "人工取消整单" && (int?)written[2] == 8
        && (int)data["control"] == 1855 && (string)data["barcode"] == "TP7" && (string)data["result"] == "成功", "取消成功：日志带操作人、控制单号、条码、结果");
    refused = new NotificationEvent(null, "09036", "Id", "已派给四向车 1001");
    var no = (ObjectResult)await controller.ManualDelete(-51, false, 8, "10.0.0.1");
    Check(no.StatusCode == 422 && ((string)JObject.Parse((string)written[5])["result"]).Contains("已派给四向车 1001"), "取消被拒：日志记下拒绝原因");
}

// ---------- 调度台顶栏：库里的 run_state / paused 是启动时的旧值，接口要给内核实时状态 ----------
async Task<(string, bool)> SiteRuntime(bool running, string runState, bool paused, int[] unreported = null)
{
    var query = Fake<Kean.Application.Query.Interfaces.IKernelQueryService>((m, a) => m == "GetSiteRuntime"
        ? Task.FromResult(new Kean.Application.Query.ViewModels.KernelSiteRuntimeView { SiteId = "SXC", RunState = "Recovering", Paused = false }) : throw new NotSupportedException(m));
    var service = Fake<Kean.Application.Command.Interfaces.IKernelService>((m, a) => m == "Status"
        ? Task.FromResult(new Kean.Domain.Kernel.KernelStatus(running ? "Active" : "Off", running, runState, running, 1, [], [], paused, [], [], null, unreported ?? [])) : throw new NotSupportedException(m));
    var view = (Kean.Application.Query.ViewModels.KernelSiteRuntimeView)((OkObjectResult)await new Kean.Presentation.Rest.Controllers.KernelController(service, query, null, null).GetSiteRuntime()).Value;
    if (!view.Unreported.SequenceEqual(unreported ?? [])) throw new InvalidOperationException("没上报过位置的车没带给页面");
    return (view.RunState, view.Paused);
}
Check(await SiteRuntime(true, "Running", false) is ("Running", false), "恢复结束后显示 Running，不再停在 Recovering");
Check(await SiteRuntime(true, "Running", true) is ("Running", true), "暂停派车后显示已暂停，页面能点恢复");
Check(await SiteRuntime(true, "Running", false, [3, 5]) is ("Running", false), "没上报过位置的车带给页面，不影响场地状态和派车");
Check(await SiteRuntime(false, null, false) is ("Stopped", false), "内核没运行时显示 Stopped");
// ---------- 网页只读入口：前端切页取消时必须等 SQL 收尾再结束请求，否则连接带着未完成的查询回池，下一个请求会卡死 ----------
{
    var sql = new TaskCompletionSource();
    var site = Fake<Kean.Application.Query.Interfaces.IWebReadSite>((m, a) => Task.CompletedTask);
    var flows = Fake<Kean.Application.Query.Interfaces.IKernelFlowQuery>((m, a) => Flows((CancellationToken)a[2]));
    async Task<Kean.Domain.Kernel.TaskFlow.FlowPage> Flows(CancellationToken stop)
    {
        await sql.Task;
        stop.ThrowIfCancellationRequested();
        return new("Off", DateTime.UtcNow, []);
    }
    using var client = new CancellationTokenSource();
    var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Kernel:SiteId"] = "SXC" }).Build();
    var web = new Kean.Presentation.Rest.Controllers.WebReadController(site, new Kean.Domain.Kernel.KernelOptions(), settings,
        NullLogger<Kean.Presentation.Rest.Controllers.WebReadController>.Instance)
    { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestAborted = client.Token } } };
    var read = web.KernelFlows(flows);
    client.Cancel();
    await Task.Delay(100);
    Check(!read.IsCompleted, "前端取消后，SQL 没跑完请求不结束，连接不会提前回池");
    sql.SetResult();
    Check(await read is EmptyResult, "SQL 收尾后按已取消结束，不记错误日志");
}
await InstructionFlowTests.RunAsync(Check);
await DbParameterTests.RunAsync(Check);
await FifthRound3Tests.RunAsync(Check);
await FifthRound5Tests.RunAsync(Check);
Console.WriteLine("WMS 接口检查通过。");

public class Proxy : DispatchProxy
{
    internal Func<string, object[], object> Call;
    protected override object Invoke(MethodInfo m, object[] a) => Call(m!.Name, a);
}
