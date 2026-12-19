using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动优先命令处理程序
    /// </summary>
    public sealed class ManualPrioritizeCommandHandler(
        ICommandBus commandBus,                         // 命令总线
        IInstructionRepository instructionRepository,   // 指令仓库
        IRMSTaskRepository rmsTaskRepository            // 四向车任务仓库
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
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
