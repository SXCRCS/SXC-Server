using Kean.Domain;
using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.EventHandlers;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.Subscriptions;
using Kean.Domain.Shared;
using Kean.Infrastructure.Repository;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using System.Reflection;
using Route = Kean.Domain.Device.Models.Route;

/// <summary>设备指令状态、整单完成和取消、后台事件：真实处理程序，仓储是假的（按“原来必须是什么状态”改，同真库），不连数据库、不连设备</summary>
static class InstructionFlowTests
{
    private const InstructionState Created = InstructionState.Created, Ready = InstructionState.Ready, Sent = InstructionState.Sent, Running = InstructionState.Running, Finished = InstructionState.Completed;

    private static readonly List<Instruction> Rows = [];
    private static readonly List<string> Calls = [];                  // 通知 WMS、改路径负载、提示
    private static readonly Dictionary<long, RMSTasks> Orders = [];   // rms_tasks
    private static bool _accepts = true;                              // 接单时控制单还是 0

    public static async Task RunAsync(Action<bool, string> check)
    {
        int failed = 0;
        void Verify(bool ok, string what) { try { check(ok, what); } catch (InvalidOperationException ex) { failed++; Console.WriteLine(ex.Message); } }   // 一条没过不挡后面的，最后一起报
        await ReportedTwiceAsync(Verify);
        await QueuedAsync(Verify);
        await ManualAsync(Verify);
        await GenerateAsync(Verify);
        await EventsAsync(Verify);
        check(failed == 0, $"设备指令状态这一组（{failed} 条没过）");
    }

    private static void Reset(params Instruction[] rows)
    {
        Rows.Clear(); Calls.Clear(); Orders.Clear();
        Rows.AddRange(rows);
        for (int i = 0; i < rows.Length; i++) (rows[i].Id, rows[i].Index, rows[i].Task, rows[i].Barcode) = (i + 1, i, 88, "TP1");
    }
    private static Instruction Belt(InstructionState state, int number = 0, int route = 0) => new() { Type = InstructionType.ConveyorSend, OriginalDevice = "12004", State = state, Number = number, Route = route };
    private static Instruction Car(InstructionState state, int number = 0, int route = 0) => new() { Type = InstructionType.LanewayVirtual, OriginalDevice = "1801", State = state, Number = number, Route = route };
    private static string States => string.Join("、", Rows.Select(r => r.State));
    private static bool Refused => Calls.Count == 1 && Calls[0].StartsWith("提示");
    private static int Loads => Calls.Count(c => c.StartsWith("负载"));

    /// <summary>输送机的“完成”报两次（完成 → 离线 → 完成）；放货收尾做两遍</summary>
    private static async Task ReportedTwiceAsync(Action<bool, string> check)
    {
        Reset(Belt(Running, 3001, 3), Car(Created));
        await ReportAsync(DeviceState.Running, DeviceState.Finished);
        await SendAsync(); await TakeAsync();
        check(Rows[0].State == Finished && Rows[1].State == Running && Orders.Count == 1 && Loads == 1, $"输送段做完：放行四向车段，建一张四向车单，负载减一次（{States}，{Orders.Count} 张）");
        await ReportAsync(DeviceState.Finished, DeviceState.Offline);
        await ReportAsync(DeviceState.Offline, DeviceState.Finished);
        check(Rows[1].State == Running && Loads == 1, $"同一条指令又报一次完成：下一段不退回待发，负载不再减（{States}，减了 {Loads} 次）");
        await SendAsync(); await TakeAsync();
        check(Orders.Count == 1, $"同一托货不会建出两张四向车单（{Orders.Count} 张）");

        Reset(Car(Running, 3001, 6), Belt(Created));
        var order = new Kean.Domain.Kernel.Models.BusinessTask(3001, 88, 3, 4, "01-08-03", "01-08-05", "TP1", 0, null, 7, "RMS-3001");
        var repo = new BusinessTaskRepository(null, null, null!, NullLogger<BusinessTaskRepository>.Instance, null, Fake<IRmsInstructionsRepository>((_, _) => null), Rms, Fake<IRMSTaskHisRepository>((_, _) => null), Instructions, Devices);
        await repo.CompleteTaskAndAdvanceInstructionsAsync(order);
        check(Rows[0].State == Finished && Rows[1].State == Ready && Loads == 1, $"放货收尾：四向车段做完，放行后面的输送段（{States}）");
        Rows[1].State = Running;
        await repo.CompleteTaskAndAdvanceInstructionsAsync(order);
        check(Rows[1].State == Running && Loads == 1, $"收尾已提交、回复丢了又做一遍：输送段不退回，负载不再减（{States}，减了 {Loads} 次）");
    }

