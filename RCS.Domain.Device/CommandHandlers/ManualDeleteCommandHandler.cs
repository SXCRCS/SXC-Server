using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Asn1.Crmf;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动删除命令处理程序
    /// </summary>
    public sealed class ManualDeleteCommandHandler(
        ILogger<ManualDeleteCommandHandler> logger,     // 日志
        ICommandBus commandBus,                         // 命令总线
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,   // 指令仓库
        IInterfaceService interfaceService,              // 接口域共享服务
        IRMSTaskRepository rMSTaskRepository,
        ICellCommonRepository cellCommonRepository
    ) : CommandHandler<ManualDeleteCommand>
    {
        /// <summary>
        /// 处理程序
        /// 删除和完成 都做清除锁了
        /// </summary>
        public override async Task Handle(ManualDeleteCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 获取指令信息
                var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Id), Math.Abs(command.Id)));
                if (instruction == null)
                {
                    //安迈接口的
                    if (command.Id<-1)
                    {
                        var IOControlMessage = await interfaceService.SyncOutput("WMS", "DeleteIO", null, null, Math.Abs(command.Id)) as JObject;
                        return;
                    }
                    else
                    {
                        await commandBus.Notify(nameof(command.Id), ErrorEnum.指令不存在, command.Id,
                         cancellationToken: cancellationToken);
                        return;
                    }
                }
                // 删除指令组
                if (command.Id < 0)
                {
                    if (instruction.Task > 0)
                    {
                        var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task));



                        foreach ( var item in group.Where(a => a.Type == InstructionType.LanewayVirtual))
                        {
                            var task = await rMSTaskRepository.GetRmsTaskByTaskNo(item.Number);
                            if (task != null && task.Rms_Id != 0)
                            {
                                //修改更新900  删除  在清除锁
                                var re = await rMSTaskRepository.updateRmsStatusBayHand(item.Number, 900);
                                if (re)
                                {
                                    await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                                    logger.LogInformation(1, "报删除时候手动清除车锁定***" + task.Rms_Id.ToString() + "完成任务***" + task.Task_no);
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

                                //增加提升机负载清除
                                var elevator = item switch
                                {
                                    { OriginalDevice: "12002" or "12005" or "12010" or "12013", DestinationDevice: "12024" } => "15001",
                                    { OriginalDevice: "12002" or "12005" or "12010" or "12013", DestinationDevice: "12029" } => "15002",
                                    { OriginalDevice: "12114" or "22101" or "32101" } => "15101",
                                    { OriginalDevice: "12113" or "22101" or "32201" } => "15201",
                                    _ => null
                                };

                                if (elevator != null)
                                {
                                    if (!(await instructionRepository.GetInstructions((nameof(Instruction.Task), item.Task)))
                                        .Any(i => i.Id == item.Id && i.Route == item.Route && i.State != InstructionState.Completed))
                                    {
                                        foreach (var item1 in await deviceRepository.GetRoutes(elevator))
                                        {
                                            await deviceRepository.LoadRoute(item1.Id, -1);
                                        }
                                    }
                                }




                            }
                        }
                        await interfaceService.SyncOutput("WMS", "Cancel", instruction.Task.ToString(), null, null);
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
                // 删除单条指令
                else
                {
                    await instructionRepository.DeleteInstruction(instruction.Id);
                    await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                    if (instruction.Task > 0)
                    {
                        var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task));



                        var task = await rMSTaskRepository.GetRmsTaskByTaskNo(instruction.Number);
                        if (task != null && task.Rms_Id != 0)
                        {
                            //修改更新900  删除  在清除锁
                            var re = await rMSTaskRepository.updateRmsStatusBayHand(instruction.Number, 900);
                            if (re)
                            {
                                await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                                logger.LogInformation(1, "报删除时候手动清除车锁定***" + task.Rms_Id.ToString() + "删除任务***" + task.Task_no);
                            }
                        }




                        if (group.Any(i => i.Index > instruction.Index))
                        {
                            // 激活后续指令
                            var next = group.FirstOrDefault(i => i.Index == instruction.Index + 1 && i.State == InstructionState.Created);
                            if (next != null)
                            {
                                await instructionRepository.UpdateState(next.Id, InstructionState.Ready);
                            }
                        }
                        else
                        {
                            // 删除任务
                            await instructionRepository.DeleteInstruction([.. group.Select(i => i.Id)]);
                            await interfaceService.SyncOutput("WMS", "Cancel", instruction.Task.ToString(), null, null);
                        }
                        // 降低路径负载
                        if (instruction.Route > 0 && !group.Any(i => i.Id != instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))
                        {
                            await deviceRepository.LoadRoute(instruction.Route, -1);



                            //增加提升机负载清除
                            var elevator = instruction switch
                            {
                                { OriginalDevice: "12002" or "12005" or "12010" or "12013", DestinationDevice: "12024" } => "15001",
                                { OriginalDevice: "12002" or "12005" or "12010" or "12013", DestinationDevice: "12029" } => "15002",
                                { OriginalDevice: "12114" or "22101" or "32101" } => "15101",
                                { OriginalDevice: "12113" or "22101" or "32201" } => "15201",
                                _ => null
                            };

                            if (elevator != null)
                            {
                                if (!(await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task)))
                                    .Any(i => i.Id == instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))
                                {
                                    foreach (var item1 in await deviceRepository.GetRoutes(elevator))
                                    {
                                        await deviceRepository.LoadRoute(item1.Id, -1);
                                    }
                                }
                            }



                        }
                    }
                    // 日志
                    log(instruction);
                }
                void log(Instruction i) => logger.LogInformation(DomainParameter.LogEventId,
                    "手动删除指令 #{Id}：设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Original}】，终点坐标【{Destination}】，条码【{Barcode}】。",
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
    }
}
