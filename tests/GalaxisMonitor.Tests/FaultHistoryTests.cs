using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using System.Reflection;

/// <summary>四向车故障历史：每个故障码一条，各有各的开始和恢复时间。用假仓储，不写数据库</summary>
static class FaultHistoryTests
{
    public class Fake : DispatchProxy
    {
        public Func<MethodInfo, object?[], object?> On = null!;
        protected override object? Invoke(MethodInfo? m, object?[]? args) => On(m!, args!);
    }

    private static T Make<T>(Func<MethodInfo, object?[], object?> on) where T : class
    {
        var p = DispatchProxy.Create<T, Fake>();
        ((Fake)(object)p).On = on;
        return p;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var rows = new List<(int Code, DateTime Start, DateTime End, Instruction? Task, string? Cell)>();
        var devices = Make<IDeviceRepository>((m, a) =>
        {
            if (m.Name != nameof(IDeviceRepository.ArchiveError)) throw new NotSupportedException(m.Name);
            rows.Add(((int)a[1]!, (DateTime)a[2]!, (DateTime)a[3]!, (Instruction?)a[4], (string?)a[5]));
            return Task.CompletedTask;
        });
        var tasks = Make<IRMSTaskRepository>((m, _) => m.Name == nameof(IRMSTaskRepository.GetCurrentVehicleTask)
            ? Task.FromResult(new List<RMSTasks> { new() { Task_no = 9, status = 999 }, new() { Task_no = 25, status = 3, pallet_barcode = "P1", Start_cell = "01-01-01", End_Cell = "01-02-02" } })
            : throw new NotSupportedException(m.Name));

        async Task Send(DeviceState state, string errors, string cell)
        {
            await Task.Delay(20);
            var data = new Data { State = state, Raw = new JObject { ["ErrorList"] = errors, ["CurrentCell"] = cell } };
            var command = new AutoReceiveTcpCommand { Device = "901", Data = data, Changed = true };
            typeof(AutoReceiveTcpCommand).GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes)!.Invoke(command, null);   // 平时由命令总线先校验
            await new AutoReceiveTcpCommandHandler(NullLogger<AutoReceiveTcpCommand>.Instance, devices, tasks).Handle(command, default);
        }

        await Send(DeviceState.Error, "14", "01-01-05");
        await Send(DeviceState.Error, "14;17", "01-01-06");
        check(rows.Count == 0, "故障还没消除：不写历史");
        await Send(DeviceState.Error, "17", "01-01-07");
        check(rows.Count == 1 && rows[0] is { Code: 14, Cell: "01-01-05", Task: { Number: 25, Barcode: "P1", Original: "01-01-01", Destination: "01-02-02" } } && rows[0].End > rows[0].Start,
            "先消除的故障先写，带发生时的位置和任务");
        await Send(DeviceState.Offline, "", "");
        check(rows.Count == 1, "断线不算故障消除");
        await Send(DeviceState.Error, "17", "01-01-07");
        await Send(DeviceState.Idle, "", "01-01-07");
        check(rows.Count == 2 && rows[1] is { Code: 17, Cell: "01-01-06" } && rows[1].Start > rows[0].Start && rows[1].End > rows[0].End, "两个故障各有各的开始和恢复时间");
        await Send(DeviceState.Error, "", "01-01-07");
        await Send(DeviceState.Idle, "", "01-01-07");
        check(rows.Count == 3 && rows[2].Code == -1, "车报异常但没有故障码：记 -1");
        await Send(DeviceState.Running, "", "01-01-08");
        check(rows.Count == 3, "没有故障：不写历史");
        Console.WriteLine("四向车故障历史：通过");
    }
}