    /// <summary>本轮已排好队、还没轮到时，指令被人取消、完成，或已经发出去</summary>
    private static async Task QueuedAsync(Action<bool, string> check)
    {
        Reset(Car(Sent, 3005));
        var take = new AutoGetManageTaskCommand();
        await Handle(TakeHandler(), take);
        Rows.Clear();
        await Handle(TakeHandler(), take.Next);
        check(Orders.Count == 0, "取四向车单：排好队以后人取消了整单，不再建单");

        Reset(Car(Ready));
        var send = new AutoSendCommand();
        await Handle(SendHandler(), send);
        Rows[0] = new Instruction { Id = 1, Task = 88, Type = InstructionType.LanewayVirtual, OriginalDevice = "1801", State = Finished };
        await Handle(SendHandler(), send.Next);
        check(Rows[0].State == Finished, $"发送：排好队以后人完成了这一段，不改回已发送（{States}）");

        foreach (bool ended in new[] { false, true })
        {
            Reset(new Instruction { Type = InstructionType.Customize, OriginalDevice = "PLC", DestinationDevice = "12006", State = Ready });
            Plc.Written = 0;
            send = new AutoSendCommand();
            await Handle(SendHandler(), send);
            if (ended) Rows[0].State = Finished;
            await Handle(SendHandler(), send.Next);
            check(Plc.Written == (ended ? 0 : 1) && Rows[0].State == (ended ? Finished : Sent), ended ? $"输送段排好队以后被人完成了：不再写 PLC（写了 {Plc.Written} 次，{States}）" : $"输送段照常发送：写 PLC 一次（{States}）");
        }

        Reset(Car(Running, 3001));
        await new UnsentSubscription(Instructions).Handle((1, "设备不空闲"), default);
        check(Rows[0].State == Running, $"“没发出去”的提示处理晚了：已经发出的段不退回待发（{States}）");
        Reset(Car(Ready));
        await new UnsentSubscription(Instructions).Handle((1, "设备不空闲"), default);
        check(Rows[0].State == Ready && Rows[0].errorInformation?.Contains("设备不空闲") == true, "还没发出去的：照常记下原因");
    }

    /// <summary>人工完成、取消</summary>
    private static async Task ManualAsync(Action<bool, string> check)
    {
        Reset(Car(Running, 3001), Belt(Created));
        Orders[3001] = new RMSTasks { Task_no = 3001, Rms_Id = 7, status = 3, job_id = "RMS-3001" };
        await CompleteAsync(2);
        check(Rows.Count == 2 && States == "Running、Created" && Refused, $"车还在送货，完成最后一段输送：拒绝（{string.Join("；", Calls)}）");
        Reset(Belt(Running, 3001), Belt(Created), Belt(Created));
        await CompleteAsync(2);
        check(States == "Running、Completed、Created", $"完成中间段，前面还没做完：后面的段先不放行（{States}）");
        await CompleteAsync(1);
        check(States == "Completed、Completed、Ready", $"前面的也做完了：放行第一条没做完的段（{States}）");
        Calls.Clear();
        await CompleteAsync(1);
        check(States == "Completed、Completed、Ready" && Refused, $"已经做完的段再点完成：拒绝，什么都不改（{States}，{string.Join("；", Calls)}）");

        Reset(Belt(Finished, 3001, 3), Car(Ready, 0, 4), Belt(Created, 0, 4));
        await CompleteAsync(-1);
        check(Rows.Count == 0 && Calls.SequenceEqual(["负载 4 -1", "WMS Complete"]), $"完成整单：只减还没做完的路径，每条一次（{string.Join("；", Calls)}）");

        Reset(Belt(Finished, 3001, 3), Car(Finished, 3002, 4));
        await CancelAsync(-1);
        check(Rows.Count == 2 && Refused, $"整组都做完了再取消整单：拒绝，不把已送到的单记成取消（{string.Join("；", Calls)}）");
        await CancelAsync(2);
        check(Rows.Count == 2 && Calls.Count == 2 && Calls[1].StartsWith("提示"), "整组都做完了取消最后一段：同样拒绝");
    }

