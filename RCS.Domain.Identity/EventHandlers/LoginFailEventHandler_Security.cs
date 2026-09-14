using Kean.Domain.Identity.Enums;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using Kean.Infrastructure.Utilities;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 登录失败时，处理安全策略
    /// </summary>
    public sealed class LoginFailEventHandler_Security(
        ISecurityRepository securityRepository  // 安全仓库
    ) : EventHandler<LoginFailEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoginFailEvent @event, CancellationToken cancellationToken)
        {
            await securityRepository.SignAccount(@event.Account);
            await securityRepository.SignAddress(@event.RemoteIp);
            await securityRepository.WriteLog(nameof(SecurityLog.Online), JsonHelper.Serialize(new
            {
                @event.Account,
                @event.RemoteIp,
                @event.UserAgent
            }));
        }
    }
}
