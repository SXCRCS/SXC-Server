using AutoMapper;
using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Models;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 注销命令处理程序
    /// </summary>
    public sealed class LogoutCommandHandler(
        IMapper mapper,                         // 模型映射
        ICommandBus commandBus,                 // 命令总线
        ISessionRepository sessionRepository    // 会话仓库
    ) : CommandHandler<LogoutCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LogoutCommand command, CancellationToken cancellationToken)
        {
            if (command.Token != null)
            {
                var session = new Session(command.Token);
                await sessionRepository.RemoveSession(session);
                var @event = mapper.Map<LogoutSuccessEvent>(command);
                @event.Session = session;
                await commandBus.Trigger(@event, cancellationToken);
            }
        }
    }
}
