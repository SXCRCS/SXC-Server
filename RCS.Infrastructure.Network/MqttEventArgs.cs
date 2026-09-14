using MQTTnet.Client;
using System;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// 为 MQTT 操作事件提供数据
    /// </summary>
    public class MqttEventArgs : EventArgs
    {
        /// <summary>
        /// 获取或设置会话
        /// </summary>
        public IMqttClient Session { get; set; }

        /// <summary>
        /// 获取或设置异常
        /// </summary>
        public Exception Exception { get; set; }
    }
}
