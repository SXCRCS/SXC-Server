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

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Open 方法
         */
        public override Task Open()
        {
            // 加载设备
            foreach (var item in Device.Values)
            {
                var server = item.Value<string>("server");
                //var a = configuration[$"Connections:OpcUa:{server}"];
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
                                // 订阅设备状态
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

            //Task.Factory.StartNew(async () =>
            //{
            //    foreach (var item in _buffer.GetConsumingEnumerable())
            //    {
            //        try
            //        {
            //            // 等待数据处理完成
            //            var result = await DataHandler.Invoke(item.Device, item.Data);

            //            // 如果有结果，执行写入操作
            //            if (result != null)
            //            {
            //                await Write(item.Device, result);
            //            }
            //        }
            //        catch (Exception ex)
            //        {
            //            logger.LogError(new EventId(1), ex, "OPC 处理订阅数据出现错误0。");
            //        }
            //    }
            //}, TaskCreationOptions.LongRunning);

            //return Task.WhenAll(connections);

            // 接收数据
            //Task.Factory.StartNew(async () =>
            //{
            //    foreach (var item in _buffer.GetConsumingEnumerable())
            //    {
            //        await DataHandler.Invoke(item.Device, item.Data)
            //            .ContinueWith(async t =>
            //            {
            //                if (t.Exception == null)
            //                {
            //                    if (t.Result != null)
            //                    {
            //                        await Write(item.Device, t.Result);
            //                    }
            //                }
            //                else
            //                {
            //                    logger.LogError(new EventId(1), t.Exception.InnerException, "OPC 处理订阅数据出现错误0。");
            //                }
            //            });
            //    }
            //}, TaskCreationOptions.LongRunning);
            //return Task.WhenAll(connections);


            Task.Factory.StartNew(async () =>
            {
                foreach (var item in _buffer.GetConsumingEnumerable())
                {
                    try
                    {
                        await DataHandler.Invoke(item.Device, item.Data)
                            .ContinueWith(async t =>
                            {
                                try
                                {
                                    if (t.Exception == null)
                                    {
                                        if (t.Result != null)
                                        {
                                            await Write(item.Device, t.Result);
                                        }
                                    }
                                    else
                                    {
                                        logger.LogError(new EventId(1), t.Exception.InnerException, "OPC 处理订阅数据出现错误0。");
                                    }
                                }
                                catch (Exception innerEx)
                                {
                                    logger.LogError(new EventId(1), innerEx, "ContinueWith 内部错误，继续执行0。");
                                }
                            });
                    }
                    catch (Exception outerEx)
                    {
                        logger.LogError(new EventId(1), outerEx, "处理数据项时出现错误，继续执行下一个数据项0。");
                    }
                }
            }, TaskCreationOptions.LongRunning);
            return Task.WhenAll(connections);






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
