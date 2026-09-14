using Opc.Ua.Client;
using System;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// 为 OPC UA 操作事件提供数据
    /// </summary>
    public class OpcUaEventArgs : EventArgs
    {
        /// <summary>
        /// 获取或设置会话
        /// </summary>
        public ISession Session { get; set; }

        /// <summary>
        /// 获取或设置异常
        /// </summary>
        public Exception Exception { get; set; }
    }
}
