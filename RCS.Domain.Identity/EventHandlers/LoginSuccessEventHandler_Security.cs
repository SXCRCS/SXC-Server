using Kean.Domain.Identity.Enums;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using Kean.Infrastructure.Utilities;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 登录成功时，处理安全策略
    /// </summary>
    public sealed class LoginSuccessEventHandler_Security(
        ISecurityRepository securityRepository  // 安全仓库
    ) : EventHandler<LoginSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoginSuccessEvent @event, CancellationToken cancellationToken)
        {
            await securityRepository.UnsignAccount(@event.Account);
            await securityRepository.UnsignAddress(@event.RemoteIp);
            await securityRepository.WriteLog(nameof(SecurityLog.Online), JsonHelper.Serialize(new
            {
                @event.Account,
                @event.RemoteIp,
                @event.UserAgent,
                @event.Session
            }));
        }
    }
}
