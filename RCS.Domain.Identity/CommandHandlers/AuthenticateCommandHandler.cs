using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Models;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 身份验证命令处理程序
    /// </summary>
    public sealed class AuthenticateCommandHandler(
        ICommandBus commandBus,                 // 命令总线
        ISessionRepository sessionRepository    // 会话仓库
    ) : CommandHandler<AuthenticateCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AuthenticateCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 根据令牌计算会话索引
                var session = new Session(command.Token);
                // 从缓存中读取会话
                var identity = await sessionRepository.GetIdentity(session);
                if (identity.HasValue)
                {
                    if (await sessionRepository.IsTimeout(session))
                    {
                        // 超时
                        await commandBus.Trigger(new AuthenticateFailEvent { Session = session }, cancellationToken);
                    }
                    else
                    {
                        // 成功
                        Output(nameof(command.Identity), identity.Value);
                        await commandBus.Trigger(new AuthenticateSuccessEvent { Session = session }, cancellationToken);
                    }
                }
                else
                {
                    // 会话不存在
                    await commandBus.Trigger(new AuthenticateFailEvent { Session = session }, cancellationToken);
                }
            }
        }
    }
}
