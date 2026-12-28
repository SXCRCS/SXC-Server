using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Kean.Domain.Device.States;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Ocsp;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动创建/重发命令处理程序
    /// </summary>
    public sealed class ManualVehiclesSendCommandHandler(
        ILogger<ManualVehiclesSendCommandHandler> logger,       // 日志
        IServiceProvider serviceProvider,               // 服务供应商
        ICommandBus commandBus,                         // 命令总线
        CommonOption com,
        IWcsDevieRepository wcsDevieRepository,
        IRMSTaskRepository rMSTaskRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        ICellCommonRepository cellCommonRepository,
         CGetInfo cGetInfo,
        IKernelManualPort kernelManual          // 旧人工入口转调内核（E-4）
    ) : CommandHandler<ManualVehiclesSendCommand>
    {
        /// <summary>
        /// 处理程序
        /// 四向车下发任务和重发
        /// </summary>
        public override async Task Handle(ManualVehiclesSendCommand command, CancellationToken cancellationToken)
        {
            // E-4：内核以 Active 管理该车时：指定车去某格 → 内核人工移车（不再手动建 rms_tasks）；手动重发 → 拒绝
            if (command.ValidationResult.IsValid && int.TryParse(command.Device, out var kernelVehicle) && kernelManual.Manages(kernelVehicle))
            {
                if (command.Id != 0)
                {
                    await KernelManualRoute.Reject(commandBus, nameof(command.Id), command.Id, cancellationToken);
                    return;
                }
                var target = command.OriginalCoordinate?.Length == 8 ? com.GetCellFromZXY(command.OriginalCoordinate) : null;
                if (target == null)
                {
                    await commandBus.Notify(nameof(command.OriginalCoordinate), ErrorEnum.起点设备不存在, command.OriginalCoordinate,
                        cancellationToken: cancellationToken);
                    return;
                }
                await KernelManualRoute.ExecuteOrNotify(kernelManual, commandBus, "Move", kernelVehicle, target.cell_code,
                    "旧界面指定车去某格", command.Operator, nameof(command.Device), command.Device, cancellationToken);
                return;
            }
            if (command.ValidationResult.IsValid)
            {
                if (command.Id == 0)
                {
                    //if (command.OriginalCoordinate?.Length == 8 && command.DestinationCoordinate?.Length == 8)
                    if (command.OriginalCoordinate?.Length == 8 )
                    {
                        var startCellCode = command.OriginalCoordinate;
                        var startCell = com.GetCellFromZXY(startCellCode);
                        //var endCellCode = command.DestinationCoordinate;
                        //var endCell = com.GetCellFromZXY(endCellCode);
                        var endCellCode = startCellCode;
                        var endCell = startCell;
                        if (startCell != null && endCell != null && startCell.f_z == endCell.f_z)
                        {
                            var vehiclesDevice = await wcsDevieRepository.GetWCSDevice(Convert.ToInt32(command.Device));
                            if (vehiclesDevice == null)
                            {
                                await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                                                               cancellationToken: cancellationToken);
                                return;
                            }
                            var rmsId = await com.GetRmsTaskNo(serviceProvider);
                            if (rmsId <= 0)   // 库读不到，没取到任务号：不建单
                            {
                                await commandBus.Notify(nameof(command.Id), ErrorEnum.数据读取失败, "没有取到任务号，请稍后再试", cancellationToken: cancellationToken);
                                return;
                            }
                            var rmsTask = new RMSTasks
                            {
                                Task_no = rmsId,
                                Relative_task_no = -1,
                                Start_Device = startCell.lane_way,
                                Start_cell = startCell.cell_code,
                                End_Device = endCell.lane_way,
                                End_Cell = endCell.cell_code,
                                Current_Cell = startCell.cell_code,
                                Rms_Id = Convert.ToInt32(command.Device),
                                Rms_no = Convert.ToInt32(command.Device),
                                pallet_barcode = command.Device + "Hand",
                                status = command.status,
                                task_level = 0,
                                task_kind = command.taskKind,
                                br_back = 0,
                                create_time = DateTime.Now,
                                Start_Z = startCell.f_z,
                                End_Z = endCell.f_z,
                                Error_SplitStatus = 0
                            };
                            //向数据库中插入数据
                            var result = await rMSTaskRepository.RMSInsertDeviceTask(rmsTask);
                            if (result)
                            {
                                logger.LogInformation(1,
                                    "手动创建指令 #{Id}：起点设备【{Device}】，步骤【{Type}】，终点坐标【{Forward}】，任务类型【{Original}】。",
                                    rmsId,
                                    startCell.cell_code,
                                    command.status,
                                     endCell.cell_code,
                                    command.taskKind);
                            }

                        }
                    }
                    else
                    {
                        await commandBus.Notify(nameof(command.OriginalCoordinate), ErrorEnum.起点设备不存在, command.OriginalCoordinate,
                                       cancellationToken: cancellationToken);
                        return;
                    }

                }
                // 手动重发指令
                else
                {
                    int intVehicle = Convert.ToInt32(command.Device);
                    // 获取指令信息
                    var vehiclesDevice = await wcsDevieRepository.GetWCSDevice(intVehicle);
                    if (vehiclesDevice == null)
                    {
                        await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                                                             cancellationToken: cancellationToken);
                        return;

                    }

                    var rmsTask = await rMSTaskRepository.GetRMSTaskNo(command.Id);
                    if (rmsTask == null)
                    {
                        await commandBus.Notify(nameof(command.Id), ErrorEnum.指令不存在, command.Id,
                         cancellationToken: cancellationToken);
                        return;
                    }

                    MDevice CurDeviceInfo = cGetInfo.GetDeviceInfo(intVehicle);
                    var inster = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(command.Id);
                    //if (inster != null && (inster.FirstOrDefault()?.status < 6  && inster.FirstOrDefault()?.status >1))
                    if (inster != null&&inster.FirstOrDefault()?.status >1&& CurDeviceInfo.MotionStatus!=0)
                    {
                        await commandBus.Notify(nameof(command.Id), ErrorEnum.指令状态不合法, command.Id,
                            cancellationToken: cancellationToken);
                        return;
                    }

                    var deleteRmsTask = await rmsInstructionsRepository.DeleteInstructionTask(command.Id);
                    if (deleteRmsTask >0 )
                    {
                        await cellCommonRepository.UpdateRunStatusRms(Convert.ToInt32(command.Device));
                        logger.LogInformation(1,"手动重发任务"+ command.Id.ToString()+"****设备号***"+ command.Device);
                    }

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
