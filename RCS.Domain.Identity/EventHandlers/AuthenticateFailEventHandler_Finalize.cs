using Kean.Domain.Identity.Enums;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using Kean.Infrastructure.Utilities;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 身份验证失败时，清理缓存
    /// </summary>
    public sealed class AuthenticateFailEventHandler_Finalize(
        ISessionRepository sessionRepository,   // 会话仓库
        ISecurityRepository securityRepository  // 安全仓库
    ) : EventHandler<AuthenticateFailEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AuthenticateFailEvent @event, CancellationToken cancellationToken)
        {
            if ((await sessionRepository.GetIdentity(@event.Session)).HasValue)
            {
                await sessionRepository.RemoveSession(@event.Session);
                await securityRepository.WriteLog(nameof(SecurityLog.Offline), JsonHelper.Serialize(new
                {
                    @event.Session,
                    Reason = nameof(OfflineReason.Timeout)
                }));
            }
        }
    }
}
