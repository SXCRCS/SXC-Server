using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Interface.CommandHandlers;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using Kean.Infrastructure.Repository;
using Kean.Presentation.Rest.Controllers;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Reflection;
using IInterfaceService = Kean.Domain.Shared.IInterfaceService;
using INotification = Kean.Domain.INotification;
using Route = Kean.Domain.Device.Models.Route;

/// <summary>第五轮第 3 轮：一张单出错、数据库断开、死锁时，后面的单、上报、归档怎么接着做。真实的命令总线和处理程序，仓储、事务、PLC 是假的</summary>
static class FifthRound3Tests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        int failed = 0;
        async Task Group(Func<Action<bool, string>, Task> group)   // 一条没过、一组报错都不挡后面的，最后一起报
        {
            void Verify(bool ok, string what) { try { check(ok, what); } catch (InvalidOperationException ex) { failed++; Console.WriteLine(ex.Message); } }
            try { await group(Verify); } catch (Exception ex) { failed++; Console.WriteLine($"未通过 {group.Method.Name}：{ex.GetBaseException().GetType().Name} {ex.GetBaseException().Message}"); }
        }
        await Group(GenerateAsync);
        await Group(TakeAsync);
        await Group(DeadlockAsync);
        await Group(ReportsAsync);
        await Group(HandlerNoticeAsync);
        await Group(WmsErrorsAsync);
        await Group(CancelledAsync);
        await Group(ScannerAsync);
        await Group(ArchiveAsync);
        await Group(PagesAsync);
        check(failed == 0, $"第五轮第 3 轮这一组（{failed} 条没过）");
    }

    // ---------- R7-02：四个循环 ----------

    private static async Task GenerateAsync(Action<bool, string> check)
    {
        var orders = new[] { Order(1, null, "12002"), Order(2, "12001", "12009"), Order(3, "12001", "12002"), Order(4, "12001", "12002") };
        var seen = new List<string>();
        var wms = Fake<IInterfaceService>((_, a) =>
        {
            if ((string)a[1] == "Load") return Task.FromResult<object>(orders);
            seen.Add($"{a[1]} {a[2]} {a[4]}".Trim());
            return (string)a[1] == "Accept" && (string)a[2] == "3" ? Task.FromException<object>(new TimeoutException("测试：库超时")) : Task.FromResult<object>(true);
        });
        // 12009 有路径，但设备已经从 T_DEVICE_MAIN 删掉了
        var devices = Fake<IDeviceRepository>((m, a) => m switch
        {
            "GetRoutes" => Task.FromResult<IEnumerable<Route>>([new() { Id = 1, Start = "12001", End = "12002", Weight = 1, Enabled = true, Healthy = true }, new() { Id = 2, Start = "12001", End = "12009", Weight = 1, Enabled = true, Healthy = true }]),
            "GetDevices" => Task.FromResult<IEnumerable<Device>>([]),
            "GetDevice" => Task.FromResult((string)a[0] == "12009" ? null : new Device { Id = (string)a[0], Type = DeviceType.Conveyor, Parameter = [], Driver = typeof(Kean.Domain.Device.Drivers.ConveyorStandardDriver) }),
            _ => Task.CompletedTask,
        });
        var log = new Log();
        var (service, _) = Service(log, h => h is AutoGenerateCommand ? typeof(AutoGenerateCommandHandler) : null, wms, devices, new WarehouseRepository(null),
            Fake<IInstructionRepository>((m, _) => m == "CreateInstruction" ? Task.FromResult(1) : Task.CompletedTask));
        try { await service.GenerateInstruction(); } catch (Exception ex) { seen.Add("整个作业停了：" + ex.GetBaseException().Message); }
        check(seen.Contains("Accept 4"), $"拆单：前面的单起点为空、设备不存在、库超时，都不挡后面的（{string.Join("；", seen)}）");
        check(seen.Any(s => s.StartsWith("Fail 1 ")) && seen.Any(s => s.StartsWith("Fail 2 ") && s.Contains("12009")), "拆单：起点为空、设备不存在的，原因写进控制单");
        check(log.Errors.Any(e => e.Contains("测试：库超时")), "拆单：出错的那张记日志，带原始错误");
    }

    private static async Task TakeAsync(Action<bool, string> check)
    {
        int commits = 0, notices = 0;
        var done = new List<int>();
        var log = new Log();
        Notification note = null;
        (var service, note) = Service(log, h => h is AutoGetManageTaskCommand ? typeof(AutoGetManageTaskCommandHandler) : null, () => commits++, () => false,
            Fake<IInterfaceService>((_, _) => Task.FromResult<object>(new JObject { ["Type"] = 1 })),
            Fake<IInstructionRepository>((m, a) => m switch
            {
                "GetFourVehicleInstruction" => Task.FromResult<IEnumerable<JObject>>(Enumerable.Range(1, 3).Select(i => new JObject { ["TASK_ID"] = i, ["TASK_STATUS"] = "Sent", ["TASK_NUMBER"] = 3000 + i, ["TASK_START_DEVICE"] = "1801",
                    ["TASK_END_DEVICE"] = "1801", ["TASK_START_COORD"] = "01-08-03", ["TASK_END_COORD"] = "01-08-05", ["TASK_BARCODE"] = "B", ["TASK_LEVEL"] = 0, ["TASK_GROUP"] = i, ["TASK_ORDER"] = 0 }).ToList()),
                _ => Task.FromResult(true),
            }),
            Fake<IRMSTaskRepository>((m, a) =>
            {
                if (m == "GetRMSTaskNoAlreadyExist") return Task.FromResult<IEnumerable<RMSTasks>>([]);
                done.Add((int)((RMSTasks)a[0]).Task_no);
                if (((RMSTasks)a[0]).Task_no == 3001) { note.Add(new NotificationEvent(null, "测试提示", "x", null)); notices++; }
                return Task.FromResult(true);
            }));
        await service.AutoGetManageTask();
        check(done.SequenceEqual([3001, 3002, 3003]) && notices == 1 && commits == 3, $"取四向车单：第一张有提示、撤销了，后面两张照常提交（提交 {commits} 次，应为清单 1 次、单子 2 次）");
    }

    // ---------- R7-07：死锁重做的还是同一张 ----------

    private static async Task DeadlockAsync(Action<bool, string> check)
    {
        foreach (int victim in new[] { 1, 3 })   // 第一张、最后一张
        {
            var handled = new List<string>();
            bool dead = false, hit = false;
            var log = new Log();
            var (service, _) = Service(log, h => h is AutoCompleteCommand ? typeof(AutoCompleteCommandHandler) : null, () => { }, () => dead,
                Fake<IInterfaceService>((_, _) => Task.FromResult<object>(true)),
                Fake<IInstructionRepository>((m, a) =>
                {
                    if (m == "GetInstructions") return Task.FromResult<IEnumerable<Instruction>>(Enumerable.Range(1, 3).Select(i => new Instruction { Id = i, Task = i, State = InstructionState.Completed }).ToList());
                    int id = ((int[])a[0])[0];
                    dead = id == victim && !hit;
                    handled.Add(dead ? $"{id} 死锁" : $"{id}");
                    if (!dead) return Task.CompletedTask;
                    hit = true;
                    return Task.FromException(new InvalidOperationException("测试：死锁"));
                }));
            try { await service.CompleteInstruction(); } catch (Exception ex) { handled.Add("报错 " + ex.GetBaseException().Message); }
            var expected = Enumerable.Range(1, 3).SelectMany(i => i == victim ? new[] { $"{i} 死锁", $"{i}" } : [$"{i}"]);
            check(handled.SequenceEqual(expected), $"第 {victim} 张死锁：重做的还是它，后面的照常（{string.Join(" → ", handled)}）");
        }
    }

    // ---------- R7-03：没处理成的上报留着再补 ----------

    private static async Task ReportsAsync(Action<bool, string> check)
    {
        var log = new Log();
        var plc = new Plc(log.For<Kean.Infrastructure.Connection.SiemensPlcConnection>());
        var handled = new ConcurrentQueue<string>();
        bool down = true;
        plc.Device = new Dictionary<string, JObject>();
        plc.DataHandler = (device, data) =>
        {
            handled.Enqueue($"{device}{data[0]}{(down && device == "A" ? "×" : "")}");
            return down && device == "A" ? Task.FromException<byte[]>(new TimeoutException("测试：库连不上")) : Task.FromResult(data[0] == 9 ? new byte[] { 9 } : null);
        };
        await plc.Open();
        async Task<string> Report(string device, byte value, int expected)
        {
            handled.Clear();
            plc.Buffer.Add((device, [value]));
            for (int i = 0; i < 100 && handled.Count < expected; i++) await Task.Delay(10);
            await Task.Delay(30);
            return string.Join("、", handled);
        }
        var first = await Report("A", 9, 1);
        var other = await Report("B", 1, 2);
        var later = await Report("A", 2, 1);
        check(first == "A9×" && other.Split('、').Contains("B1"), $"A 的上报没处理成，B 照常处理（{first}；{other}）");
        check(later == "A9×", $"A 前一条没成，后一条跟着等，先后不变（{later}）");
        check(log.Errors.Count(e => e.Contains("测试：库连不上")) == 1, $"同一条反复补，日志只记一次（{log.Errors.Count} 次）");
        down = false;
        var recovered = await Report("B", 2, 3);
        check(recovered.Split('、').Where(h => h[0] == 'A').SequenceEqual(["A9", "A2"]), $"库好了，下一条消息来时先补上 A 的两条，按先后（{recovered}）");
        check(plc.Written.SequenceEqual(["A9"]), $"补上以后照样写应答（{string.Join("、", plc.Written)}）");
        check(await Report("B", 3, 1) == "B3", "补完了不再重复处理");
        await plc.Close();
    }

    /// <summary>有总线通知 = 已整笔撤销，也算没处理成</summary>
    private static async Task HandlerNoticeAsync(Action<bool, string> check)
    {
        var note = new Notification();
        var plc = new Plc(new Log().For<Kean.Infrastructure.Connection.SiemensPlcConnection>());
        bool notice = true;
        var bus = Fake<ICommandBus>((_, _) => { if (notice) note.Add(new NotificationEvent(null, "测试提示", "x", null)); return Task.CompletedTask; });
        var devices = Fake<IDeviceRepository>((_, _) => Task.FromResult<IEnumerable<Device>>([]));
        var handler = New<AutoConnectCommandHandler>(new Log(), new ServiceCollection().AddSingleton<SiemensPlcConnection>(plc).BuildServiceProvider(), bus, note, devices);
        await ((IRequestHandler<AutoConnectCommand>)handler).Handle(new AutoConnectCommand { ConnectionType = "SiemensPlcConnection" }, default);
        bool thrown = false;
        try { await plc.DataHandler("A", [1]); } catch (Exception ex) { thrown = ex.Message.Contains("测试提示"); }
        notice = false;
        await plc.DataHandler("A", [1]);
        check(thrown, "处理上报时有提示：算没处理成，带着提示报给连接");
    }

    // ---------- R7-04：WMS 出错直接往上抛 ----------

    private static async Task WmsErrorsAsync(Action<bool, string> check)
    {
        var note = new Notification();
        var logged = new List<(bool Result, string Remark)>();
        var client = Fake<IWmsClient>((_, _) => throw new TimeoutException("测试：原始错误"));
        var erp = Fake<IErpClient>((_, _) => throw new TimeoutException("测试：原始错误"));
        var mapper = new AutoMapper.MapperConfiguration(c => c.AddProfile<Kean.Domain.Interface.AutoMapper>()).CreateMapper();
        ICommandBus bus = null;
        var mediator = Fake<IMediator>((m, a) =>
        {
            switch (a[0])
            {
                case SyncOutputCommand c: return ((IRequestHandler<SyncOutputCommand>)new SyncOutputCommandHandler(mapper, bus, note)).Handle(c, default);
                case SyncInputCommand c: return ((IRequestHandler<SyncInputCommand>)new SyncInputCommandHandler(mapper, bus, note)).Handle(c, default);
                case SyncOutputExecutedEvent e: logged.Add((e.Result, e.Remark)); return Task.CompletedTask;
                case SyncInputExecutedEvent e: logged.Add((e.Result, e.Remark)); return Task.CompletedTask;
                case NotificationEvent e: note.Add(e); return Task.CompletedTask;
                default: return PublishAsync(a[0]);
            }
        });
        async Task PublishAsync(object e)
        {
            foreach (var type in typeof(SyncOutputCommandHandler).Assembly.GetTypes().Where(t => typeof(INotificationHandler<>).MakeGenericType(e.GetType()).IsAssignableFrom(t)))
                await (Task)type.GetMethod("Handle", [e.GetType(), typeof(CancellationToken)])!.Invoke(New(type, new Log(), bus, client, erp), [e, CancellationToken.None]);
        }
        int rollbacks = 0, commits = 0;
        bus = new CommandBus(mediator, Unit(() => commits++, () => rollbacks++, () => false), note, new Log().For<CommandBus>());
        // 从处理程序源码里的 Scope、Function 逐个发一遍
        var functions = Directory.GetFiles(Path.Combine(Root(), "RCS.Domain.Interface", "EventHandlers"), "*SyncOutputExecuting*.cs")
            .Select(f => System.Text.RegularExpressions.Regex.Match(File.ReadAllText(f), "Scope == \"(\\w+)\" && @event.Function == \"(\\w+)\"")).Where(m => m.Success).Select(m => (Scope: m.Groups[1].Value, Function: m.Groups[2].Value)).ToList();
        var wrong = new List<string>();
        foreach (var (scope, function) in functions)
        {
            note.Clear();
            object data = function is "Apply" or "InsertCross" ? new JObject { ["Id"] = 1, ["id"] = 1, ["Warehouse"] = 1, ["Device"] = "1", ["Parameter"] = new JObject(), ["Timestamp"] = DateTime.Now } : function == "InsertControlHis" ? new JObject() : 1;
            try { await bus.Execute(new SyncOutputCommand { Scope = scope, Function = function, Unique = "1", Message = "1", Data = data, Timestamp = DateTime.Now }); wrong.Add($"{function} 没抛"); }
            catch (Exception ex) { if (ex.GetBaseException().Message != "测试：原始错误") wrong.Add($"{function} {ex.GetBaseException().Message}"); }
        }
        check(functions.Count >= 35 && wrong.Count == 0 && commits == 0, $"{functions.Count} 个 WMS 操作出错都直接往上抛，带原始错误，不提交（{string.Join("；", wrong)}）");
        check(logged.Count == functions.Count && logged.All(l => !l.Result && l.Remark == "测试：原始错误"), $"接口日志照样记失败，带原因（{logged.Count(l => l.Result)} 条记成成功）");

        note.Clear();
        var log = new Log();
        var outward = New<Kean.Application.Command.Implements.InterfaceService>(log, bus, note, mapper);
        var (response, failure) = await outward.Output("WMS", "Get", null, null, 1, false);
        check(response == null && failure is { ErrorMessage: "04004", PropertyName: "Exception" } && (string)failure.AttemptedValue == "测试：原始错误", "对外接口：不报错，回失败，格式和原来一样");
        note.Clear();
        (_, failure) = await outward.Input("anmai", "CreateTask", "1", "{}", new Dictionary<string, object> { ["type"] = 1, ["timestamp"] = DateTime.Now }, false);
        check(failure != null && log.Errors.Count == 2, "对外接口：下任务存不成，回失败，日志里有原始错误");
    }

    private static async Task CancelledAsync(Action<bool, string> check)
    {
        var entered = Fake<IUnitOfWork>((m, _) => m == "get_IsEntered" ? true : m == "get_Number" ? 1 : null);
        var mediator = Fake<IMediator>((_, _) => Task.FromCanceled(new CancellationToken(true)));
        bool thrown = false;
        try { await new CommandBus(mediator, entered, new Notification(), new Log().For<CommandBus>()).Execute(new AutoCompleteCommand()); } catch { thrown = true; }
        check(thrown, "嵌套的命令被取消：不当成功，外层一起撤销");
    }

    // ---------- R7-05：扫码申请和设备状态一次提交 ----------

    private static async Task ScannerAsync(Action<bool, string> check)
    {
        var calls = new List<string>();
        int queued = 0;
        var wms = Fake<IInterfaceService>((_, a) => { calls.Add($"{a[0]} {a[1]} {((Trigger)a[4]).Device}"); return calls.Count == 1 ? Task.FromException<object>(new TimeoutException("测试：写不进申请")) : Task.FromResult<object>(null); });
        var events = Fake<IEventBus>((_, _) => { queued++; return Task.CompletedTask; });
        var scan = New<Kean.Domain.Device.EventHandlers.AutoReceiveSuccessEventHandler_Scanner>(new Log(), wms, events);
        var e = new Kean.Domain.Device.Events.AutoReceiveSuccessEvent
        {
            Device = new Device { Id = "7001", Type = DeviceType.Scanner, Data = new JObject { ["flag"] = 0 }, Parameter = new JObject { ["trigger"] = 1, ["warehouse"] = 1, ["conveyor"] = "12001" } },
            Data = new JObject { ["flag"] = 1, ["barcode"] = "TP1" }
        };
        bool thrown = false;
        try { await scan.Handle(e, default); } catch (TimeoutException) { thrown = true; }
        check(thrown, "扫码申请写不进：错误往上抛，设备状态一起撤销，由连接留着再补");
        await scan.Handle(e, default);
        check(queued == 0 && calls.SequenceEqual(["WMS Apply 12001", "WMS Apply 12001"]), $"申请在同一个事务里写，不进内存队列（进队列 {queued} 次）");
        check(!typeof(Trigger).Assembly.GetTypes().Any(t => t.GetCustomAttributes().Any(a => a.GetType().Name == "SubscriptionAttribute" && t.Name.Contains("Trigger"))), "原来的内存排队已删掉");
    }

    // ---------- R7-09：归档一类出错，别的照做 ----------

    private static async Task ArchiveAsync(Action<bool, string> check)
    {
        var done = new List<string>();
        Exception Broken() => new InvalidOperationException("测试：有一条归不了档");
        var jobs = Fake<Kean.Domain.Kernel.Repositories.IKernelJobRepository>((m, _) => { done.Add(m); return Task.FromResult(0); });
        var audits = Fake<Kean.Domain.Kernel.Repositories.IKernelAuditRepository>((_, _) => Task.FromException<int>(Broken()));
        var bus = Fake<ICommandBus>((_, a) => a[0] switch
        {
            Kean.Domain.Kernel.Commands.ArchiveDeviceTaskCommand => Task.FromException(Broken()),
            Kean.Domain.Kernel.Commands.ArchiveKernelRecordCommand c => ((IRequestHandler<Kean.Domain.Kernel.Commands.ArchiveKernelRecordCommand>)New<Kean.Domain.Kernel.CommandHandlers.ArchiveKernelRecordCommandHandler>(new Log(), jobs, audits, new Kean.Domain.Kernel.KernelOptions())).Handle(c, default),
            Kean.Domain.Kernel.Commands.DeleteKernelRecordCommand => Add("清理"),
            _ => throw new NotSupportedException()
        });
        Task Add(string what) { done.Add(what); return Task.CompletedTask; }
        var log = new Log();
        try { await New<Kean.Application.Command.Implements.KernelService>(log, bus, new Notification()).ArchiveFinished(); } catch (Exception ex) { done.Add("停了：" + ex.Message); }
        check(done.SequenceEqual(["ArchiveOutboxAsync", "ArchiveFinishedAsync", "清理"]), $"归档：设备指令、审计出错，消息、作业、到期清理照做（{string.Join("、", done)}）");
        check(log.Errors.Count == 2, "归档：出错的两类各记一条日志");
    }

    // ---------- R7-12：没写成不能回成功 ----------

    private static async Task PagesAsync(Action<bool, string> check)
    {
        Failure failure = new NotificationEvent(null, "04004", "Exception", "x");
        string broken = null;
        object changed = 1, order = new JObject { ["WmsId"] = "W", ["Destination"] = "12001" };
        var service = Fake<Kean.Application.Command.Interfaces.IInterfaceService>((_, a) => Task.FromResult((broken == (string)a[1] ? null : (string)a[1] == "GetTaskByBarcode" ? order : changed, broken == (string)a[1] ? failure : null)));
        var page = new RmsIOControlController(null, service);
        static int Code(IActionResult r) => r is ObjectResult o ? o.StatusCode ?? 0 : ((StatusCodeResult)r).StatusCode;
        check(Code(await page.UpdateErrorComplete(1, "1")) == 200 && Code(await page.ManualCreate("1", "TP1", "")) == 201, "异常完成、人工申请选点：写成了照旧");
        broken = "ErrorComplete";
        var no = Code(await page.UpdateErrorComplete(1, "1"));
        (broken, changed) = (null, 0);
        check(no == 422 && Code(await page.UpdateErrorComplete(1, "1")) == 422, "异常完成：出错、一条都没改到，都回失败");
        broken = "Apply";
        check(Code(await page.ManualCreate("1", "TP1", "")) == 422, "人工申请选点：申请没写成，回失败");
        (broken, order) = (null, null);
        check(Code(await page.ManualCreate("1", "TP1", "")) == 422, "人工申请选点：条码没有对应的控制单，回失败，不报 500");

        // 改优先级：指令、四向车单、控制单在一条命令里
        var steps = new List<string>();
        int hit = 1;
        var note = new Notification();
        var bus = Fake<ICommandBus>((m, a) => { if (m == "Notify") steps.Add("提示"); return Task.CompletedTask; });
        var handler = New<ManualPrioritizeCommandHandler>(new Log(), bus, note,
            Fake<IInstructionRepository>((m, _) => { steps.Add(m); return m == "GetInstructions" ? Task.FromResult<IEnumerable<Instruction>>([new Instruction { Number = 3001 }]) : Task.CompletedTask; }),
            Fake<IRMSTaskRepository>((m, _) => { steps.Add(m); return Task.FromResult(true); }),
            Fake<IInterfaceService>((_, a) => { steps.Add((string)a[1]); return Task.FromResult<object>(hit); }));
        await ((IRequestHandler<ManualPrioritizeCommand>)handler).Handle(new ManualPrioritizeCommand { Task = 1, Priority = 9 }, default);
        check(steps.SequenceEqual(["PrioritizeInstructions", "GetInstructions", "UpdateAsyncTaskLevel", "changePriorityWmsTask"]), $"改优先级：先改本地，最后改控制单，一次提交（{string.Join("、", steps)}）");
        steps.Clear();
        hit = 0;
        await ((IRequestHandler<ManualPrioritizeCommand>)handler).Handle(new ManualPrioritizeCommand { Task = 1, Priority = 9 }, default);
        check(steps.Last() == "提示", "改优先级：控制单没改到，给提示，本地一起撤销");
    }

    // ---------- 工具 ----------

    private static JObject Order(int id, string from, string to) => new() { ["Id"] = id, ["Barcode"] = "TP" + id, ["Original"] = from, ["Destination"] = to, ["Priority"] = "1", ["Remark"] = "" };

    private static string Root() { var d = AppContext.BaseDirectory; while (!File.Exists(Path.Combine(d, "RCS.sln"))) d = Path.GetDirectoryName(d.TrimEnd(Path.DirectorySeparatorChar)); return d; }

    private static IUnitOfWork Unit(Action commit, Action rollback, Func<bool> deadlock)
    {
        IUnitOfWork unit = null;
        bool caught = false;
        return unit = Fake<IUnitOfWork>((m, _) =>
        {
            switch (m)
            {
                case "get_IsEntered": return false;
                case "get_Number": return 1;
                case "get_IsDeadlock": return caught;
                case "Enter": caught = false; break;
                case "Catch": caught = deadlock(); break;
                case "Exit": commit(); break;
                case "Dispose": rollback(); return null;
            }
            return unit;
        });
    }

    internal static (Kean.Application.Command.Implements.DeviceService, Notification) Service(Log log, Func<object, Type> handlerOf, params object[] deps) => Service(log, handlerOf, () => { }, () => false, deps);

    /// <summary>真实的设备命令服务 + 命令总线；处理程序每次新建，和线上一样</summary>
    internal static (Kean.Application.Command.Implements.DeviceService, Notification) Service(Log log, Func<object, Type> handlerOf, Action commit, Func<bool> deadlock, params object[] deps)
    {
        var note = new Notification();
        ICommandBus bus = null;
        var services = new ServiceCollection().AddSingleton(typeof(ILogger<>), typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
        if (deps.OfType<IDeviceRepository>().FirstOrDefault() is { } devices) services.AddSingleton(devices);
        var all = deps.Concat([note, services.BuildServiceProvider()]).ToArray();
        var mediator = Fake<IMediator>((m, a) =>
        {
            if (m == "Publish" && a[0] is NotificationEvent e) note.Add(e);   // 处理程序给的提示
            if (m != "Send") return Task.CompletedTask;
            var type = handlerOf(a[0]);
            return (Task)typeof(IRequestHandler<>).MakeGenericType(a[0].GetType()).GetMethod("Handle")!.Invoke(New(type, log, [.. all, bus]), [a[0], CancellationToken.None]);
        });
        bus = new CommandBus(mediator, Unit(commit, () => { }, deadlock), note, new Log().For<CommandBus>());
        return (New<Kean.Application.Command.Implements.DeviceService>(log, bus, note), note);
    }

    internal static T New<T>(Log log, params object[] deps) => (T)New(typeof(T), log, deps);

    /// <summary>按构造函数的参数类型找依赖，没给的为空（改前、改后的构造函数都能用）</summary>
    internal static object New(Type type, Log log, params object[] deps)
    {
        var ctor = type.GetConstructors()[0];
        return ctor.Invoke([.. ctor.GetParameters().Select(p => p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(ILogger<>)
            ? Activator.CreateInstance(typeof(Logger<>).MakeGenericType(p.ParameterType.GetGenericArguments()), log)
            : deps.FirstOrDefault(d => d != null && p.ParameterType.IsInstanceOfType(d)))]);
    }

    /// <summary>记下错误日志</summary>
    internal sealed class Log : ILoggerFactory, ILogger
    {
        private readonly ConcurrentQueue<string> _errors = new();
        public IReadOnlyCollection<string> Errors => _errors;
        public ILogger<T> For<T>() => new Logger<T>(this);
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception ex, Func<TState, Exception, string> text)
        {
            if (level >= LogLevel.Error) _errors.Enqueue($"{text(state, ex)} {ex?.GetBaseException().Message}");
        }
    }

    /// <summary>真实的输送机连接，不连 OPC：上报直接放进接收队列，写应答只记下来</summary>
    private sealed class Plc(ILogger<Kean.Infrastructure.Connection.SiemensPlcConnection> logger) : Kean.Infrastructure.Connection.SiemensPlcConnection(logger, new ConfigurationBuilder().Build())
    {
        public readonly ConcurrentQueue<string> Written = new();
        public BlockingCollection<(string, byte[])> Buffer => (BlockingCollection<(string, byte[])>)typeof(Kean.Infrastructure.Connection.SiemensPlcConnection).GetField("_buffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(this);
        public override Task Write(string device, byte[] data) { Written.Enqueue($"{device}{data[0]}"); return Task.CompletedTask; }
    }

    internal static T Fake<T>(Func<string, object[], object> call) where T : class
    {
        var p = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)p).Call = call;
        return p;
    }
}
