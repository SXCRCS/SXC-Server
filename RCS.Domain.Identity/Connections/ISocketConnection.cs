using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.Connections
{
    /// <summary>
    /// 表示 WebSocket 连接
    /// </summary>
    public interface ISocketConnection
    {
        /// <summary>
        /// 账号踢出处理程序
        /// </summary>
        Action<IEnumerable<string>> KickoutHandler { get; set; }

        /// <summary>
        /// 账号踢出
        /// </summary>
        /// <param name="connectionIds">连接 ID</param>
        Task Kickout(IEnumerable<string> connectionIds);
    }
}
