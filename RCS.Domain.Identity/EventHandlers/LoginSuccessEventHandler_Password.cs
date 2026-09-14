using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 登录成功时，缓存密码策略信息
    /// </summary>
    public sealed class LoginSuccessEventHandler_Password(
        IUserRepository userRepository,         // 用户仓库
        ISessionRepository sessionRepository    // 会话仓库
    ) : EventHandler<LoginSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoginSuccessEvent @event, CancellationToken cancellationToken)
        {
            var identity = await sessionRepository.GetIdentity(@event.Session);
            if (identity.HasValue)
            {
                await userRepository.PasswordInitial(identity.Value);
                await userRepository.PasswordExpired(identity.Value);
            }
        }
    }
}
