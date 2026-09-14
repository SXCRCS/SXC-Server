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
        /// 通知处理程序
        /// </summary>
        Action<IEnumerable<string>> NotifyHandler { get; set; }

        /// <summary>
        /// 消息通知
        /// </summary>
        /// <param name="connectionIds">连接 ID</param>
        Task Notify(IEnumerable<string> connectionIds);
    }
}
