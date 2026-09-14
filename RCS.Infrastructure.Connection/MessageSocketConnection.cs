using Kean.Domain.Message.Connections;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 消息 WebSocket 连接
    /// </summary>
    public class MessageSocketConnection : ISocketConnection
    {
        /*
         * 实现 Kean.Domain.Message.Connections.ISocketConnection.NotifyHandler 属性
         */
        public Action<IEnumerable<string>> NotifyHandler { get; set; }

        /*
         * 实现 Kean.Domain.Message.Connections.ISocketConnection.Notify 方法
         */
        public Task Notify(IEnumerable<string> connectionIds)
        {
            NotifyHandler?.Invoke(connectionIds);
            return Task.CompletedTask;
        }
    }
}
