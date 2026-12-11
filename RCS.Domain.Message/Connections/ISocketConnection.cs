using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Message.Connections
{
    /// <summary>
    /// 表示 WebSocket 连接
    /// </summary>
    public interface ISocketConnection
    {
        /// <summary>
        /// 通知处理程序（异步：由 MessageHub 推 SignalR "notify"，不再同步 Wait 阻塞线程池）
        /// </summary>
        Func<IEnumerable<string>, Task> NotifyHandler { get; set; }

        /// <summary>
        /// 消息通知
        /// </summary>
        /// <param name="connectionIds">连接 ID</param>
        Task Notify(IEnumerable<string> connectionIds);
    }
}
