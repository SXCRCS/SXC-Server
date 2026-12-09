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
        IRMSTaskRepository rMSTaskRepository,
        IInterfaceService interfaceService,
        CommonOption common,
        AutoBettey autoBettey,
        IRmsvehiclesRepository rmsvehiclesRepository,
        IKernelManualPort kernelManual          // 旧人工入口转调内核（E-4）
    ) : CommandHandler<ManualSendCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualSendCommand command, CancellationToken cancellationToken)
        {
            // E-4：内核以 Active 管理该车时，手动换层转为内核人工移车到目标层的格（不再手动建 task_kind = 5 的 rms_tasks）
            if (command.ValidationResult.IsValid && command.Id == 0 && command.Type == InstructionType.ElevatorChangeLayer
                && int.TryParse(command.Device, out var kernelVehicle) && kernelManual.Manages(kernelVehicle))
            {
                var target = command.DestinationCoordinate?.Length == 8 ? common.GetCellFromZXY(command.DestinationCoordinate) : null;
                if (target == null)
                {
                    await commandBus.Notify(nameof(command.DestinationCoordinate), ErrorEnum.四向车起点或终点坐标不正确, command.DestinationCoordinate,
                        cancellationToken: cancellationToken);
                    return;
                }
                await KernelManualRoute.ExecuteOrNotify(kernelManual, commandBus, "Move", kernelVehicle, target.cell_code,
                    "旧界面手动换层", nameof(command.Device), command.Device, cancellationToken);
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
                        if (command.Type ==InstructionType.ElevatorChangeLayer)
                        {
                             var vehicleListCheack =  await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(command.Device));
                            //if (command.Device == null && !"1001,1002,1003,1004,1005,1006".Contains(command.Device))
                            if (command.Device == null && vehicleListCheack is not { })
                            {
                                await commandBus.Notify(nameof(command.Device), ErrorEnum.四向车号不存在, command.Device,
                                    cancellationToken: cancellationToken);
                                return;
                            }
                            var vehicleId = command.Device;
                            var RmstaskCount = await rMSTaskRepository.GetCurrentVehicleTask(Convert.ToInt32(vehicleId));
                            //查下IO_control没换层任务
                            var IOControlMessage = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, vehicleId);

                            if (RmstaskCount.Count() == 0 && (IOControlMessage == null || Convert.ToInt32(IOControlMessage) == 0))
                            {
                                //if (command.OriginalCoordinate != command.DestinationCoordinate && command.OriginalCoordinate.Length ==8 && command.DestinationCoordinate.Length == 8)
                                if (command.DestinationCoordinate.Length == 8)
                                {
                                   var vehicleInfo = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(vehicleId));
                                    if (vehicleInfo != null)
                                    {
                                        //int fromLayer = Convert.ToInt32(command.OriginalCoordinate.Substring(0, 2));
                                        int fromLayer = Convert.ToInt32(vehicleInfo.current_layer);
                                        int toLayer = Convert.ToInt32(command.DestinationCoordinate.Substring(0, 2));
                                        if (fromLayer == toLayer)
                                        {
                                            await commandBus.Notify(nameof(command.Device), ErrorEnum.四向车更换楼层和当前楼层一致, command.Device,
                                                     cancellationToken: cancellationToken);
                                            return;

                                        }
                                        string SeDevice = $"{180}{fromLayer}";
                                        string EnDevice = $"{180}{toLayer}";
                                        //var strStartCell = command.OriginalCoordinate;
                                        //Update KUn 2.0
                                        var strStartCell = vehicleInfo.current_cell;
                                        var strEndCell = command.DestinationCoordinate;
                                        var bean = new RMSTasks
                                        {
                                            Task_no = await common.GetRmsTaskNo(serviceProvider),
                                            Relative_task_no = -1,
                                            Start_Device = Convert.ToInt32(SeDevice),
                                            End_Device = Convert.ToInt32(EnDevice),
                                            Start_cell = strStartCell,
                                            Current_Cell = "0",
                                            End_Cell = strEndCell,
                                            Rms_Id = Convert.ToInt32(vehicleId),
                                            Rms_no = Convert.ToInt32(vehicleId),
                                            pallet_barcode = vehicleId,
                                            status = 1,
                                            origin_pallet_barcode = "-",
                                            deal_flag = 0,
                                            task_level = 0,
                                            remark = "手动换层任务",
                                            task_kind = 5,
                                            br_back = 0,
                                            create_time = DateTime.Now,
                                            Start_Z = fromLayer,
                                            End_Z = toLayer,
                                            Error_SplitStatus = 0
                                        };

                                        await autoBettey.CreateCrossBetteyTaskAsync(bean);
                                        logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****增加换层****车号:" + vehicleId + "起始层：" + fromLayer + "终止层:" + toLayer);
                                    }
                                }
                                else
                                {
                                    await commandBus.Notify(nameof(command.Device), ErrorEnum.四向车起点或终点坐标不正确, command.Device,
                                   cancellationToken: cancellationToken);
                                    return;
                                }


                            }
                            else
                            {
                                await commandBus.Notify(nameof(command.Device), ErrorEnum.四向车存在换层任务, command.Device,
                                   cancellationToken: cancellationToken);
                                return;
                            }

                        }
                        else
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
                                instruction.OriginalCoordinate = device.Parameter.Value<string>("coordinate") ?? string.Empty;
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
                                instruction.DestinationCoordinate = device.Parameter.Value<string>("coordinate") ?? string.Empty;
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
    }
}
