using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动优先命令处理程序：指令、四向车单、控制单一次提交，不会只改一边
    /// </summary>
    public sealed class ManualPrioritizeCommandHandler(
        ICommandBus commandBus,                         // 命令总线
        IInstructionRepository instructionRepository,   // 指令仓库
        IRMSTaskRepository rmsTaskRepository,           // 四向车任务仓库
        IInterfaceService interfaceService              // 接口域共享服务
    ) : CommandHandler<ManualPrioritizeCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualPrioritizeCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                await instructionRepository.PrioritizeInstructions(command.Task, command.Priority);
                // 已交给四向车、还没派出的任务一起改，内核按新优先级排队
                foreach (var item in await instructionRepository.GetInstructions((nameof(Instruction.Task), command.Task)))
                {
                    await rmsTaskRepository.UpdateAsyncTaskLevel(new RMSTasks { Task_no = item.Number, task_level = command.Priority });
                }
                if (Convert.ToInt32(await interfaceService.SyncOutput("WCS", "changePriorityWmsTask", command.WmsTask, null, command.Priority.ToString())) == 0)
                {
                    await commandBus.Notify(nameof(command.Task), ErrorEnum.指令状态不合法, $"控制单 {command.Task} 的优先级没有改到",
                        cancellationToken: cancellationToken);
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
