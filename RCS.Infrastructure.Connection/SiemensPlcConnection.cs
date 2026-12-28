using Kean.Domain.Device;
using Kean.Infrastructure.Network;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 与西门子 PLC 的通讯连接
    /// </summary>
    public class SiemensPlcConnection(ILogger<SiemensPlcConnection> logger, IConfiguration configuration) : Domain.Device.Connections.SiemensPlcConnection, Lifts.IOpcTagIo
    {
        private const int OPC_NAMESPACE_INDEX = 3;

        private readonly Dictionary<string, OpcUaClient> _opcUaClient = [];
        private readonly BlockingCollection<(string Device, byte[] Data)> _buffer = [];
        private readonly Dictionary<string, Queue<byte[]>> _pending = [];  // 收到、还没处理成的上报，按设备排队（只有接收循环在用）
        private readonly Dictionary<string, string> _failures = [];        // 每台设备上一次没处理成的原因

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Open 方法
         */
        public override Task Open()
        {
            // 加载设备
            foreach (var (device, item) in Device)
            {
                var server = item.Value<string>("server");
                if (string.IsNullOrEmpty(server))
                {
                    logger.LogError(DomainParameter.LogEventId, "设备【{Device}】的参数里没有 server，跳过，收不到它的上报；改好后重启后端。", device);
                    continue;
                }
                if (!_opcUaClient.ContainsKey(server))
                {
                    _opcUaClient.Add(server, new OpcUaClient(configuration[$"Connections:OpcUa:{server}"]));
                }
            }
            // 建立连接
            var connections = new List<Task>();
            foreach (var key in _opcUaClient.Keys)
            {
                var opcUaClient = _opcUaClient[key];
                opcUaClient.ConnectSuccess += async (_, _) =>
                {
                    logger.LogInformation(DomainParameter.LogEventId, "连接 OPC SERVER {Server} 成功。", key);
                    foreach (var item in Device)
                    {
                        if (item.Value.Value<string>("server") == key)
                        {
                            var tag = item.Value.Value<string>("readTag");
                            if (!string.IsNullOrEmpty(tag))
                            {
                                // 订阅设备状态。这里的异常没人接会让整个后端退出：一台没订上只记日志，接着订下一台
                                try
                                {
                                    await opcUaClient.Subscribe(item.Key, $"ns={OPC_NAMESPACE_INDEX};s={key}.{tag}", e =>
                                    {
                                        if (!_buffer.IsAddingCompleted)
                                        {
                                            var data = (e as MonitoredItemNotification)?.Value.WrappedValue.Value as byte[];
                                            DataChannel.Invoke(item.Key, data)
                                                .ContinueWith(_ => _buffer.Add(new(item.Key, data)))
                                                .Wait();
                                        }
                                    });
                                }
                                catch (Exception ex)
                                {
                                    logger.LogError(DomainParameter.LogEventId, ex, "设备【{Device}】的点位【{Server}.{Tag}】没订上，收不到它的上报；查明原因后重启后端。", item.Key, key, tag);
                                }
                            }
                        }
                    }
                };



                //opcUaClient.ConnectSuccess += (_, _) =>
                //{
                //    logger.LogInformation(DomainParameter.LogEventId, "连接 OPC SERVER {Server} 成功。", key);
                //    foreach (var item in Device)
                //    {
                //        if (item.Value.Value<string>("server") == key)
                //        {
                //            var tag = item.Value.Value<string>("readTag");
                //            if (!string.IsNullOrEmpty(tag))
                //            {
                //                // 订阅设备状态（同步版本）
                //                var nodeId = $"ns={OPC_NAMESPACE_INDEX};s={key}.{tag}";
                //                opcUaClient.Subscribe(item.Key, nodeId, e =>
                //                {
                //                    if (!_buffer.IsAddingCompleted)
                //                    {
                //                        var data = (e as MonitoredItemNotification)?.Value.WrappedValue.Value as byte[];
                //                        // 同步执行数据处理
                //                        DataChannel.Invoke(item.Key, data).Wait();
                //                        _buffer.Add(new(item.Key, data));
                //                    }
                //                });
                //            }
                //        }
                //    }
                //};














                opcUaClient.ConnectFail += (_, e) =>
                {
                    logger.LogError(DomainParameter.LogEventId, e.Exception, "连接 OPC SERVER {Server} 失败。", key);
                };
                opcUaClient.Disconnected += (_, e) =>
                {
                    logger.LogError(DomainParameter.LogEventId, e.Exception, "OPC SERVER {Server} 意外断开。", key);
                };
                opcUaClient.Reconnected += (_, _) =>
                {
                    logger.LogInformation(DomainParameter.LogEventId, "OPC SERVER {Server} 恢复连接。", key);
                };
                logger.LogInformation(DomainParameter.LogEventId, "连接 OPC SERVER {Server} （{Url}）……", key, configuration[$"Connections:OpcUa:{key}"]);
                connections.Add(opcUaClient.Connect());
            }

            // 接收数据
            Task.Factory.StartNew(async () =>
            {
                foreach (var (device, data) in _buffer.GetConsumingEnumerable())
                {
                    await Receive(device, data);
                }
            }, TaskCreationOptions.LongRunning);
            return Task.WhenAll(connections);
        }

        /// <summary>
        /// 处理一条上报。PLC 只在状态变化时报一次，没处理成的（连不上库、超时、有提示）不能扔：留着，任何一条消息来时先补。
        /// 同一台设备按先后处理，前一条没成，后面的跟着等；别的设备不受影响
        /// </summary>
        private async Task Receive(string device, byte[] data)
        {
            _pending.TryAdd(device, new());
            _pending[device].Enqueue(data);
            foreach (var (id, waiting) in _pending)
            {
                while (waiting.TryPeek(out var first))
                {
                    byte[] reply;
                    try
                    {
                        reply = await DataHandler.Invoke(id, first);
                    }
                    catch (Exception ex)
                    {
                        // 同一条反复补，原因没变就不重复记日志
                        var reason = ex.GetBaseException().Message;
                        if (!_failures.TryGetValue(id, out var last) || last != reason)
                        {
                            _failures[id] = reason;
                            logger.LogError(new EventId(1), ex, "设备【{Device}】的上报没处理成，先留着，下一条消息来时再补。", id);
                        }
                        break;
                    }
                    waiting.Dequeue();
                    if (_failures.Remove(id))
                    {
                        logger.LogInformation(DomainParameter.LogEventId, "设备【{Device}】没处理成的上报已补上。", id);
                    }
                    if (reply != null)
                    {
                        try
                        {
                            await Write(id, reply);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(new EventId(1), ex, "设备【{Device}】写应答失败。", id);
                        }
                    }
                }
            }
        }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Close 方法
         */
        public override async Task Close()
        {
            _buffer.CompleteAdding();
            foreach (var item in _opcUaClient)
            {
                if (item.Value?.Connected == true)
                {
                    await item.Value.UnsubscribeAll();
                    await item.Value.Disconnect();
                }
            }
        }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Read 方法
         */
        public override async Task<byte[]> Read(string device)
        {
            var server = Device[device].Value<string>("server");
            var tag = Device[device].Value<string>("readTag");
            return await _opcUaClient[server].ReadNode<byte[]>($"ns={OPC_NAMESPACE_INDEX};s={server}.{tag}");
        }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Write 方法
         */
        public override async Task Write(string device, byte[] data)
        {
            if (data.Length > 0)
            {
                var server = Device[device].Value<string>("server");
                var tag = Device[device].Value<string>("writeTag");
                await _opcUaClient[server].WriteNode($"ns={OPC_NAMESPACE_INDEX};s={server}.{tag}", data);
            }
        }

        /*
         * shk：实现 Kean.Infrastructure.Connection.Lifts.IOpcTagIo.WriteTagsAsync：一次请求写多个字节标签（提升机按字节地址写，如 DB1.227,b,1）
         */
        public async Task WriteTagsAsync(string server, IReadOnlyList<KeyValuePair<string, byte[]>> tags, System.Threading.CancellationToken ct = default)
        {
            if (!_opcUaClient.TryGetValue(server, out var client))
            {
                throw new InvalidOperationException($"OPC 连接 {server} 不存在（设备字典里没有用它的设备）");
            }
            var nodes = new Dictionary<string, byte[]>(tags.Count);
            foreach (var tag in tags)
            {
                nodes.Add($"ns={OPC_NAMESPACE_INDEX};s={server}.{tag.Key}", tag.Value);
            }
            await client.WriteNodes(nodes).WaitAsync(ct);
        }

        /*
         * shk：实现 Kean.Infrastructure.Connection.Lifts.IOpcTagIo.ReadTagAsync：读一个字节标签
         */
        public async Task<byte[]> ReadTagAsync(string server, string tag, System.Threading.CancellationToken ct = default)
        {
            if (!_opcUaClient.TryGetValue(server, out var client))
            {
                throw new InvalidOperationException($"OPC 连接 {server} 不存在（设备字典里没有用它的设备）");
            }
            return await client.ReadNode<byte[]>($"ns={OPC_NAMESPACE_INDEX};s={server}.{tag}").WaitAsync(ct);
        }
    }
}
