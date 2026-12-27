using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动完成命令处理程序
    /// </summary>
    public sealed class ManualCompleteCommandHandler(
        ILogger<ManualCompleteCommandHandler> logger,   // 日志
        ICommandBus commandBus,                         // 命令总线
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,   // 指令仓库
        IInterfaceService interfaceService,              // 接口域共享服务
        IRMSTaskRepository rMSTaskRepository,
        ICellCommonRepository cellCommonRepository,
        IKernelManualPort kernelManual          // 旧人工入口转调内核（E-4）
    ) : CommandHandler<ManualCompleteCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualCompleteCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 获取指令信息
                var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Id), Math.Abs(command.Id)));

                if (instruction == null)
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.指令不存在, command.Id,
                        cancellationToken: cancellationToken);
                    return;
                }

                Output(nameof(command.Control), instruction.Task);
                Output(nameof(command.Barcode), instruction.Barcode);

                // shk：换层指令组（2026-12-18 换层重构）：完成指令组 / 对"车出提升机"完成 = 结束换层（转内核，不写 6），其余单条拒绝
                if (Lifts.LiftChangeRows.Is(instruction))
                {
                    await LiftChangeManual.EndAsync(instruction, command.Id < 0, true, kernelManual, instructionRepository, commandBus, logger, nameof(command.Id), cancellationToken);
                    return;
                }

                // E-4：涉及内核管理的车时，人工完成直接拒绝（用户 2026-12-09 确认）
                if (await TouchesKernelVehicleAsync(instruction, command.Id < 0))
                {
                    await KernelManualRoute.Reject(commandBus, nameof(command.Id), command.Id, cancellationToken);
                    return;
                }

                        
                // 完成指令组
                if (command.Id < 0)
                {
                    //一组的
                    if (instruction.Task > 0)
                    {
                        var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task));
                        foreach (var item in group.Where(a => a.Type == InstructionType.LanewayVirtual))
                        {

                            var task =  await  rMSTaskRepository.GetRmsTaskByTaskNo(item.Number);
                            if (task != null)
                            {
                                // 有车的标 999 再清车锁；没车的（排队中、已解绑）标 901 人工完成，由内核作废作业并归档删行，否则指令没了车还会去做
                                var re = await rMSTaskRepository.updateRmsStatusBayHand(item.Number, task.Rms_Id != 0 ? 999 : 901, $"完成人：{command.Operator}");
                                if (re && task.Rms_Id != 0)
                                {
                                   await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                                    logger.LogInformation(1,"报完成时候手动清除车锁定***"+ task.Rms_Id.ToString()+"完成任务***"+task.Task_no);
                                }
                            }
                        }
                        await instructionRepository.DeleteInstruction([.. group.Select(i => i.Id)]);
                        foreach (var item in group.GroupBy(i => i.OriginalDevice))
                        {
                            await deviceRepository.UnlockDevice(item.Key, [.. item.Select(i => i.Id)]);
                        }
                        // 降低路径负载
                        foreach (var item in group.DistinctBy(i => i.Route))
                        {
                            if (item.Route > 0)
                            {
                                await deviceRepository.LoadRoute(item.Route, -1);



                            }
                        }

                        //一组的四向车的完成  只需要修改状态

                        




                        await interfaceService.SyncOutput("WMS", "Complete", instruction.Task.ToString(), null, null);
                        // 日志
                        foreach (var item in group)
                        {
                            log(item);
                        }
                    }
                    else
                    {
                        await instructionRepository.DeleteInstruction(instruction.Id);
                        await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                        // 日志
                        log(instruction);
                    }
                }
                // 完成单条指令
                else
                {
                    await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                    if (instruction.Task > 0)
                    {
                        var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task));


                        if (instruction.Type ==InstructionType.LanewayVirtual)
                        {
                            var task = await rMSTaskRepository.GetRmsTaskByTaskNo(instruction.Number);
                            if (task != null)
                            {
                                // 有车的标 999 再清车锁；没车的（排队中、已解绑）标 901 人工完成，由内核作废作业并归档删行，否则指令没了车还会去做
                                var re = await rMSTaskRepository.updateRmsStatusBayHand(instruction.Number, task.Rms_Id != 0 ? 999 : 901, $"完成人：{command.Operator}");
                                if (re && task.Rms_Id != 0)
                                {
                                    await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                                    logger.LogInformation(1, "报完成时候手动清除车锁定***" + task.Rms_Id.ToString() + "完成任务***" + task.Task_no);
                                }
                            }
                        }

                        if (group.Any(i => i.Index > instruction.Index))
                        {
                            // 标记当前指令并激活后续指令
                            await instructionRepository.UpdateState(instruction.Id, InstructionState.Completed);
                            var next = group.Where(i => i.Index > instruction.Index).MinBy(i => i.Index);   // 中间的段可能已取消，序号不一定连续
                            if (next is { State: InstructionState.Created })
                            {
                                await instructionRepository.UpdateState(next.Id, InstructionState.Ready);
                            }
                            // 和车正常放货一样报 12，同时清掉控制单上的待人工原因
                            if (instruction.Type == InstructionType.LanewayVirtual)
                            {
                                await interfaceService.SyncOutput("WMS", "VehicleComplete", instruction.Task.ToString(), null, null);
                            }
                        }
                        else
                        {
                            // 完成任务
                            await instructionRepository.DeleteInstruction([.. group.Select(i => i.Id)]);
                            await interfaceService.SyncOutput("WMS", "Complete", instruction.Task.ToString(), null, null);
                        }
                        // 降低路径负载
                        if (instruction.Route > 0 && !group.Any(i => i.Id != instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))
                        {
                            await deviceRepository.LoadRoute(instruction.Route, -1);

                        }
                    }
                    else
                    {
                        // 未关联任务的独立指令，直接删除
                        await instructionRepository.DeleteInstruction(instruction.Id);
                    }
                    // 日志
                    log(instruction);
                }
                void log(Instruction i) => logger.LogInformation(DomainParameter.LogEventId,
                    "手动完成指令 #{Id}：设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Original}】，终点坐标【{Destination}】，条码【{Barcode}】。",
                    i.Id,
                    i.OriginalDevice,
                    (int)i.Type % 10,
                    i.DestinationDevice,
                    i.OriginalCoordinate,
                    i.DestinationCoordinate,
                    i.Barcode);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }

        /// <summary>E-4：该指令（或整组）的四向车任务是否已由内核派给车。内核停着也算：车可能驮着货，启动后会接着做</summary>
        private async Task<bool> TouchesKernelVehicleAsync(Instruction instruction, bool wholeGroup)
        {
            var items = wholeGroup && instruction.Task > 0
                ? await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task))
                : new[] { instruction };
            foreach (var item in items.Where(i => i.Type == InstructionType.LanewayVirtual))
            {
                var task = await rMSTaskRepository.GetRmsTaskByTaskNo(item.Number);
                if (task != null && task.Rms_Id != 0 && (!string.IsNullOrEmpty(task.job_id) || kernelManual.Manages(task.Rms_Id))) return true;
            }
            return false;
        }
    }
}
