using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using MQTTnet.Server;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// MQTT 客户端
    /// </summary>
    public sealed class MqttClient : IDisposable
    {
        private readonly IMqttClient _session;
        private readonly MqttClientOptions _options;
        private readonly int _reconnectPeriod;
        private readonly Dictionary<string, MessageReceived> _subscription;
        private bool _alive;
        private bool _connecting;
        private bool _reconnecting;
        private bool _connected;

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.MqttClient 类的新实例
        /// </summary>
        /// <param name="ip">服务 IP</param>
        /// <param name="port">服务端口</param>
        /// <param name="options">选项</param>
        /// <param name="reconnectPeriod">重连时间（毫秒）</param>
        public MqttClient(string ip, int port, Action<MqttClientOptionsBuilder> options = null, int reconnectPeriod = 5000)
            : this(new Func<MqttClientOptions>(() =>
            {
                var builder = new MqttClientOptionsBuilder().WithTcpServer(ip, port);
                options?.Invoke(builder);
                return builder.Build();
            }).Invoke(), reconnectPeriod)
        { }

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.MqttClient 类的新实例
        /// </summary>
        /// <param name="options">选项</param>
        /// <param name="reconnectPeriod">重连时间（毫秒）</param>
        public MqttClient(MqttClientOptions options, int reconnectPeriod = 5000)
        {
            _reconnectPeriod = reconnectPeriod;
            _options = options;
            _subscription = [];
            _session = new MqttFactory().CreateMqttClient();
            // 连接时发生
            _session.ConnectedAsync += e => Task.Run(() =>
            {
                _connected = true;
                if (_connecting)
                {
                    _connecting = false;
                    ConnectSuccess?.Invoke(this, new() { Session = _session });
                }
                if (_reconnecting)
                {
                    _reconnecting = false;
                    Reconnected?.Invoke(this, new() { Session = _session });
                }
            });
            // 断开连接时发生
            _session.DisconnectedAsync += e => Task.Run(() =>
            {
                if (_alive)
                {
                    if (_connecting)
                    {
                        _connecting = false;
                        ConnectFail?.Invoke(this, new() { Session = _session, Exception = e.Exception });
                    }
                    else if (_connected)
                    {
                        Disconnected?.Invoke(this, new() { Session = _session, Exception = e.Exception });
                    }
                    _connected = false;
                    if (_reconnectPeriod > 0)
                    {
                        Task.Delay(_reconnectPeriod).ContinueWith(_ =>
                        {
                            _reconnecting = true;
                            _session.ReconnectAsync();
                        });
                    }
                }
                else
                {
                    DisconnectSuccess?.Invoke(this, new() { Session = _session });
                }
            });
            // 收到消息时发生
            _session.ApplicationMessageReceivedAsync += async e =>
            {
                if (_subscription.TryGetValue(e.ApplicationMessage.Topic, out var handle))
                {
                    await handle.Invoke(e.ClientId, e.ApplicationMessage.PayloadSegment.Array);
                }
            };
        }

        /// <summary>
        /// 获取是否连接
        /// </summary>
        public bool Connected => _connected;

        /// <summary>
        /// 接收消息
        /// </summary>
        /// <param name="clientId">客户端 ID</param>
        /// <param name="payload">负载</param>
        public delegate Task MessageReceived(string clientId, byte[] payload);

        /// <summary>
        /// 连接成功时发生
        /// </summary>
        public event EventHandler<MqttEventArgs> ConnectSuccess;

        /// <summary>
        /// 连接失败时发生
        /// </summary>
        public event EventHandler<MqttEventArgs> ConnectFail;

        /// <summary>
        /// 断开成功时发生
        /// </summary>
        public event EventHandler<MqttEventArgs> DisconnectSuccess;

        /// <summary>
        /// 断开失败时发生
        /// </summary>
        public event EventHandler<MqttEventArgs> DisconnectFail;

        /// <summary>
        /// 连接意外断开时发生
        /// </summary>
        public event EventHandler<MqttEventArgs> Disconnected;

        /// <summary>
        /// 重新连接时发生
        /// </summary>
        public event EventHandler<MqttEventArgs> Reconnected;

        /// <summary>
        /// 连接到服务端
        /// </summary>
        public Task Connect()
        {
            _alive = true;
            _connecting = true;
            return _session.ConnectAsync(_options);
        }

        /// <summary>
        /// 断开连接
        /// </summary>
        public Task Disconnect()
        {
            _alive = false;
            return _session.DisconnectAsync().ContinueWith(task =>
            {
                if (task.IsFaulted)
                {
                    DisconnectFail?.Invoke(this, new() { Session = _session, Exception = task.Exception });
                }
            });
        }

        /// <summary>
        /// 发布消息
        /// </summary>
        /// <param name="topic">主题</param>
        /// <param name="payload">负载</param>
        /// <param name="qos">QoS 模式</param>
        /// <param name="retain">服务端是否保留</param>
        public Task<bool> Publish(string topic, byte[] payload, MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtMostOnce, bool retain = true)
        {
            return _session.PublishAsync(new()
            {
                Topic = topic,
                PayloadSegment = payload,
                QualityOfServiceLevel = qos,
                Retain = retain
            }).ContinueWith(task => task.IsCompletedSuccessfully && task.Result.IsSuccess);
        }

        /// <summary>
        /// 订阅消息
        /// </summary>
        /// <param name="topic">主题</param>
        /// <param name="callback">回调方法</param>
        /// <param name="qos">QoS 模式</param>
        public Task Subscribe(string topic, MessageReceived callback, MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtMostOnce)
        {
            _subscription[topic] = callback;
            return _session.SubscribeAsync(topic, qos);
        }

        /// <summary>
        /// 取消订阅
        /// </summary>
        /// <param name="topic">主题</param>
        public Task Unsubscribe(string topic)
        {
            _subscription.Remove(topic);
            return _session.UnsubscribeAsync(topic);
        }

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            _session?.Dispose();
        }
    }
}
