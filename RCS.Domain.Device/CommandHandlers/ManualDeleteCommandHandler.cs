using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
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
        ICellCommonRepository cellCommonRepository,
        IKernelManualPort kernelManual          // shk：删除换层指令组转内核结束换层
    ) : CommandHandler<ManualDeleteCommand>
    {
        /// <summary>
        /// 处理程序
        /// Id 小于 0 取消整单；大于 0 取消本段，后面还有四向车段（入库）或本段是最后一段时按整单取消
        /// </summary>
        public override async Task Handle(ManualDeleteCommand command, CancellationToken cancellationToken)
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
                Output(nameof(command.Whole), command.Id < 0);
                // shk：换层指令组（2026-12-18 换层重构）：删除指令组 = 结束换层（转内核，不写 6），单条删除拒绝
                if (Lifts.LiftChangeRows.Is(instruction))
                {
                    await LiftChangeManual.EndAsync(instruction, command.Id < 0, false, kernelManual, instructionRepository, commandBus, logger, nameof(command.Id), cancellationToken);
                    return;
                }

                var group = instruction.Task > 0
                    ? (await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task))).ToList()
                    : [instruction];
                var vehicles = group.Where(i => i.Type == InstructionType.LanewayVirtual && i.State != InstructionState.Completed).ToList();
                var previousDone = group.All(i => i.Index >= instruction.Index || i.State == InstructionState.Completed);

                // 取消本段：本段或后面还有没做完的四向车段，货到不了接驳口，整单一起取消
                var whole = command.Id < 0 || vehicles.Any(i => i.Index >= instruction.Index);
                if (!whole && group.All(i => i.Index <= instruction.Index))
                {
                    // 最后一段：前面都做完了才等于整单结束
                    if (!previousDone)
                    {
                        await commandBus.Notify(nameof(command.Id), ErrorEnum.指令取消被拒, $"控制单 {instruction.Task} 前面的指令还没做完，请用“取消整单”",
                            cancellationToken: cancellationToken);
                        return;
                    }
                    whole = true;
                }
                Output(nameof(command.Whole), whole);

                if (whole)
                {
                    var tasks = new List<RMSTasks>();
                    foreach (var item in vehicles)
                    {
                        if (await rMSTaskRepository.GetRmsTaskByTaskNo(item.Number) is { } task) tasks.Add(task);
                    }
                    // 已由内核派给车：货可能在车上，要在四向车页面取消，由内核收完车再结束整单。内核停着也一样：启动后会接着做
                    if (tasks.FirstOrDefault(t => t.Rms_Id != 0 && (!string.IsNullOrEmpty(t.job_id) || kernelManual.Manages(t.Rms_Id))) is { } busy)
                    {
                        await commandBus.Notify(nameof(command.Id), ErrorEnum.指令取消被拒, $"控制单 {instruction.Task} 已派给四向车 {busy.Rms_Id}，请{(kernelManual.IsActive ? "" : "先启动调度内核，再")}到四向车页面取消作业",
                            cancellationToken: cancellationToken);
                        return;
                    }
                    foreach (var task in tasks)
                    {
                        // 标 900 由内核作废作业（还没派车的也要标，否则指令删了车还会去做），再清车锁
                        var re = await rMSTaskRepository.updateRmsStatusBayHand(task.Task_no, 900);
                        if (re && task.Rms_Id != 0)
                        {
                            await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                            logger.LogInformation(1, "报删除时候手动清除车锁定***" + task.Rms_Id.ToString() + "完成任务***" + task.Task_no);
                        }
                    }
                    await instructionRepository.DeleteInstruction([.. group.Select(i => i.Id)]);
                    foreach (var item in group.GroupBy(i => i.OriginalDevice))
                    {
                        await deviceRepository.UnlockDevice(item.Key, [.. item.Select(i => i.Id)]);
                    }
                    if (instruction.Task > 0)
                    {
                        // 降低路径负载（指令都已完成的路径，完成时已经减过）
                        foreach (var route in group.Where(i => i.Route > 0 && i.State != InstructionState.Completed).Select(i => i.Route).Distinct())
                        {
                            await deviceRepository.LoadRoute(route, -1);
                        }
                        await interfaceService.SyncOutput("WMS", "Cancel", instruction.Task.ToString(), command.Operator, null);
                    }
                    foreach (var item in group)
                    {
                        log(item);
                    }
                }
                // 只取消本段，后面的输送段继续
                else
                {
                    await instructionRepository.DeleteInstruction(instruction.Id);
                    await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                    // 前面都做完了才激活下一段；没做完的，等前一段完成时激活
                    if (previousDone && group.Where(i => i.Index > instruction.Index).MinBy(i => i.Index) is { State: InstructionState.Created } next)
                    {
                        await instructionRepository.UpdateState(next.Id, InstructionState.Ready);
                    }
                    // 降低路径负载
                    if (instruction.Route > 0 && instruction.State != InstructionState.Completed
                        && !group.Any(i => i.Id != instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))
                    {
                        await deviceRepository.LoadRoute(instruction.Route, -1);
                    }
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
