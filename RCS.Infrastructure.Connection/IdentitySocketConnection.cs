using Kean.Domain.Identity.Connections;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 会话 WebSocket 连接
    /// </summary>
    public class IdentitySocketConnection : ISocketConnection
    {
        /*
         * 实现 Kean.Domain.Identity.Connections.ISocketConnection.KickoutHandler 属性
         */
        public Action<IEnumerable<string>> KickoutHandler { get; set; }

        /*
         * 实现 Kean.Domain.Identity.Connections.ISocketConnection.Kickout 方法
         */
        public Task Kickout(IEnumerable<string> connectionIds)
        {
            KickoutHandler?.Invoke(connectionIds);
            return Task.CompletedTask;
        }
    }
}
