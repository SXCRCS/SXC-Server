using Kean.Domain.Identity.Connections;
using Kean.Domain.Identity.Enums;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using Kean.Infrastructure.Utilities;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.EventHandlers
{
    /// <summary>
    /// 登录成功时，账号踢出的实现
    /// </summary>
    public sealed class LoginSuccessEventHandler_Kickout(
        ISessionRepository sessionRepository,   // 会话仓库
        ISecurityRepository securityRepository, // 安全仓库
        ISocketConnection socketConnection      // 会话连接
    ) : EventHandler<LoginSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoginSuccessEvent @event, CancellationToken cancellationToken)
        {
            var conflicts = await sessionRepository.GetConflicts(@event.Session);
            if (conflicts?.Any() == true)
            {
                var connections = new List<string>();
                foreach (var item in conflicts)
                {
                    var connection = await sessionRepository.GetConnection(item);
                    if (connection != null)
                    {
                        connections.Add(connection);
                    }
                    await sessionRepository.RemoveSession(item);
                    await securityRepository.WriteLog(nameof(SecurityLog.Offline), JsonHelper.Serialize(new
                    {
                        Session = item,
                        Reason = nameof(OfflineReason.Kickout)
                    }));
                }
                await socketConnection.Kickout(connections);
            }
        }
    }
}
