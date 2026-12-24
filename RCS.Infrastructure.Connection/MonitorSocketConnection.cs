using Kean.Domain.Device.Connections;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 设备监控 WebSocket 连接。
    /// 车的报文处理会调 Broadcast，所以这里只登记状态就返回，不等网页收完：网页收得慢只推迟推送，不影响车的通信
    /// </summary>
    public class MonitorSocketConnection : ISocketConnection
    {
        private const int BROADCAST_INTERVAL = 500; // 广播间隔

        private readonly object _lock = new(); // 只护住下面两项，锁里不发送、不等待
        private readonly Dictionary<string, JObject> _pending = []; // 还没推送的状态，每台设备只留合并后的最新一份
        private bool _sending; // 已有一个推送循环在跑

        /*
         * 实现 Kean.Domain.Device.Connections.ISocketConnection.BroadcastHandler 属性
         */
        public Func<JObject, Task> BroadcastHandler { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.ISocketConnection.Broadcast 方法
         */
        public Task Broadcast(string device, JObject data)
        {
            if (BroadcastHandler != null)
            {
                lock (_lock)
                {
                    if (_pending.TryGetValue(device, out var value))
                    {
                        value.Merge(data, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                    }
                    else
                    {
                        _pending[device] = (JObject)data.DeepClone(); // 调用方还要接着用 data，合并不能改到它
                    }
                    if (!_sending)
                    {
                        _sending = true;
                        _ = Task.Run(SendAsync);
                    }
                }
            }
            return Task.CompletedTask;
        }

        /*
         * 推送循环：一次只发一批，发完隔 BROADCAST_INTERVAL 再发期间攒下的，没有了就退出
         */
        private async Task SendAsync()
        {
            while (true)
            {
                var data = new JObject();
                lock (_lock)
                {
                    if (_pending.Count == 0)
                    {
                        _sending = false;
                        return;
                    }
                    foreach (var (device, value) in _pending)
                    {
                        data.Add(device, value);
                    }
                    _pending.Clear();
                }
                try
                {
                    await BroadcastHandler(data);
                }
                catch (Exception)
                {
                    // 网页断开之类，丢这一批；下一次状态上报会再推
                }
                await Task.Delay(BROADCAST_INTERVAL);
            }
        }
    }
}
