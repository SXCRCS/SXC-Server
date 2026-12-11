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
        public Func<IEnumerable<string>, Task> NotifyHandler { get; set; }

        /*
         * 实现 Kean.Domain.Message.Connections.ISocketConnection.Notify 方法
         */
        public Task Notify(IEnumerable<string> connectionIds)
        {
            // 处理程序在首个客户端连入 MessageHub 时绑定；此前没有任何连接 ID 可推，返回即可
            return NotifyHandler?.Invoke(connectionIds) ?? Task.CompletedTask;
        }
    }
}
