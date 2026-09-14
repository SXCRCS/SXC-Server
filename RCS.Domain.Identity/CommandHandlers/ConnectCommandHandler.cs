using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Connections;
using Kean.Domain.Identity.Models;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 连线命令处理程序
    /// </summary>
    public sealed class ConnectCommandHandler(
        ISessionRepository sessionRepository,   // 会话仓库
        ISocketConnection socketConnection      // 会话连接
    ) : CommandHandler<ConnectCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ConnectCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                await sessionRepository.RegisterConnection(new Session(command.Token), command.Id);
                Output(nameof(command.Connection), socketConnection);
            }
        }
    }
}
