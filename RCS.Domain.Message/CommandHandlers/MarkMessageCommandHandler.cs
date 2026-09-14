using Kean.Domain.Message.Commands;
using Kean.Domain.Message.Repositories;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Message.CommandHandlers
{
    /// <summary>
    /// 标记命令处理程序
    /// </summary>
    public sealed class MarkMessageCommandHandler(
        ICommandBus commandBus,                 // 命令总线
        IMessageRepository messageRepository    // 消息仓库
    ) : CommandHandler<MarkMessageCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(MarkMessageCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                List<int> result = new();
                foreach (var item in command.MessageId)
                {
                    await messageRepository.MarkMessage(command.UserId, item, command.Flag);
                    result.Add(item);
                }
                command.MessageId = result;
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
