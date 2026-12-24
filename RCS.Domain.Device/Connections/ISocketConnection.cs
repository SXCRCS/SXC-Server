using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// 表示 WebSocket 连接
    /// </summary>
    public interface ISocketConnection
    {
        /// <summary>
        /// 广播处理程序（异步：由 MonitorHub 推给网页，不同步等待）
        /// </summary>
        Func<JObject, Task> BroadcastHandler { get; set; }

        /// <summary>
        /// 设备状态广播
        /// </summary>
        /// <param name="device">设备</param>
        /// <param name="data">状态数据</param>
        Task Broadcast(string device, JObject data);
    }
}
