using Kean.Domain.Device;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Network;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using StackExchange.Redis;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 与西门子 PLC 的通讯连接
    /// </summary>
    public class SiemensPlcVehical1Connection(ILogger<SiemensPlcVehical1Connection> logger, IConfiguration configuration) : Domain.Device.Connections.SiemensPlcVehical1Connection
    {
        // 默认值是32位系统的值2，64位系统的值是3
        //private const int OPC_NAMESPACE_INDEX = 2;
        private const int OPC_NAMESPACE_INDEX = 3;

        private readonly Dictionary<string, OpcUaClient> _opcUaClient = [];
        private readonly Dictionary<string, BlockingCollection<(string Device, byte[] Data)>> _buffer = [];

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Open 方法
         */
        public override Task Open()
        {
            
            // 加载设备 Update KUN
            foreach (var item in Device.Values)
            {
                if (ConnectionVehicalNo!=null && Convert.ToInt32(ConnectionVehicalNo) == item.DeviceId)
                {
                    var server = item.Parameter.Value<string>("server");
                    if (!_opcUaClient.ContainsKey(server))
                    {
                        //string configValue = configuration[$"Connections:OpcUa:{server}"];
                        //_opcUaClient.Add(server, new OpcUaClient(configuration[$"Connections:OpcUa:{server}"]));//();
                        _opcUaClient.TryAdd(server, new OpcUaClient(configuration[$"Connections:OpcUa:{server}"]));
                        _buffer.TryAdd(server, []);
                    }
                }
            }
            // 建立连接
            //回调会在连接成功后启动，但外层 Open() 等不到 里面 Subscribe 全部做完；
            //订阅是成功事件触发后异步推进的。这不影响「第一次怎么进来」——仍是 Connect() 成功 → Invoke → 进你的 lambda。
            var connections = new List<Task>();
            foreach (var key in _opcUaClient.Keys)
            {
                var opcUaClient = _opcUaClient[key];
                //KingKUn 1.0 先注册 当前事件
                opcUaClient.ConnectSuccess += async (_, _) =>
                {
                    logger.LogInformation(DomainParameter.LogEventId, "连接 OPC SERVER {Server} 成功。", key);
                    try
                    {
                        foreach (var item in Device)
                        {
                            if (item.Value.Parameter.Value<string>("server") == key)
                            {
                                var tag = item.Value.Parameter.Value<string>("readTag");
                                if (!string.IsNullOrEmpty(tag))
                                {
                                    logger.LogDebug($"订阅{key}.{tag}");
                                    // 订阅设备状态
                                    await opcUaClient.Subscribe(item.Key, $"ns={OPC_NAMESPACE_INDEX};s={key}.{tag}", e =>
                                    {
                                        if (!_buffer[key].IsAddingCompleted)
                                        {
                                            var data = (e as MonitoredItemNotification)?.Value.WrappedValue.Value as byte[];
                                            DataChannel.Invoke(item.Key, data)
                                                .ContinueWith(_ => _buffer[key].Add(new(item.Key, data)))
                                                .Wait();
                                        }
                                    });
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {

                        logger.LogInformation(DomainParameter.LogEventId, "创建 OPC Subscribe {Server} 异常。", key);
                    }

                };




                //测试
                //opcUaClient.ConnectSuccess += (_, _) =>
                //{
                //    logger.LogInformation(DomainParameter.LogEventId, "连接 OPC SERVER {Server} 成功。", key);
                //    try
                //    {
                //        foreach (var item in Device)
                //        {
                //            if (item.Value.Parameter.Value<string>("server") == key)
                //            {
                //                var tag = item.Value.Parameter.Value<string>("readTag");
                //                if (!string.IsNullOrEmpty(tag))
                //                {

                //                    // 订阅设备状态：将 await 改为 .Wait() 同步等待
                //                    opcUaClient.Subscribe(item.Key, $"ns={OPC_NAMESPACE_INDEX};s={key}.{tag}", e =>
                //                    {
                //                        if (!_buffer[key].IsAddingCompleted)
                //                        {
                //                            var data = (e as MonitoredItemNotification)?.Value.WrappedValue.Value as byte[];
                //                            // 数据通道调用也改为同步等待
                //                            DataChannel.Invoke(item.Key, data)
                //                                .ContinueWith(_ => _buffer[key].Add(new(item.Key, data)))
                //                                .Wait();  // 保持同步等待
                //                        }
                //                    }).Wait();
                //                }
                //            }
                //        }
                //    }
                //    catch (Exception ex)
                //    {

                //        logger.LogInformation(DomainParameter.LogEventId, "创建 OPC Subscribe {Server} 异常。", key);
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
            //foreach (var key in _opcUaClient.Keys.Take(1))//
            //{
            //    Task.Factory.StartNew(async () =>
            //    {
            //        foreach (var item in _buffer[key].GetConsumingEnumerable())
            //        {
            //            await DataHandler.Invoke(item.Device, item.Data)
            //                .ContinueWith(async t =>
            //                {
            //                    if (t.Exception == null)
            //                    {
            //                        if (t.Result != null)
            //                        {
            //                            await Write(item.Device, t.Result);
            //                        }
            //                    }
            //                    else
            //                    {
            //                        t.Exception.Handle(_ => true);
            //                        logger.LogError(new EventId(1), t.Exception.InnerException, "OPC 处理订阅数据出现错误1。");
            //                    }
            //                });
            //        }
            //    }, TaskCreationOptions.LongRunning);
            //}
            //return Task.WhenAll(connections);




            foreach (var key in _opcUaClient.Keys.Take(1))
            {
                Task.Factory.StartNew(async () =>
                {
                    try
                    {
                        //Update  KUn  New 1.0 没数据就睡 有数据立刻醒   傻逼财务草泥马  
                        foreach (var item in _buffer[key].GetConsumingEnumerable())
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
                                                t.Exception.Handle(_ => true);
                                                logger.LogError(new EventId(1), t.Exception.InnerException, "OPC 处理订阅数据出现错误1。");
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            logger.LogError(new EventId(1), ex, "OPC 处理订阅数据出现错误1（ContinueWith内部）。");
                                        }
                                    });
                            }
                            catch (Exception ex)
                            {
                                logger.LogError(new EventId(1), ex, "OPC 处理订阅数据出现错误1（数据处理循环内部）。");
                                // 继续处理下一个 item
                                continue;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(new EventId(1), ex, "OPC 处理订阅数据出现错误4（任务主循环）1。");
                    }
                }, TaskCreationOptions.LongRunning);
            }
            return Task.WhenAll(connections);






















        }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Close 方法
         */
        public override async Task Close()
        {
            foreach (var item in _opcUaClient)
            {
                _buffer[item.Key].CompleteAdding();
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
            var param = Device[device].Parameter;
            var server = param.Value<string>("server");
            var tag = param.Value<string>("readTag");
            return await _opcUaClient[server].ReadNode<byte[]>($"ns={OPC_NAMESPACE_INDEX};s={server}.{tag}");
        }

        /*
         * 实现 Kean.Domain.Device.Connections.IConnection.Write 方法
         */
        public override async Task Write(string device, byte[] data)
        {
            if (data.Length > 0)
            {
                var param = Device[device].Parameter;
                var server = param.Value<string>("server");
                var tag = param.Value<string>("writeTag");
               // var a = $"ns={OPC_NAMESPACE_INDEX};s={server}.{tag}";
                await _opcUaClient[server].WriteNode($"ns={OPC_NAMESPACE_INDEX};s={server}.{tag}", data);//S7 connection_2.DB552.0,b,110
            }
        }
    }
}
