using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Common;
using Org.BouncyCastle.Ocsp;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动删除命令处理程序
    /// </summary>
    public sealed class ManualUpdateStepCommandHandler(
        ILogger<ManualUpdateStepCommandHandler> logger,     // 日志
        ICommandBus commandBus,                         // 命令总线
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,   // 指令仓库
        IInterfaceService interfaceService,              // 接口域共享服务
        IRMSTaskRepository rMSTaskRepository,
        ICellCommonRepository cellCommonRepository,
        CGetInfo cGetInfo,
        IRmsInstructionsRepository rmsInstructionsRepository,
        IKernelManualPort kernelManual          // 旧人工入口转调内核（E-4）
    ) : CommandHandler<ManualUpdateStepCommand>
    {
        /// <summary>
        /// 处理程序
        /// Update KUn 2.0 修改步骤
        /// </summary>
        public override async Task Handle(ManualUpdateStepCommand command, CancellationToken cancellationToken)
        {
            // E-4：内核以 Active 管理该车时，人工修改步骤直接拒绝（用户 2026-12-09 确认）
            if (command.ValidationResult.IsValid && kernelManual.Manages(command.vehicles))
            {
                await KernelManualRoute.Reject(commandBus, nameof(command.Id), command.Id, cancellationToken);
                return;
            }
            if (command.ValidationResult.IsValid)
            {
                var allowedTaskKinds = new[] { 1, 2, 3 };
                //判断任务类型  只有 1，2，3允许修改步骤
                if (allowedTaskKinds.Contains(command.taskKind))
                {
                    //判断当前修改的步骤是不是跟自己相等   
                    //1.利用任务号 取出当前任务
                    var curRMSTask = await rMSTaskRepository.GetRmsTaskByTaskNo(command.Id);
                    if (curRMSTask != null)
                    {
                        //判断修改的步骤是不是跟当前步骤一样，一样不让修改
                        if (command.status == curRMSTask.status)
                        {
                            await commandBus.Notify(nameof(command.Id), ErrorEnum.状态未改变, command.Id,
                                 cancellationToken: cancellationToken);
                            command.Returnbool = false;
                            return;
                        }
                        const float SpeedTolerance = 0.01f;
                        //判断当前车状态为空闲状态, 速度为0
                        var devinfo = cGetInfo.GetDeviceInfo(command.vehicles);
                        if (devinfo.MotionStatus != 0 || Math.Abs(devinfo.Speed) > SpeedTolerance)
                        {
                            await commandBus.Notify(nameof(command.vehicles), ErrorEnum.设备不空闲, command.vehicles,
                                cancellationToken: cancellationToken);
                            command.Returnbool = false;
                            return;
                        }
                        //判断步骤  
                        //步骤 0 :取消当前车，原来status 不等于4情况 大于1的情况  1.1删除对应的小任务 和  把车号清零
                        //步骤 1:原来步骤小于3,删除当前小任务，步骤号改为1
                        //步骤 2:原来步骤小于3,删除当前小任务，步骤号改为2
                        //步骤 3:原来步骤小于4,删除当前小任务，步骤号改为3,并且车身上要有货
                        //步骤 4:删除当前小任务，步骤号改为4,并且车身上要有货
                        bool ifTrue =false;
                        var re = false;
                        switch (command.status)
                        {
                            case 0:
                                if (curRMSTask.status !=4 && curRMSTask.status >=1)
                                {
                                   re =  await  rMSTaskRepository.UpdateRmstaskStep(command.Id,0,0);
                                }
                                break;
                            case 1:
                            case 2:
                                if (curRMSTask.status <3 && curRMSTask.status != 0)
                                {
                                    re = await rMSTaskRepository.UpdateRmstaskStep(command.Id, command.status, command.vehicles);
                                }
                                break;
                            case 3:
                                if (curRMSTask.status < 4 && curRMSTask.status != 0 && devinfo.SplitByte_0 ==1)
                                {
                                    re = await rMSTaskRepository.UpdateRmstaskStep(command.Id, command.status, command.vehicles);
                                }
                                break;
                            case 4:
                                if (curRMSTask.status >= 3 && curRMSTask.status != 0 && devinfo.SplitByte_0 == 1)
                                {
                                    re = await rMSTaskRepository.UpdateRmstaskStep(command.Id, command.status, command.vehicles);
                                }
                                break;
                        }
                        if (ifTrue&& re)
                        {
                            var deleteRmsTask = await rmsInstructionsRepository.DeleteInstructionTask(command.Id);
                            if (deleteRmsTask >0)
                            {
                                command.Returnbool = true;
                                logger.LogInformation(1,
                                    "手动修改步骤 #{Id}：起点设备【{Device}】，步骤【{Type}】，任务类型【{TaskKind}】，原来步骤【{OrStep}】。",
                                   command.Id,
                                   command.vehicles,
                                   command.status,
                                   command.taskKind ,
                                   curRMSTask.status);
                            }
                        }
                        else
                        {
                            await commandBus.Notify(nameof(command.Id), ErrorEnum.修改错误危险操作会导致撞车, command.Id,
                                 cancellationToken: cancellationToken);
                            command.Returnbool = false;
                            return;
                        }
                       
                    }
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.修改错误危险操作会导致撞车, command.Id,
                                 cancellationToken: cancellationToken);
                    return;
                }
                else
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.当前任务类型不允许修改步骤, command.Id,
                                 cancellationToken: cancellationToken);
                    command.Returnbool = false;
                    return;
                }

            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
                command.Returnbool = false;
            }
        }
    }
}
