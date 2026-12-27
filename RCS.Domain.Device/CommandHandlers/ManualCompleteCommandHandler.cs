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

                var group = instruction.Task > 0
                    ? (await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task))).ToList()
                    : [instruction];
                var note = "完成人：" + command.Operator;
                async Task Reject(string why) =>
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.指令状态不合法, $"控制单 {instruction.Task} {why}", cancellationToken: cancellationToken);

                // 完成指令组；完成最后一段等于整单完成
                if (command.Id < 0 || instruction.Task <= 0 || group.All(i => i.Index <= instruction.Index))
                {
                    if (command.Id > 0 && InstructionSteps.EndsTooEarly(instruction, group))
                    {
                        await Reject("前面的指令还没做完，请用“完成整单”");
                        return;
                    }
                    foreach (var item in group.Where(i => i.Type == InstructionType.LanewayVirtual && i.State != InstructionState.Completed))
                    {
                        if (!await EndOrderAsync(item))
                        {
                            await Reject($"的四向车任务 {item.Number} 刚刚已经结束，请刷新后再看");
                            return;
                        }
                    }
                    await InstructionSteps.EndGroupAsync(instructionRepository, deviceRepository, group);
                    if (instruction.Task > 0)
                    {
                        await interfaceService.SyncOutput("WMS", "Complete", instruction.Task.ToString(), note, null);
                    }
                    // 日志
                    foreach (var item in command.Id < 0 ? group : [instruction])
                    {
                        log(item);
                    }
                }
                // 完成中间的一段，后面的接着做
                else
                {
                    if (!await InstructionSteps.CompleteAsync(instructionRepository, deviceRepository, instruction, group))
                    {
                        await Reject($"的指令 {instruction.Id} 已经做完了，请刷新后再看");
                        return;
                    }
                    await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                    if (instruction.Type == InstructionType.LanewayVirtual)
                    {
                        if (!await EndOrderAsync(instruction))
                        {
                            await Reject($"的四向车任务 {instruction.Number} 刚刚已经结束，请刷新后再看");
                            return;
                        }
                        // 和车正常放货一样报 12，同时清掉控制单上的待人工原因
                        await interfaceService.SyncOutput("WMS", "VehicleComplete", instruction.Task.ToString(), null, null);
                    }
                    // 日志
                    log(instruction);
                }
                async Task<bool> EndOrderAsync(Instruction item) =>
                    await VehicleOrderManual.EndAsync(rMSTaskRepository, cellCommonRepository, logger, await rMSTaskRepository.GetRmsTaskByTaskNo(item.Number), true, note);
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
