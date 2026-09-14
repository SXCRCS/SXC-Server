using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Models;
using Kean.Domain.Identity.Repositories;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 导航命令处理程序
    /// </summary>
    public sealed class NavigateCommandHandler(
        ICommandBus commandBus,                 // 命令总线
        ISessionRepository sessionRepository,   // 会话仓库
        IUserRepository userRepository          // 用户仓库
    ) : CommandHandler<NavigateCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(NavigateCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 根据令牌计算会话索引
                var session = new Session(command.Token);
                // 密码初始化策略
                if (!await sessionRepository.IsPasswordInitial(session))
                {
                    await commandBus.Notify(nameof(command.Token), ErrorEnum.用户密码初始化策略致导航异常中止, command.Token, nameof(ErrorCode.Precondition), cancellationToken);
                    return;
                }
                // 密码过期策略
                if (await sessionRepository.IsPasswordExpired(session))
                {
                    await commandBus.Notify(nameof(command.Token), ErrorEnum.用户密码过期策略致导航异常中止, command.Token, nameof(ErrorCode.Expired), cancellationToken);
                    return;
                }
                // 权限验证
                var url = command.Url.Split('?', 2)[0];
                if (command.Ignore.Contains(url))
                {
                    Output(nameof(command.Permission), Array.Empty<string>());
                    return;
                }
                var permission = await sessionRepository.HasPermission(session, url);
                if (permission != null)
                {
                    Output(nameof(command.Permission), permission);
                    return;
                }
                // 一次验证失败后，尝试重新同步持久化信息并再进行一次验证
                var identity = await sessionRepository.GetIdentity(session);
                if (identity.HasValue)
                {
                    var permissions = await userRepository.MenuPermission(identity.Value);
                    if (permissions.ContainsKey(url))
                    {
                        Output(nameof(command.Permission), permissions[url]);
                        return;
                    }
                }
                await commandBus.Notify(nameof(command.Url), ErrorEnum.没有URL的访问权限, command.Url, nameof(ErrorCode.Forbidden), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult, cancellationToken);
            }
        }
    }
}
