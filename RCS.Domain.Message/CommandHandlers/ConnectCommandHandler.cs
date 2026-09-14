using Kean.Domain.Message.Commands;
using Kean.Domain.Message.Connections;
using Kean.Domain.Message.Repositories;
using Kean.Domain.Shared;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Message.CommandHandlers
{
    /// <summary>
    /// 连线命令处理程序
    /// </summary>
    public sealed class ConnectCommandHandler(
        IMessageRepository messageRepository,   // 消息仓库
        IIdentityService identityService,       // 身份域共享服务
        ISocketConnection socketConnection      // 消息连接
    ) : CommandHandler<ConnectCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ConnectCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var session = await identityService.GetSession(command.Token);
                await messageRepository.RegisterConnection(session, command.Id);
                Output(nameof(command.Connection), socketConnection);
            }
        }
    }
}
