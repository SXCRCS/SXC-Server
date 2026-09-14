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
    /// 登录命令处理程序
    /// </summary>
    public sealed class LoginCommandHandler(
        IMapper mapper,                         // 模型映射
        ICommandBus commandBus,                 // 命令总线
        ISecurityRepository securityRepository, // 安全仓库
        ISessionRepository sessionRepository,   // 会话仓库
        IUserRepository userRepository          // 用户仓库
    ) : CommandHandler<LoginCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoginCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 身份认证
                var identity = await userRepository.GetIdentity(command.Account, new Password(command.Password));
                if (identity == null)
                {
                    // 认证失败
                    await commandBus.Trigger(mapper.Map<LoginFailEvent>(command), cancellationToken);
                }
                else
                {
                    if (await securityRepository.AccountIsFrozen(command.Account))
                    {
                        // 账号被冻结
                        Output(nameof(command.Token), string.Empty);
                    }
                    else
                    {
                        // 登录成功，创建会话
                        string token = new Token();
                        Output(nameof(command.Token), token);
                        var session = new Session(token);
                        await sessionRepository.CreateSession(session, identity.Value);
                        var @event = mapper.Map<LoginSuccessEvent>(command);
                        @event.Session = session;
                        await commandBus.Trigger(@event, cancellationToken);
                    }
                }
            }
        }
    }
}