    /// <summary>拆单：接单时控制单已经不是 0</summary>
    private static async Task GenerateAsync(Action<bool, string> check)
    {
        foreach (bool accepts in new[] { true, false })
        {
            Reset();
            _accepts = accepts;
            var warehouse = Fake<IWarehouseRepository>((_, a) => new KeyValuePair<string, string>((string)a[0], "1801"));
            var generate = new AutoGenerateCommand();
            AutoGenerateCommandHandler Handler() => new(NullLogger<AutoGenerateCommandHandler>.Instance, new ServiceCollection().AddSingleton(Devices).AddSingleton(warehouse).BuildServiceProvider(), Bus, Fake<Kean.Domain.INotification>((_, _) => 0), warehouse, Devices, Instructions, Rms, Wms, null);
            await Handle(Handler(), generate);
            await Handle(Handler(), generate.Next);
            check(Rows.Count == (accepts ? 1 : 0) && Loads == 0, accepts ? $"拆单：接单成功，生成 {Rows.Count} 条指令" : $"拆单时控制单已不是 0：不生成指令（{Rows.Count} 条）");
        }
    }

    /// <summary>后台事件：处理出错、提交时断库</summary>
    private static async Task EventsAsync(Action<bool, string> check)
    {
        int commits = 0, rollbacks = 0;
        var handled = new List<int>();
        IUnitOfWork uow = null;
        uow = Fake<IUnitOfWork>((m, _) =>
        {
            if (m == "Dispose") rollbacks++;   // 没提交的，释放时回滚
            if (m == "Exit" && ++commits == 2) throw new TimeoutException("测试：提交时断库");
            return m is "Enter" or "Exit" ? uow : null;
        });
        var sp = new ServiceCollection().AddSingleton(uow).AddScoped<Kean.Domain.INotification, Notification>().AddSingleton(new EventSub(p => { handled.Add(p); if (p == 3) throw new InvalidOperationException("测试：处理出错"); })).BuildServiceProvider();
        var subscriptions = (IDictionary<string, IEnumerable<Type>>)typeof(EventBus).GetProperty("Subscription", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null);
        subscriptions["测试"] = [typeof(EventSub)];
        var bus = new EventBus(sp, NullLogger<EventBus>.Instance);
        await bus.StartAsync(default);
        for (int i = 0; i < 6; i++) await bus.Publish("测试", i);
        for (int i = 0; i < 100 && (handled.Count < 6 || rollbacks < 6); i++) await Task.Delay(20);
        await bus.StopAsync(default);
        subscriptions.Remove("测试");
        check(handled.SequenceEqual([0, 1, 2, 3, 4, 5]), $"后台事件：第 2 个提交时断库，后面的照常处理（处理了 {handled.Count} 个）");
        check(commits == 5, $"后台事件：处理出错的那个不提交，写了一半的回滚（提交了 {commits} 次，应为 5 次）");
    }
    private sealed class EventSub(Action<int> handle) : ISubscription { public Task Handle(object payload, CancellationToken cancellationToken) { handle((int)payload); return Task.CompletedTask; } }

    // ---------- 真实处理程序 ----------

    private static Task Handle<T>(IRequestHandler<T> handler, T command) where T : IRequest => handler.Handle(command, default);

    private static async Task ReportAsync(DeviceState from, DeviceState to)
    {
        var e = new AutoReceiveSuccessEvent { Device = new Device { Id = "12004", State = from, Routes = [3], Parameter = [], Locked = [] }, State = to, Instruction = 3001 };
        var services = new ServiceCollection().AddSingleton(Devices).AddSingleton(Instructions).AddSingleton(Wms).AddLogging().BuildServiceProvider();
        foreach (var type in new[] { typeof(AutoReceiveSuccessEventHandler_Route), typeof(AutoReceiveSuccessEventHandler_Instruction) })
            await ((INotificationHandler<AutoReceiveSuccessEvent>)ActivatorUtilities.CreateInstance(services, type)).Handle(e, default);
    }

