using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动创建/重发命令处理程序
    /// </summary>
    public sealed class ManualSendCommandHandler(
        ILogger<ManualSendCommandHandler> logger,       // 日志
        IServiceProvider serviceProvider,               // 服务供应商
        ICommandBus commandBus,                         // 命令总线
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,    // 指令仓库
        CommonOption common,
        IKernelManualPort kernelManual,         // 手动换层转调内核
        Lifts.ILiftOperator lifts               // shk：换层指令组重发转提升机服务
    ) : CommandHandler<ManualSendCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualSendCommand command, CancellationToken cancellationToken)
        {
            // shk 2026-12-18：手动换层只走内核：内核人工移车到目标层的格，路上经提升机端口换层（叫梯 → 层间线复查 → 进梯 → 乘梯 → 出梯）。
            // shk：旧的"手动建 task_kind = 5 的 rms 换层任务"已删（旧路径不再控制提升机，建了也走不通）；内核没接管这台车时直接提示，不建任务。
            if (command.ValidationResult.IsValid && command.Id == 0 && command.Type == InstructionType.ElevatorChangeLayer)
            {
                if (!int.TryParse(command.Device, out var kernelVehicle) || !kernelManual.Manages(kernelVehicle))
                {
                    await commandBus.Notify(nameof(command.Device), ErrorEnum.内核人工命令未执行, $"{command.Device}：内核没有接管这台车，手动换层只能对内核管理的车下发",
                        cancellationToken: cancellationToken);
                    return;
                }
                // shk 2026-12-18：手动换层开关（任务中心"人工指定目标格"）关：前端只填目标层号（1~2 位数字）→ 内核按层均衡的选点规则在目标层选停车格（MoveToLayer）；
                // shk：开：填 8 位目标格码，照旧人工移车（Move）
                var dest = command.DestinationCoordinate?.Trim();
                if (dest is { Length: >= 1 and <= 2 } && dest.All(char.IsAsciiDigit))
                {
                    var (done, message) = await kernelManual.MoveToLayer(kernelVehicle, int.Parse(dest), "手动换层（系统选停车格）", KernelManualRoute.OperatorOf(command.Operator));
                    Output(nameof(command.Message), message);
                    if (!done)
                    {
                        await commandBus.Notify(nameof(command.DestinationCoordinate), ErrorEnum.内核人工命令未执行, $"{command.Device} → 第 {dest} 层：{message}",
                            cancellationToken: cancellationToken);
                    }
                    return;
                }
                var target = command.DestinationCoordinate?.Length == 8 ? common.GetCellFromZXY(command.DestinationCoordinate) : null;
                if (target == null)
                {
                    await commandBus.Notify(nameof(command.DestinationCoordinate), ErrorEnum.四向车起点或终点坐标不正确, command.DestinationCoordinate,
                        cancellationToken: cancellationToken);
                    return;
                }
                Output(nameof(command.Message), (await KernelManualRoute.ExecuteOrNotify(kernelManual, commandBus, "Move", kernelVehicle, target.cell_code,
                    "手动换层", command.Operator, nameof(command.Device), command.Device, cancellationToken)).Message);
                return;
            }
            if (command.ValidationResult.IsValid)
            {
                // 标准指令
                if (command.Id.HasValue)
                {
                    // 手动创建指令
                    if (command.Id.Value == 0)
                    {
                        {

                            var instruction = new Instruction
                            {
                                Barcode = command.Barcode,
                                Type = command.Type,
                                Parameters = command.Parameters,
                                State = InstructionState.Ready,
                                Timestamp = DateTime.Now
                            };
                            // 设备校验
                            var device = await deviceRepository.GetDevice(command.Device);
                            if (device == null)
                            {
                                await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                                    cancellationToken: cancellationToken);
                                return;
                            }
                            if (string.IsNullOrEmpty(command.OriginalCoordinate))
                            {
                                instruction.Original = device.Id;
                                instruction.OriginalDevice = device.Id;
                                instruction.OriginalCoordinate = StationCoordinate.Pick(device) ?? string.Empty;
                            }
                            else
                            {
                                instruction.Original = command.OriginalCoordinate;
                                instruction.OriginalDevice = device.Id;
                                instruction.OriginalCoordinate = command.OriginalCoordinate;
                            }
                            // 目标校验
                            if (string.IsNullOrEmpty(command.Forward))
                            {
                                command.Forward = command.Device;
                            }
                            else
                            {
                                if (command.Forward != command.Device)
                                {
                                    device = await deviceRepository.GetDevice(command.Forward);
                                    if (device == null)
                                    {
                                        await commandBus.Notify(nameof(command.Forward), ErrorEnum.目标设备不存在, command.Forward,
                                            cancellationToken: cancellationToken);
                                        return;
                                    }
                                }
                            }
                            if (string.IsNullOrEmpty(command.DestinationCoordinate))
                            {
                                instruction.Destination = device.Id;
                                instruction.DestinationDevice = device.Id;
                                instruction.DestinationCoordinate = StationCoordinate.Drop(device) ?? string.Empty;
                            }
                            else
                            {
                                instruction.Destination = command.DestinationCoordinate;
                                instruction.DestinationDevice = device.Id;
                                if (command.Type == InstructionType.ConveyorSend)
                                {
                                    instruction.DestinationDevice = command.DestinationCoordinate;
                                }
                               
                                instruction.DestinationCoordinate = command.DestinationCoordinate;
                            }
                            // 创建指令
                            instruction.Id = await instructionRepository.CreateInstruction(instruction);
                            // 日志
                            logger.LogInformation(DomainParameter.LogEventId,
                                "手动创建指令 #{Id}：设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Original}】，终点坐标【{Destination}】，条码【{Barcode}】。",
                                instruction.Id,
                                instruction.OriginalDevice,
                                (int)instruction.Type % 10,
                                instruction.DestinationDevice,
                                instruction.OriginalCoordinate,
                                instruction.DestinationCoordinate,
                                instruction.Barcode);






                        }
                    }
                    // 手动重发指令
                    else
                    {
                        // 获取指令信息
                        var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Id), command.Id.Value));
                        if (instruction == null)
                        {
                            await commandBus.Notify(nameof(command.Id), ErrorEnum.指令不存在, command.Id.Value,
                                cancellationToken: cancellationToken);
                            return;
                        }
                        // shk：换层指令组的行（2026-12-18 换层重构）：不走驱动编码，转提升机服务用同一任务号重发
                        if (Lifts.LiftChangeRows.Is(instruction))
                        {
                            await ResendLiftAsync(instruction, cancellationToken);
                            return;
                        }
                        // 仅允许针对已下达且未完成的指令
                        if (instruction.Number == 0 || instruction.State == InstructionState.Completed)
                        {
                            await commandBus.Notify(nameof(command.Id), ErrorEnum.指令状态不合法, command.Id.Value,
                                cancellationToken: cancellationToken);
                            return;
                        }
                        try
                        {
                            // 写入下位机 
                            var device = await deviceRepository.GetDevice(instruction.OriginalDevice);
                            if (device != null && device.Type != DeviceType.Laneway)
                            {
                                var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                    .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, instruction, InstructionHeader.Instruct))
                                    .ContinueWith(t => t.Exception, cancellationToken);
                                if (exception != null)
                                {
                                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                                        cancellationToken: cancellationToken);
                                    return;
                                }
                            }
                            // 日志
                            logger.LogInformation(DomainParameter.LogEventId,
                                "手动重发指令 #{Id}：设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Original}】，终点坐标【{Destination}】，条码【{Barcode}】。",
                                instruction.Id,
                                instruction.OriginalDevice,
                                (int)instruction.Type % 10,
                                instruction.DestinationDevice,
                                instruction.OriginalCoordinate,
                                instruction.DestinationCoordinate,
                                instruction.Barcode);
                        }
                        catch (Exception ex)
                        {
                            await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, ex.InnerException,
                                   cancellationToken: cancellationToken);
                            return;
                        }
                     
                        
                       
                    }
                }
                // 自定义指令
                else
                {
                    // 设备校验
                    var device = await deviceRepository.GetDevice(command.Device);
                    if (device == null)
                    {
                        await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                            cancellationToken: cancellationToken);
                        return;
                    }
                    // 写入下位机
                    var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                        .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, new() { Parameters = command.Parameters }, InstructionHeader.Instruct))
                        .ContinueWith(t => t.Exception, cancellationToken);
                    if (exception != null)
                    {
                        await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                            cancellationToken: cancellationToken);
                        return;
                    } 
                    // 日志
                    logger.LogInformation(DomainParameter.LogEventId,
                        "下发自定义指令：设备【{Device}】，参数【{Parameters}】。",
                        command.Device,
                        command.Parameters);
                }
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }

        /// <summary>
        /// shk：重发换层指令组的一行：取车行 = 同一任务号、同一层间线设备重写取车命令；送车行 = 确认轿厢有车（.0，最多等 10 秒）后重写入车完成 5 和送车命令（同一任务号）；
        /// shk：车进 / 车出提升机由内核执行，不能重发。已完成的行不能重发
        /// </summary>
        private async Task ResendLiftAsync(Instruction instruction, CancellationToken cancellationToken)
        {
            string attempted = $"重发换层指令 #{instruction.Id}";
            string why = null;
            Lifts.LiftResult r = null;
            if (instruction.State == InstructionState.Completed)
            {
                why = "这一步已完成，不能重发";
            }
            else if (instruction.Type == InstructionType.ElevatorPickup)
            {
                r = uint.TryParse(instruction.DestinationDevice, out var target)
                    ? await lifts.ResendAsync(instruction.OriginalDevice, Protocols.ElevatorCommand.Pickup, instruction.Number, target, cancellationToken)
                    : Lifts.LiftResult.Fail($"取车行的目标设备 {instruction.DestinationDevice} 不是层间线设备号");
            }
            else if (instruction.Type == InstructionType.ElevatorSend)
            {
                int toLayer = 0;
                try { toLayer = Newtonsoft.Json.Linq.JObject.Parse(instruction.Parameters ?? "{}").Value<int?>("to") ?? 0; } catch (Exception) { }
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                r = toLayer > 0
                    ? await lifts.EntryDoneAndSendAsync(instruction.OriginalDevice, toLayer, instruction.Number, cts.Token)
                    : Lifts.LiftResult.Fail("送车行没有目标层");
                if (!r.Ok && cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    r = Lifts.LiftResult.Fail("10 秒内轿厢没检测到车（.0 无物），不能重发送车");
                }
            }
            else
            {
                why = "车进 / 车出提升机由调度内核执行，不能重发（结束换层请对这组用完成指令组或删除指令组）";
            }
            why ??= r is { Ok: false } ? r.Reason : null;
            if (why != null)
            {
                await commandBus.Notify(nameof(ManualSendCommand.Id), ErrorEnum.内核人工命令未执行, $"{attempted}：{why}", cancellationToken: cancellationToken);
                return;
            }
            logger.LogInformation(DomainParameter.LogEventId, "手动重发换层指令 #{Id}：提升机【{Device}】，{Type}，任务号【{Number}】，目标设备【{Forward}】。",
                instruction.Id, instruction.OriginalDevice, instruction.Type, instruction.Number, instruction.DestinationDevice);
        }
    }
}
