using Kean.Domain.Message.Commands;
using Kean.Domain.Message.Repositories;
using Kean.Domain.Shared;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Message.CommandHandlers
{
    /// <summary>
    /// 断线命令处理程序
    /// </summary>
    public sealed class DisconnectCommandHandler(
        IMessageRepository messageRepository,   // 消息仓库
        IIdentityService identityService        // 身份域共享服务
    ) : CommandHandler<DisconnectCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(DisconnectCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var session = await identityService.GetSession(command.Token);
                await messageRepository.UnregisterConnection(session, command.Id);
                await messageRepository.UnregisterConnection(session, command.Id);
            }
        }
    }
}
