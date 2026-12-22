using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 接收 TCP 设备状态变化命令处理程序（仅在状态字段发生变化时由 AutoConnectTcpCommandHandler 触发；
    /// 调度内核的每帧实时上报已由 AutoConnectTcpCommandHandler 通过 Domain.Shared.IKernelVehicleFeed 单例直投，不再经此 Handler）。
    /// 四向车故障在这里写故障历史（T_DEVICE_ERROR）：每个故障码一条，消除时写入，各有各的开始和恢复时间。
    /// </summary>
    public sealed class AutoReceiveTcpCommandHandler(
        ILogger<AutoReceiveTcpCommand> logger, // 日志
        IDeviceRepository deviceRepository,    // 设备仓库
        IRMSTaskRepository taskRepository      // 四向车任务仓库
    ) : CommandHandler<AutoReceiveTcpCommand>
    {
        private const int NO_CODE = -1; // 车报异常但没有故障码（与内核 VehicleExecutorView.FaultCode 同一写法）

        // 还没消除的故障：车号 → 故障码 → 发生时的情况。同一台车的上报是逐帧串行处理的；只在内存，程序重启后从重新收到时算起
        private static readonly ConcurrentDictionary<string, Dictionary<int, (DateTime Start, Instruction Task, string Location)>> _open = new();

        public override async Task Handle(AutoReceiveTcpCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid || command.Data == null || !command.Changed)
            {
                return;
            }

            logger.LogInformation(DomainParameter.LogEventId,
                "收到穿梭板状态变化：设备【{Device}】，状态【{State}】，载物【{Loaded}】，故障【{Error}】，任务序号【{Instruction}】。",
                command.Device,
                command.Data.State,
                command.Data.Loaded,
                command.Data.Error,
                command.Data.Instruction);

            // 断线时不知道故障还在不在，等重新连上再比较
            if (command.Data.State != DeviceState.Offline)
            {
                await ArchiveFaults(command.Device, command.Data);
            }
        }

        /// <summary>
        /// 当前报文里的故障码
        /// </summary>
        public static HashSet<int> FaultsOf(Data data)
        {
            var codes = (data.Raw?.Value<string>("ErrorList") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet();
            // 异常状态、托板异常，但没带故障码
            if (codes.Count == 0 && (data.State == DeviceState.Error || data.Raw?.Value<int?>("palletStatus") == 2))
            {
                codes.Add(NO_CODE);
            }
            return codes;
        }

        /*
         * 新出现的故障记下发生时间、位置和任务；消除的写入故障历史
         */
        private async Task ArchiveFaults(string device, Data data)
        {
            var codes = FaultsOf(data);
            var open = _open.GetOrAdd(device, _ => new());
            var now = DateTime.Now;

            foreach (var code in open.Keys.Except(codes).ToList())
            {
                var (start, task, location) = open[code];
                await deviceRepository.ArchiveError(device, code, start, now, task, location);
                open.Remove(code);
            }

            var added = codes.Except(open.Keys).ToList();
            if (added.Count > 0)
            {
                var task = int.TryParse(device, out var rms)
                    ? (await taskRepository.GetCurrentVehicleTask(rms)).FirstOrDefault(t => t.status > 0 && t.status < 600)
                    : null;
                var instruction = task == null ? null : new Instruction
                {
                    Number = (int)task.Task_no,
                    Type = InstructionType.LanewayVirtual,
                    Barcode = task.pallet_barcode,
                    Original = task.Start_cell,
                    Destination = task.End_Cell
                };
                foreach (var code in added)
                {
                    open[code] = (now, instruction, data.Raw?.Value<string>("CurrentCell"));
                }
            }
        }
    }
}
