using AutoMapper;
using Kean.Domain.Message.Commands;
using Kean.Domain.Message.Events;
using Kean.Domain.Message.Repositories;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Message.CommandHandlers
{
    /// <summary>
    /// 发送命令处理程序
    /// </summary>
    public sealed class SendMessageCommandHandler(
        IMapper mapper,                         // 模型映射
        ICommandBus commandBus,                 // 命令总线
        IMessageRepository messageRepository    // 消息仓库
    ) : CommandHandler<SendMessageCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SendMessageCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var now = DateTime.Now;
                foreach (var target in command.Targets)
                {
                    if (!await messageRepository.SendMessage(command.Subject, command.Content, command.Source, target, now))
                    {
                        await commandBus.Notify(nameof(command.Targets), ErrorEnum.无法发送消息, target,
                            cancellationToken: cancellationToken);
                        return;
                    }
                }
                await commandBus.Trigger(mapper.Map<SendMessageSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