    private static AutoSendCommandHandler SendHandler() => new(NullLogger<AutoSendCommandHandler>.Instance, Fake<IServiceProvider>((_, a) => (Type)a[0] == typeof(Kean.Domain.Device.Connections.SiemensPlcConnection) ? new Plc() : null), Bus, Fake<IEventBus>((_, _) => null), Fake<Kean.Domain.INotification>((_, _) => 0), Fake<AutoMapper.IMapper>((_, _) => null), Devices, Instructions);
    private static async Task SendAsync() { for (var c = new AutoSendCommand(); c != null; c = c.Next) await Handle(SendHandler(), c); }
    private static AutoGetManageTaskCommandHandler TakeHandler() => new(NullLogger<AutoGetManageTaskCommandHandler>.Instance, Instructions, Wms, Rms);
    private static async Task TakeAsync() { for (var c = new AutoGetManageTaskCommand(); c != null; c = c.Next) await Handle(TakeHandler(), c); }

    private static readonly IKernelManualPort Kernel = Fake<IKernelManualPort>((m, _) => m is "Manages" or "get_IsActive" ? true : null);
    private static readonly ICellCommonRepository Cells = Fake<ICellCommonRepository>((_, _) => null);
    private static Task CompleteAsync(int id) => Handle(new ManualCompleteCommandHandler(NullLogger<ManualCompleteCommandHandler>.Instance, Bus, Devices, Instructions, Wms, Rms, Cells, Kernel), new ManualCompleteCommand { Id = id, Operator = "z" });
    private static Task CancelAsync(int id) => Handle(new ManualDeleteCommandHandler(NullLogger<ManualDeleteCommandHandler>.Instance, Bus, Devices, Instructions, Wms, Rms, Cells, Kernel), new ManualDeleteCommand { Id = id, Operator = "z" });

    // ---------- 假仓储 ----------

    private static readonly IInstructionRepository Instructions = Fake<IInstructionRepository>((m, a) =>
    {
        IEnumerable<Instruction> Hit() => Rows.Where(i => (((string, object)[])a[0]).All(f => Equals(typeof(Instruction).GetProperty(f.Item1)!.GetValue(i), f.Item2))).Select(Copy).ToList();
        bool Set(InstructionState to, IEnumerable<InstructionState> from, string error = null)
        {
            if (Rows.FirstOrDefault(i => i.Id == (int)a[0]) is not { } row || from != null && !from.Contains(row.State)) return false;
            (row.State, row.errorInformation) = (to, error);
            return true;
        }
        switch (m)
        {
            case "GetInstructions": return Hit();
            case "GetInstruction": return Hit().FirstOrDefault();
            case "GetFourVehicleInstruction":
                return Rows.Where(i => i.State == Sent && i.Type == InstructionType.LanewayVirtual).Select(i => new JObject { ["TASK_ID"] = i.Id, ["TASK_STATUS"] = "Sent", ["TASK_NUMBER"] = i.Number,
                    ["TASK_START_DEVICE"] = "1801", ["TASK_END_DEVICE"] = "1801", ["TASK_START_COORD"] = "01-08-03", ["TASK_END_COORD"] = "01-08-05", ["TASK_BARCODE"] = "B", ["TASK_LEVEL"] = 0, ["TASK_GROUP"] = i.Task, ["TASK_ORDER"] = i.Index }).ToList();
            case "CreateInstruction": var add = (Instruction)a[0]; add.Id = Rows.Count + 1; Rows.Add(Copy(add)); return add.Id;
            case "UpdateState": return Set((InstructionState)a[1], a[2] as IEnumerable<InstructionState>, a.Last() as string);
            case "RunInstruction": return Set(Running, null);
            case "SendInstruction":
                bool sent = Set(Sent, typeof(IInstructionRepository).GetMethod(m)!.ReturnType == typeof(Task) ? null : [Ready]);   // 旧版不看原来的状态
                if (sent) Rows.First(i => i.Id == (int)a[0]).Number = (int)a[1];
                return sent;
            case "DeleteInstruction": Rows.RemoveAll(i => ((int[])a[0]).Contains(i.Id)); return null;
            default: throw new NotSupportedException(m);
        }
    });
    private static Instruction Copy(Instruction i) => (Instruction)typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(i, null);

