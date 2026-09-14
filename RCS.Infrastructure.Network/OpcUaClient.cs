using Opc.Ua;
using Opc.Ua.Client;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// OPC UA 客户端
    /// </summary>
    public sealed class OpcUaClient
    {
        private const string APPLICATION_NAME = "Kean.Infrastructure.Network.OpcUaClient";
        private const string APPLICATION_URI = "urn:kean";
        private const string PRODUCT_URI = "OpcUaClient";

        private readonly string _serverUrl;
        private readonly bool _useSecurity;
        private readonly int _reconnectPeriod;
        private readonly ApplicationConfiguration _configuration;
        private readonly IDictionary<string, Subscription> _subscriptions;
        private ISession _session;
        private SessionReconnectHandler _sessionReconnectHandler;
        private bool _connected;

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.OpcUaClient 类的新实例
        /// OPC UA .NET Standard Stack（OPC Foundation 官方库） 
        /// </summary>
        /// <param name="serverUrl">服务地址 OPC‑UA 服务端地址，例 opc.tcp://127.0.0.1:4840</param>
        /// <param name="useSecurity">是否使用安全性 是否启用安全模式（加密 / 签名），默认关闭</param>
        /// <param name="reconnectPeriod">重连时间（毫秒） ：重连间隔 (ms)，5000ms=5 秒</param>
        public OpcUaClient(string serverUrl, bool useSecurity = false, int reconnectPeriod = 5000)
        {
            _serverUrl = serverUrl;
            _useSecurity = useSecurity;
            _reconnectPeriod = reconnectPeriod;
            _subscriptions = new Dictionary<string, Subscription>();
            var certificateValidator = new CertificateValidator();
            //OPC‑UA 握手时，服务端证书到达会触发这个回调；
            //e.Accept = true：接受证书，继续连接；false：拒绝，断开连接  其它所有证书错误直接抛异常中断连接（证书过期、签名算法非法、密钥长度不足）
            certificateValidator.CertificateValidation += (sender, e) => e.Accept = ServiceResult.IsGood(e.Error) || e.Error.StatusCode.Code == StatusCodes.BadCertificateUntrusted ? true :
                throw new Exception($"证书验证失败 {e.Error.Code}: {e.Error.AdditionalInfo}");
            certificateValidator.Update(new SecurityConfiguration
            {
                AutoAcceptUntrustedCertificates = true, //自动接受不受信任证书
                RejectSHA1SignedCertificates = false,//允许 SHA1 签名证书（新版本库默认拒绝，这里放开兼容老设备） 报证书错误 BadCertificateUntrusted、BadCertificateSignatureInvalid
                MinimumCertificateKeySize = 1024,  //最小密钥1024  证书最小密钥长度
            });
            _configuration = new ApplicationConfiguration
            {
                ApplicationName = APPLICATION_NAME,
                ApplicationType = ApplicationType.Client,
                CertificateValidator = certificateValidator,
                ApplicationUri = APPLICATION_URI,
                ProductUri = PRODUCT_URI,
                ServerConfiguration = new ServerConfiguration
                {
                    MaxSubscriptionCount = 100000, //服务端最多支持多少个订阅
                    MaxMessageQueueSize = 1000000, //服务端内部事件通知队列大小
                    MaxNotificationQueueSize = 1000000,
                    MaxPublishRequestCount = 10000000,
                },
                SecurityConfiguration = new SecurityConfiguration
                {
                    AutoAcceptUntrustedCertificates = true, //自动接受不受信任的对方证书。 即使不在信任列表，也自动 “临时接纳”，可以建立连接
                    RejectSHA1SignedCertificates = false, //允许 SHA1 签名证书，兼容老旧 PLC / 网关。
                    MinimumCertificateKeySize = 1024,//如果服务器证书 RSA 密钥＜1024bit，直接拒绝，错误码 BadCertificateInadequateKeySize
                    SuppressNonceValidationErrors = true, //屏蔽 nonce 校验失败的错误，放过这个问题，兼容有 bug 的设备
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.X509Store, //使用 Windows 系统 X509 证书存储（Windows 证书管理器）
                        StorePath = "CurrentUser\\Kean", //当前登录 Windows 用户的证书存储区，不是本机机器存储   SDK 启动时会尝试自动生成自签名客户端证书，并且创建这个 Kean 存储；如果账号没有权限创建存储，直接报错
                        SubjectName = APPLICATION_NAME, //生成证书时，证书主题名称，一般填客户端应用名
                    },
                    TrustedIssuerCertificates = new CertificateTrustList
                    {
                        StoreType = CertificateStoreType.X509Store,
                        StorePath = "CurrentUser\\Root" // 用的操作系统的内存
                    },
                    TrustedPeerCertificates = new CertificateTrustList
                    {
                        StoreType = CertificateStoreType.X509Store,
                        StorePath = "CurrentUser\\Root"
                    }
                },
                TransportQuotas = new TransportQuotas
                {
                    OperationTimeout = 6000000,
                    MaxStringLength = int.MaxValue,
                    MaxByteStringLength = int.MaxValue,
                    MaxArrayLength = 65535,
                    MaxMessageSize = 419430400,
                    MaxBufferSize = 65535,
                    ChannelLifetime = -1,
                    SecurityTokenLifetime = -1
                },
                ClientConfiguration = new ClientConfiguration
                {
                    DefaultSessionTimeout = -1,
                    MinSubscriptionLifetime = -1,
                },
                DisableHiResClock = true
            };
            _configuration.Validate(ApplicationType.Client);
        }

        /// <summary>
        /// 获取或设置用户身份信息
        /// </summary>
        public IUserIdentity UserIdentity { get; set; }

        /// <summary>
        /// 获取是否连接
        /// </summary>
        public bool Connected => _connected;

        /// <summary>
        /// 连接成功时发生
        /// </summary>
        public event EventHandler<OpcUaEventArgs> ConnectSuccess;

        /// <summary>
        /// 连接失败时发生
        /// </summary>
        public event EventHandler<OpcUaEventArgs> ConnectFail;

        /// <summary>
        /// 断开成功时发生
        /// </summary>
        public event EventHandler<OpcUaEventArgs> DisconnectSuccess;

        /// <summary>
        /// 断开失败时发生
        /// </summary>
        public event EventHandler<OpcUaEventArgs> DisconnectFail;

        /// <summary>
        /// 连接意外断开时发生
        /// </summary>
        public event EventHandler<OpcUaEventArgs> Disconnected;

        /// <summary>
        /// 重新连接时发生
        /// </summary>
        public event EventHandler<OpcUaEventArgs> Reconnected;

        /// <summary>
        /// 连接到服务端
        /// </summary>
        public async Task Connect()
        {
            if (_sessionReconnectHandler != null)
            {
                _sessionReconnectHandler.Dispose();
                _sessionReconnectHandler = null;
            }
            if (_session != null)
            {
                _session.Close();
                _session = null;
            }
            try
            {
                _session = await Session.Create(
                    configuration: _configuration,
                    endpoint: new ConfiguredEndpoint(null, CoreClientUtils.SelectEndpoint(_serverUrl, _useSecurity), EndpointConfiguration.Create(_configuration)),
                    updateBeforeConnect: false,
                    checkDomain: false,
                    sessionName: APPLICATION_NAME,
                    sessionTimeout: 60000,
                    identity: UserIdentity,
                    preferredLocales: Array.Empty<string>());
            }
            catch (Exception ex)
            {
                ConnectFail?.Invoke(this, new() { Exception = ex });
                if (_reconnectPeriod > 0)
                {
                   _=Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                  //await  Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                }
                return;
            }
            _session.KeepAlive += (sender, e) =>
            {
                if (ReferenceEquals(sender, _session))
                {
                    if (ServiceResult.IsBad(e.Status))
                    {
                        Disconnected?.Invoke(this, new() { Session = _session, Exception = new Exception(e.Status.ToString()) });
                        if (_reconnectPeriod > 0 && _sessionReconnectHandler == null)
                        {
                            _sessionReconnectHandler = new SessionReconnectHandler();
                            _sessionReconnectHandler.BeginReconnect(_session, _reconnectPeriod, (sender, e) =>
                            {
                                if (ReferenceEquals(sender, _sessionReconnectHandler))
                                {
                                    _session = _sessionReconnectHandler.Session;
                                    _sessionReconnectHandler.Dispose();
                                    _sessionReconnectHandler = null;
                                    Reconnected?.Invoke(this, new() { Session = _session });
                                }
                            });
                        }
                    }
                }
            };
            _connected = true;
            ConnectSuccess?.Invoke(this, new() { Session = _session });
        }

        /// <summary>
        /// 断开连接
        /// </summary>
        public Task Disconnect()
        {
            return Task.Run(() =>
            {
                try
                {
                    if (_sessionReconnectHandler != null)
                    {
                        _sessionReconnectHandler.Dispose();
                        _sessionReconnectHandler = null;
                    }
                    if (_session != null)
                    {
                        _session.Close(10000);
                        _session = null;
                    }
                }
                catch (Exception ex)
                {
                    DisconnectFail?.Invoke(this, new() { Exception = ex });
                    return;
                }
                _connected = false;
                DisconnectSuccess?.Invoke(this, new());
            });
        }

        /// <summary>
        /// 读取节点数据
        /// </summary>
        /// <typeparam name="T">数据类型</typeparam>
        /// <param name="key">节点</param>
        /// <returns>数据结果</returns>
        public Task<T> ReadNode<T>(string key)
        {
            try
            {
                return _session.ReadAsync(
                    requestHeader: null,
                    maxAge: 0,
                    timestampsToReturn: TimestampsToReturn.Neither,
                    nodesToRead: new ReadValueIdCollection
                    {
                        new ReadValueId
                        {
                            NodeId = new NodeId(key),
                            AttributeId = Attributes.Value
                        }
                    },
                    ct: default).ContinueWith(task =>
                    {
                        var response = task.Result;
                        if (!StatusCode.IsGood(response.ResponseHeader.ServiceResult))
                        {
                            throw new Exception(response.ResponseHeader.ServiceResult.ToString());
                        }
                        else if (!StatusCode.IsGood(response.Results[0].StatusCode))
                        {
                            throw new Exception(response.Results[0].StatusCode.ToString());
                        }
                        else
                        {
                            return (T)response.Results[0].Value;
                        }
                    });
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// 读取节点数据
        /// </summary>
        /// <typeparam name="T">数据类型</typeparam>
        /// <param name="key">节点</param>
        /// <returns>数据结果</returns>
        public Task<IEnumerable<T>> ReadNodes<T>(params string[] keys)
        {
            try
            {
                return _session.ReadAsync(
                    requestHeader: null,
                    maxAge: 0,
                    timestampsToReturn: TimestampsToReturn.Neither,
                    nodesToRead: new ReadValueIdCollection(keys.Select(key => new ReadValueId
                    {
                        NodeId = new NodeId(key),
                        AttributeId = Attributes.Value
                    })),
                    ct: default).ContinueWith(task =>
                    {
                        var response = task.Result;
                        if (!StatusCode.IsGood(response.ResponseHeader.ServiceResult))
                        {
                            throw new Exception(response.ResponseHeader.ServiceResult.ToString());
                        }
                        else if (response.Results.Any(result => !StatusCode.IsGood(result.StatusCode)))
                        {
                            throw new Exception(response.Results.First(result => !StatusCode.IsGood(result.StatusCode)).StatusCode.ToString());
                        }
                        else
                        {
                            return response.Results.Select(result => (T)result.Value);
                        }
                    });
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// 写入节点数据
        /// </summary>
        /// <typeparam name="T">数据类型</typeparam>
        /// <param name="key">节点</param>
        /// <param name="value">数据</param>
        /// <returns>是否成功</returns>
        public Task WriteNode<T>(string key, T value)
        {
            var writeValue = new WriteValue
            {
                NodeId = new NodeId(key),
                AttributeId = Attributes.Value,
            };
            writeValue.Value.Value = value;
            writeValue.Value.StatusCode = StatusCodes.Good;
            writeValue.Value.ServerTimestamp = DateTime.MinValue;
            writeValue.Value.SourceTimestamp = DateTime.MinValue;
            var writeValues = new WriteValueCollection { writeValue };
            try
            {
                return _session.WriteAsync(
                    requestHeader: null,
                    nodesToWrite: writeValues,
                    ct: default).ContinueWith(task =>
                    {
                        try
                        {
                            ClientBase.ValidateResponse(task.Result.Results, writeValues);
                            ClientBase.ValidateDiagnosticInfos(task.Result.DiagnosticInfos, writeValues);
                            if (!StatusCode.IsGood(task.Result.Results[0]))
                            {
                                throw new Exception(task.Result.Results[0].ToString());
                            }
                        }
                        catch (Exception)
                        {
                            throw;
                        }
                    });
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// 写入节点数据
        /// </summary>
        /// <typeparam name="T">数据类型</typeparam>
        /// <param name="data">数据</param>
        /// <returns>是否成功</returns>
        public Task WriteNodes<T>(IDictionary<string, T> data)
        {
            var writeValues = new WriteValueCollection(data.Select(item =>
            {
                var writeValue = new WriteValue
                {
                    NodeId = new NodeId(item.Key),
                    AttributeId = Attributes.Value,
                };
                writeValue.Value.Value = item.Value;
                writeValue.Value.StatusCode = StatusCodes.Good;
                writeValue.Value.ServerTimestamp = DateTime.MinValue;
                writeValue.Value.SourceTimestamp = DateTime.MinValue;
                return writeValue;
            }));
            try
            {
                return _session.WriteAsync(
                    requestHeader: null,
                    nodesToWrite: writeValues,
                    ct: default).ContinueWith(task =>
                    {
                        try
                        {
                            ClientBase.ValidateResponse(task.Result.Results, writeValues);
                            ClientBase.ValidateDiagnosticInfos(task.Result.DiagnosticInfos, writeValues);
                            var badStatus = task.Result.Results.FirstOrDefault(result => !StatusCode.IsGood(result));
                            if (badStatus != default)
                            {
                                throw new Exception(badStatus.ToString());
                            }
                        }
                        catch (Exception)
                        {
                            throw;
                        }
                    });
            }
            catch (Exception)
            {
                throw;
            }
        }

        /// <summary>
        /// 订阅节点
        /// </summary>
        /// <param name="unique">关键字</param>
        /// <param name="key">节点</param>
        /// <param name="callback">回调</param>
        public Task Subscribe(string unique, string key, Action<IEncodeable> callback)
        {
            return Subscribe(unique, new string[] { key }, callback);
        }

        /// <summary>
        /// 订阅节点
        /// </summary>
        /// <param name="unique">关键字</param>
        /// <param name="keys">节点</param>
        /// <param name="callback">回调</param>
        public Task Subscribe(string unique, string[] keys, Action<IEncodeable> callback)
        {
            var subscription = new Subscription(_session.DefaultSubscription)
            {
                PublishingEnabled = true,
                PublishingInterval = 0,
                KeepAliveCount = uint.MaxValue,
                LifetimeCount = uint.MaxValue,
                MaxNotificationsPerPublish = uint.MaxValue,
                Priority = 100,
                DisplayName = unique
            };
            foreach (var key in keys)
            {
                var item = new MonitoredItem
                {
                    StartNodeId = new NodeId(key),
                    AttributeId = Attributes.Value,
                    DisplayName = key,
                    SamplingInterval = 100,
                };
                item.Notification += (sender, e) => callback?.Invoke(e.NotificationValue);
                subscription.AddItem(item);
            }
            return Task.Run(() =>
            {
                try
                {
                    _session.AddSubscription(subscription);
                    subscription.Create();
                    lock (_subscriptions)
                    {
                        if (_subscriptions.TryGetValue(unique, out var item))
                        {
                            _session.RemoveSubscription(item);
                            item.Delete(true);
                            item.Dispose();
                        }
                        _session.AddSubscription(subscription);
                       // _subscriptions.Add(unique, subscription);
                       //Kiven
                        _subscriptions.TryAdd(unique, subscription);
                    }
                }
                catch (Exception ex )
                {
                    var a = subscription;
                    throw;
                }
            });
        }

        /// <summary>
        /// 取消订阅
        /// </summary>
        /// <param name="unique">关键字</param>
        public Task Unsubscribe(string unique)
        {
            return Task.Run(() =>
            {
                try
                {
                    lock (_subscriptions)
                    {
                        if (_subscriptions.TryGetValue(unique, out var item))
                        {
                            _session.RemoveSubscription(item);
                            item.Delete(true);
                            item.Dispose();
                            _subscriptions.Remove(unique);
                        }
                    }
                }
                catch (Exception)
                {
                    throw;
                }
            });
        }

        /// <summary>
        /// 取消全部订阅
        /// </summary>
        public Task UnsubscribeAll()
        {
            return Task.Run(() =>
            {
                try
                {
                    lock (_subscriptions)
                    {
                        foreach (var item in _subscriptions)
                        {
                            _session.RemoveSubscription(item.Value);
                            item.Value.Delete(true);
                            item.Value.Dispose();
                        }
                        _subscriptions.Clear();
                    }
                }
                catch (Exception)
                {
                    throw;
                }
            });
        }
    }
}
