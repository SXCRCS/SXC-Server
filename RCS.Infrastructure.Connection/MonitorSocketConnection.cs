using Kean.Domain.Device.Connections;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 设备监控 WebSocket 连接
    /// </summary>
    public class MonitorSocketConnection : ISocketConnection
    {
        private const int BROADCAST_INTERVAL = 500; // 广播间隔

        private static readonly object _lock = new(); // 业务锁
        private static readonly Queue<KeyValuePair<string, JObject>> _buffer = new(); // 缓冲区
        private static DateTime _timestamp = DateTime.Now; // 时间戳
        private static CancellationTokenSource _cancellationTokenSource = null; // 任务令牌

        /*
         * 实现 Kean.Domain.Device.Connections.ISocketConnection.BroadcastHandler 属性
         */
        public Action<JObject> BroadcastHandler { get; set; }

        /*
         * 实现 Kean.Domain.Device.Connections.ISocketConnection.Broadcast 方法
         */
        public Task Broadcast(string device, JObject data)
        {
            if (BroadcastHandler != null)
            {
                Task delay = null;
                var timestamp = _timestamp;
                lock (_lock)
                {
                    _buffer.Enqueue(new(device, data));
                    _cancellationTokenSource?.Cancel();
                    var timespan = timestamp.Subtract(DateTime.Now);
                    if (timespan.TotalMilliseconds > 0)
                    {
                        _cancellationTokenSource = new();
                        delay = Task.Delay(timespan, _cancellationTokenSource.Token);
                    }
                }
                Task.Run(async () =>
                {
                    if (delay == null || await delay.ContinueWith(t => t.IsCompletedSuccessfully))
                    {
                        lock (_lock)
                        {
                            if (timestamp == _timestamp && _buffer.Count > 0)
                            {
                                var data = new JObject();
                                while (_buffer.TryDequeue(out var item))
                                {
                                    if (data.TryGetValue(item.Key, out var value))
                                    {
                                        (value as JObject).Merge(item.Value);
                                    }
                                    else
                                    {
                                        data.Add(item.Key, item.Value);
                                    }
                                }
                                BroadcastHandler.Invoke(data);
                                _timestamp = DateTime.Now.AddMilliseconds(BROADCAST_INTERVAL);
                            }
                        }
                    }
                });
            }
            return Task.CompletedTask;
        }
    }
}