    private static readonly IDeviceRepository Devices = Fake<IDeviceRepository>((m, a) =>
    {
        if (m == "LoadRoute") Calls.Add($"负载 {a[0]} {a[1]}");
        if (m == "GetDevice" && (string)a[0] == "PLC")
            return new Device { Id = "PLC", Enabled = true, Type = DeviceType.Conveyor, Parameter = new JObject { ["connection"] = "SiemensPlcConnection" }, Driver = typeof(Kean.Domain.Device.Drivers.ConveyorStandardDriver), Locked = [], Routes = [] };
        return m == "GetDevice" ? new Device { Id = (string)a[0], Enabled = true, Type = DeviceType.Laneway, Parameter = [], Driver = typeof(Kean.Domain.Device.Drivers.LanewayStandardDriver), Locked = [], Routes = [] } : null;
    });

    private static readonly IInterfaceService Wms = Fake<IInterfaceService>((m, a) =>
    {
        switch ((string)a[1])
        {
            case "Get": return new JObject { ["Type"] = 1 };
            case "Load": return new[] { new JObject { ["Id"] = 88, ["Barcode"] = "TP1", ["Original"] = "01-08-03", ["Destination"] = "01-08-05", ["Priority"] = "1" } };
            case "Accept": return _accepts;
            default: Calls.Add($"WMS {a[1]}"); return true;
        }
    });

    private static readonly IRMSTaskRepository Rms = Fake<IRMSTaskRepository>((m, a) =>
    {
        switch (m)
        {
            case "RMSInsertDeviceTask": var t = (RMSTasks)a[0]; Orders[t.Task_no] = t; return true;
            case "GetRmsTaskByTaskNo": return Orders.GetValueOrDefault((long)a[0]);
            case "GetRMSTaskNoAlreadyExist": return Orders.TryGetValue((long)a[0], out var row) ? new[] { row } : Array.Empty<RMSTasks>();
            case "updateRmsStatusBayHand": Orders[(long)a[0]].status = (int)a[1]; return true;
            default: return null;
        }
    });

    private static readonly ICommandBus Bus = Fake<ICommandBus>((m, a) => { if (m == "Notify") Calls.Add($"提示 {a[1]} {a[2]}"); return null; });

    /// <summary>假 PLC：一直报空闲，记写了几次</summary>
    private sealed class Plc : Kean.Domain.Device.Connections.SiemensPlcConnection
    {
        public static int Written;
        public override Task Open() => Task.CompletedTask;
        public override Task Close() => Task.CompletedTask;
        public override Task<byte[]> Read(string device) => Task.FromResult(new byte[10]);
        public override Task Write(string device, byte[] data) { Written++; return Task.CompletedTask; }
    }

    /// <summary>接口替身：按方法名给返回值，null = 默认值；异步方法自动包成已完成的 Task</summary>
    private static T Fake<T>(Func<string, object[], object> call) where T : class
    {
        var p = DispatchProxy.Create<T, Answers>();
        ((Answers)(object)p).Call = call;
        return p;
    }
    public class Answers : DispatchProxy
    {
        internal Func<string, object[], object> Call;
        protected override object Invoke(MethodInfo m, object[] a)
        {
            var value = Call(m!.Name, a ?? []);
            var type = m.ReturnType;
            if (type == typeof(Task)) return Task.CompletedTask;
            bool task = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>);
            var inner = task ? type.GetGenericArguments()[0] : type;
            if (inner == typeof(void)) return null;
            value ??= inner.IsValueType ? Activator.CreateInstance(inner)
                : inner.IsGenericType && inner.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? Array.CreateInstance(inner.GetGenericArguments()[0], 0) : null;
            return task ? typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [value]) : value;
        }
    }
}
