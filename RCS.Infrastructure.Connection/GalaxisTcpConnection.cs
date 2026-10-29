using Kean.Domain.Device;
using Kean.Infrastructure.Network;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 与穿梭板（GALAXIS，自定义 TCP）的通讯连接
    /// </summary>
    /// <remarks>
    /// RCS 是服务端，一个端口接入全部车。每台车按帧偏移 6 的设备号识别，并各自串行处理心跳，
    /// 业务处理器返回 25 字节帧时按原连接写回，作为心跳应答。
    /// </remarks>
    public class GalaxisTcpConnection(
        ILogger<GalaxisTcpConnection> logger,           // 日志
        IConfiguration configuration                    // 配置
    ) : Domain.Device.Connections.GalaxisTcpConnection
    {
        private const int BufferCapacity = 100;

        private readonly object _lifecycle = new();
        private readonly Dictionary<string, BlockingCollection<byte[]>> _buffers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DeviceConnectionState> _connections = new(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _deviceByVehicleNo = new();
        private readonly ConcurrentDictionary<Socket, string> _deviceBySocket = new();
        private CancellationTokenSource _consumersCts;
        private TcpServer _server;

        /*
         * 实现 Kean.Domain.Device.Connections.GalaxisTcpConnection.Open 方法
         */
        public override Task Open()
        {
            lock (_lifecycle)
            {
                if (_server != null)
                {
                    return Task.CompletedTask;
                }

                var server = CreateServer();
                if (server == null)
                {
                    return Task.CompletedTask;
                }

                BuildDeviceState();
                server.Framing = FrameFormat.Galaxis;
                server.OpenSuccess += (_, _) => logger.LogInformation(DomainParameter.LogEventId, "穿梭板 TCP 服务已启动。");
                server.OpenFail += (_, e) => logger.LogError(DomainParameter.LogEventId, e.Exception, "穿梭板 TCP 服务启动失败。");
                server.ClientConnected += (_, e) =>
                {
                    logger.LogInformation(DomainParameter.LogEventId, "穿梭板接入：{Endpoint}。", SafeEndpoint(e.Socket));
                    server.Receive(e.Socket).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            logger.LogError(DomainParameter.LogEventId, t.Exception.InnerException, "穿梭板连接接收失败。");
                        }
                    });
                };
                server.DataReceived += (_, e) => Enqueue(e.Socket, e.Data);
                server.FrameRejected += (_, e) =>
                {
                    logger.LogWarning(DomainParameter.LogEventId,
                        "丢弃穿梭板报文【{Data}】：{Reason}。",
                        string.Join(',', e.Data.Select(i => $"0x{i:X2}")),
                        e.Reason);
                };
                server.ClientDisconnected += (_, e) => HandleDisconnect(e.Socket);

                _server = server;
                _consumersCts = new CancellationTokenSource();
                foreach (var deviceId in _buffers.Keys)
                {
                    Task.Factory.StartNew(
                        () => Consume(deviceId, _consumersCts.Token),
                        _consumersCts.Token,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default);
                }

                return OpenServer(server);
            }
        }

        /*
         * 实现 Kean.Domain.Device.Connections.GalaxisTcpConnection.Close 方法
         */
        public override async Task Close()
        {
            TcpServer server;
            lock (_lifecycle)
            {
                server = _server;
                _server = null;
            }
            if (server == null)
            {
                return;
            }

            foreach (var buffer in _buffers.Values)
            {
                buffer.CompleteAdding();
            }
            _consumersCts?.Cancel();

            try
            {
                await server.Close();
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "关闭穿梭板 TCP 服务失败。");
            }

            foreach (var pair in _connections)
            {
                var socket = pair.Value.Detach();
                if (socket != null)
                {
                    _deviceBySocket.TryRemove(socket, out _);
                    await NotifyOffline(pair.Key);
                }
            }
            server.Dispose();
        }

        /*
         * 实现 Kean.Domain.Device.Connections.GalaxisTcpConnection.Read 方法
         */
        public override Task<byte[]> Read(string device)
        {
            if (_connections.TryGetValue(device, out var state))
            {
                var frame = state.LastFrame;
                if (frame != null)
                {
                    return Task.FromResult((byte[])frame.Clone());
                }
            }
            throw new InvalidOperationException($"穿梭板【{device}】尚未收到数据。");
        }

        /*
         * 实现 Kean.Domain.Device.Connections.GalaxisTcpConnection.Write 方法
         */
        public override async Task Write(string device, byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return;
            }
            var error = FrameFormat.Galaxis.Check(data);
            if (error != null)
            {
                throw new ArgumentException($"发送给穿梭板【{device}】的帧不合格：{error}。", nameof(data));
            }
            if (!_connections.TryGetValue(device, out var state))
            {
                throw new InvalidOperationException($"穿梭板【{device}】未配置。");
            }

            await state.SendGate.WaitAsync();
            try
            {
                var socket = state.Socket;
                var server = _server;
                if (socket == null || !socket.Connected || server == null)
                {
                    throw new InvalidOperationException($"穿梭板【{device}】未连接。");
                }
                await server.Send(socket, data);
            }
            finally
            {
                state.SendGate.Release();
            }
        }

        /*
         * 创建服务端，配置无效时只记错误，不阻止应用启动
         */
        private TcpServer CreateServer()
        {
            var endpoint = configuration["Connections:Tcp:Server:Galaxis"];
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                logger.LogError(DomainParameter.LogEventId, "未配置 Connections:Tcp:Server:Galaxis。");
                return null;
            }

            int colon = endpoint.LastIndexOf(':');
            bool hasHost = colon >= 0 && !endpoint[..colon].Contains(':');
            string host = hasHost ? endpoint[..colon].Trim() : null;
            string portText = hasHost ? endpoint[(colon + 1)..].Trim() : endpoint.Trim();
            if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
            {
                logger.LogError(DomainParameter.LogEventId, "穿梭板监听配置无效：{Endpoint}。", endpoint);
                return null;
            }

            return string.IsNullOrEmpty(host) || host is "*" or "0.0.0.0"
                ? new TcpServer(port)
                : new TcpServer(host, port);
        }

        /*
         * 建立车上设备号到 RCS 设备 ID 的映射，并创建每台车的缓冲区和连接状态
         */
        private void BuildDeviceState()
        {
            _buffers.Clear();
            _connections.Clear();
            _deviceByVehicleNo.Clear();

            foreach (var pair in Device)
            {
                int vehicleNo = ResolveVehicleNo(pair.Value);
                if (vehicleNo is < 1 or > 255)
                {
                    logger.LogWarning(DomainParameter.LogEventId, "穿梭板【{Device}】的车载设备号 {VehicleNo} 不在 1-255，忽略。", pair.Key, vehicleNo);
                }
                else if (_deviceByVehicleNo.TryAdd(vehicleNo, pair.Key))
                {
                    _buffers[pair.Key] = new BlockingCollection<byte[]>(BufferCapacity);
                    _connections[pair.Key] = new DeviceConnectionState();
                }
                else
                {
                    logger.LogWarning(DomainParameter.LogEventId, "穿梭板【{Device}】的车载设备号 {VehicleNo} 与已有设备重复。", pair.Key, vehicleNo);
                }
            }
        }

        /*
         * 车载设备号优先取参数 tcpNo，没有则取 RCS 设备编码
         */
        private static int ResolveVehicleNo(Domain.Device.Models.WCSDEVICE device)
        {
            var tcpNo = device.Parameter?.Value<int?>("tcpNo");
            return tcpNo.GetValueOrDefault(device.DeviceNo);
        }

        /*
         * 打开服务端，端口绑定失败只记日志
         */
        private async Task OpenServer(TcpServer server)
        {
            try
            {
                await server.Open();
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "穿梭板 TCP 服务打开失败。");
                lock (_lifecycle)
                {
                    if (ReferenceEquals(_server, server))
                    {
                        _server = null;
                    }
                }
                foreach (var buffer in _buffers.Values)
                {
                    buffer.CompleteAdding();
                }
                _consumersCts?.Cancel();
                server.Dispose();
            }
        }

        /*
         * 识别设备并投递到该设备自己的处理队列
         */
        private void Enqueue(Socket socket, byte[] frame)
        {
            if (frame == null || frame.Length < 7)
            {
                logger.LogWarning(DomainParameter.LogEventId, "收到过短的穿梭板报文，丢弃。");
                return;
            }

            int vehicleNo = frame[6];
            if (!_deviceByVehicleNo.TryGetValue(vehicleNo, out var deviceId) ||
                !_connections.TryGetValue(deviceId, out var state) ||
                !_buffers.TryGetValue(deviceId, out var buffer))
            {
                logger.LogWarning(DomainParameter.LogEventId, "收到未知穿梭板【{VehicleNo}】的报文，丢弃。", vehicleNo);
                return;
            }

            var previous = state.Attach(socket, frame);
            _deviceBySocket[socket] = deviceId;
            if (previous != null && !ReferenceEquals(previous, socket))
            {
                // 同一台车换了新连接：旧连接已不可用，主动关闭并清理，避免残留并抢占应答通道。
                _deviceBySocket.TryRemove(previous, out _);
                logger.LogInformation(DomainParameter.LogEventId, "穿梭板【{Device}】重新接入，关闭旧连接：{Endpoint}。", deviceId, SafeEndpoint(previous));
                try
                {
                    previous.Close();
                }
                catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
                {
                }
            }
            if (!TryEnqueue(buffer, frame))
            {
                logger.LogWarning(DomainParameter.LogEventId, "穿梭板【{Device}】处理队列已满或已关闭，丢弃一帧。", deviceId);
            }
        }

        /*
         * 连接断开时只对当前连接通知离线，避免旧连接误伤已经重连的同车
         */
        private void HandleDisconnect(Socket socket)
        {
            if (!_deviceBySocket.TryRemove(socket, out var deviceId) ||
                !_connections.TryGetValue(deviceId, out var state) ||
                !_buffers.TryGetValue(deviceId, out var buffer) ||
                !state.DisconnectIfCurrent(socket))
            {
                return;
            }

            logger.LogInformation(DomainParameter.LogEventId, "穿梭板【{Device}】断开：{Endpoint}。", deviceId, SafeEndpoint(socket));
            if (!TryEnqueue(buffer, null))
            {
                // 队列已满或已关闭：离线状态不能丢，绕过队列直接通知监控。
                _ = NotifyOffline(deviceId);
            }
        }

        /*
         * 投递到处理队列，队列已满或已停止接收时返回 false，不抛异常
         */
        private static bool TryEnqueue(BlockingCollection<byte[]> buffer, byte[] item)
        {
            try
            {
                return buffer.TryAdd(item);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        /*
         * 每台车一个消费线程，保证监控推送、业务处理和应答顺序一致
         */
        private async Task Consume(string deviceId, CancellationToken cancellationToken)
        {
            try
            {
                foreach (var frame in _buffers[deviceId].GetConsumingEnumerable(cancellationToken))
                {
                    // 监控推送单独容错，不能让监控异常阻断后面的业务处理和心跳回包。
                    await PushData(deviceId, frame);
                    if (frame == null)
                    {
                        continue;
                    }

                    try
                    {
                        var ack = DataHandler == null ? null : await DataHandler(deviceId, frame);
                        if (ack != null && ack.Length > 0)
                        {
                            await Write(deviceId, ack);
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(DomainParameter.LogEventId, ex, "处理穿梭板【{Device}】报文失败。", deviceId);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "穿梭板【{Device}】消费循环异常退出。", deviceId);
            }
        }

        /*
         * 推送监控数据或离线状态，异常只记日志
         */
        private async Task PushData(string deviceId, byte[] data)
        {
            if (DataChannel == null)
            {
                return;
            }
            try
            {
                await DataChannel(deviceId, data);
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "推送穿梭板【{Device}】状态失败。", deviceId);
            }
        }

        /*
         * 通知监控该车离线
         */
        private async Task NotifyOffline(string deviceId)
        {
            await PushData(deviceId, null);
        }

        /*
         * 打印远端地址时兼容套接字已经关闭的情况
         */
        private static string SafeEndpoint(Socket socket)
        {
            try
            {
                return socket?.RemoteEndPoint?.ToString() ?? "-";
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
                return "-";
            }
        }

        /// <summary>
        /// 单台穿梭板当前的 TCP 连接
        /// </summary>
        private sealed class DeviceConnectionState
        {
            private Socket _socket;
            private byte[] _lastFrame;

            /// <summary>
            /// 串行化同一连接的发送，避免两个应答在 socket 上交错
            /// </summary>
            public SemaphoreSlim SendGate { get; } = new(1, 1);

            /// <summary>
            /// 当前连接
            /// </summary>
            public Socket Socket
            {
                get
                {
                    lock (this)
                    {
                        return _socket;
                    }
                }
            }

            /// <summary>
            /// 最近收到的一帧
            /// </summary>
            public byte[] LastFrame
            {
                get
                {
                    lock (this)
                    {
                        return _lastFrame == null ? null : (byte[])_lastFrame.Clone();
                    }
                }
            }

            /// <summary>
            /// 保存新连接和最近一帧，返回被替换的旧连接
            /// </summary>
            public Socket Attach(Socket socket, byte[] frame)
            {
                lock (this)
                {
                    var previous = _socket;
                    _socket = socket;
                    _lastFrame = (byte[])frame.Clone();
                    return previous;
                }
            }

            /// <summary>
            /// 断开当前连接并返回该 socket
            /// </summary>
            public Socket Detach()
            {
                lock (this)
                {
                    var socket = _socket;
                    _socket = null;
                    return socket;
                }
            }

            /// <summary>
            /// 仅在断开的是当前连接时清空
            /// </summary>
            public bool DisconnectIfCurrent(Socket socket)
            {
                lock (this)
                {
                    if (!ReferenceEquals(_socket, socket))
                    {
                        return false;
                    }
                    _socket = null;
                    return true;
                }
            }
        }
    }
}
