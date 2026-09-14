using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 身份验证成功时，刷新时间戳
    /// </summary>
    public sealed class AuthenticateSuccessEventHandler_Refresh(
        ISessionRepository sessionRepository    // 会话仓库
    ) : EventHandler<AuthenticateSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AuthenticateSuccessEvent @event, CancellationToken cancellationToken)
        {
            await sessionRepository.UpdateSession(@event.Session);
        }
    }
}
