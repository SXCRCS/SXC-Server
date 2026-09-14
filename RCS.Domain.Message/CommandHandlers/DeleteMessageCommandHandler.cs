using Kean.Domain.Message.Commands;
using Kean.Domain.Message.Repositories;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Message.CommandHandlers
{
    /// <summary>
    /// 删除命令处理程序
    /// </summary>
    public sealed class DeleteMessageCommandHandler(
        ICommandBus commandBus,                 // 命令总线
        IMessageRepository messageRepository    // 消息仓库
    ) : CommandHandler<DeleteMessageCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(DeleteMessageCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                List<int> result = new();
                foreach (var item in command.MessageId)
                {
                    await messageRepository.DeleteMessage(command.UserId, item);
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
