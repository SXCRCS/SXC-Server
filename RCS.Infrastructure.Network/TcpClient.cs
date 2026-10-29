using Kean.Infrastructure.Utilities;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// TCP 客户端
    /// </summary>
    public sealed class TcpClient : IDisposable
    {
        private readonly IPEndPoint _endPoint; // 目标网络终结点
        private readonly byte[] _buffer = new byte[1024 * 256]; // 缓冲区
        private readonly int _reconnectPeriod; // 重连时间
        private FrameDecoder _decoder; // 帧解码器（仅设置了 Framing 时使用）
        private Socket _socket; // 套接字
        private bool _alive; // 活动标记

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.TcpClient 类的新实例
        /// </summary>
        /// <param name="ip">目标 IP</param>
        /// <param name="port">目标端口</param>
        /// <param name="reconnectPeriod">重连时间（毫秒）</param>
        public TcpClient(string ip, int port, int reconnectPeriod = 5000)
        {
            _endPoint = new(Dns.GetHostAddresses(ip)[0], port);
            _reconnectPeriod = reconnectPeriod;
        }

        /// <summary>
        /// 获取或设置本地端口
        /// </summary>
        public int? LocalPort { get; set; }

        /// <summary>
        /// 获取或设置帧格式（须在 Connect 之前设置）
        /// </summary>
        /// <remarks>
        /// 为 null（默认）时 DataReceived 给出的是收到的原始数据，可能是半帧也可能是多帧；
        /// 设置后自动拆包，DataReceived 只给出校验通过的完整帧，不合格的数据通过 FrameRejected 通知。
        /// </remarks>
        public FrameFormat Framing { get; set; }

        /// <summary>
        /// 获取是否与目标成功建立连接
        /// </summary>
        public bool Connected { get => _socket != null && _socket.Connected; }

        /// <summary>
        /// 打开连接成功时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> ConnectSuccess;

        /// <summary>
        /// 打开连接失败时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> ConnectFail;

        /// <summary>
        /// 断开连接成功时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> DisconnectSuccess;

        /// <summary>
        /// 断开连接失败时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> DisconnectFail;

        /// <summary>
        /// 接收数据时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> DataReceived;

        /// <summary>
        /// 连接意外断开时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> Disconnected;

        /// <summary>
        /// 设置了 Framing 后，丢弃不合格的数据时发生（杂乱数据、长度异常、CRC 错误等）
        /// </summary>
        public event EventHandler<FrameEventArgs> FrameRejected;

        /// <summary>
        /// 打开连接
        /// </summary>
        public Task Connect()
        {
            _decoder?.Reset(); // 新连接不能带着上一次连接遗留的半帧
            _socket?.Dispose();
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var taskCompletionSource = new TaskCompletionSource();
            try
            {
                if (LocalPort.HasValue)
                {
                    _socket.Bind(new IPEndPoint(IPAddress.Any, LocalPort.Value));
                }
                _socket.BeginConnect(
                    remoteEP: _endPoint,
                    callback: r =>
                    {
                        var socket = r.AsyncState as Socket;
                        try
                        {
                            socket.EndConnect(r);
                            _alive = true;
                            taskCompletionSource.SetResult();
                            ConnectSuccess?.Invoke(this, new() { Socket = socket });
                        }
                        catch (Exception ex)
                        {
                            taskCompletionSource.SetException(ex);
                            if (ex is SocketException se)
                            {
                                _alive = false;
                                ConnectFail?.Invoke(this, new() { Socket = socket, Exception = se });
                                if (_reconnectPeriod > 0)
                                {
                                    Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                                }
                            }
                        }
                    },
                    state: _socket);
            }
            catch (Exception ex)
            {
                taskCompletionSource.SetException(ex);
                if (ex is SocketException se)
                {
                    _alive = false;
                    ConnectFail?.Invoke(this, new() { Socket = _socket, Exception = se });
                    if (_reconnectPeriod > 0)
                    {
                        Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                    }
                }
            }
            return taskCompletionSource.Task;
        }

        /// <summary>
        /// 关闭连接
        /// </summary>
        public Task Disconnect()
        {
            var taskCompletionSource = new TaskCompletionSource();
            try
            {
                _alive = false;
                _socket.Shutdown(SocketShutdown.Both);
                _socket.BeginDisconnect(
                    reuseSocket: false,
                    callback: r =>
                    {
                        var socket = r.AsyncState as Socket;
                        try
                        {
                            socket.EndDisconnect(r);
                            socket.Close();
                            taskCompletionSource.SetResult();
                            DisconnectSuccess?.Invoke(this, new() { Socket = socket });
                        }
                        catch (Exception ex)
                        {
                            taskCompletionSource.SetException(ex);
                            if (ex is SocketException se)
                            {
                                DisconnectFail?.Invoke(this, new() { Socket = socket, Exception = se });
                            }
                        }
                    },
                    state: _socket);
            }
            catch (Exception ex)
            {
                taskCompletionSource.SetException(ex);
                if (ex is SocketException se)
                {
                    DisconnectFail?.Invoke(this, new() { Socket = _socket, Exception = se });
                }
            }
            return taskCompletionSource.Task;
        }

        /// <summary>
        /// 发送数据
        /// </summary>
        /// <param name="data">发送的数据</param>
        public Task Send(params byte[] data)
        {
            var taskCompletionSource = new TaskCompletionSource();
            if (_alive)
            {
                try
                {
                    _socket.BeginSend(
                        buffer: data,
                        offset: 0,
                        size: data.Length,
                        socketFlags: SocketFlags.None,
                        callback: r =>
                        {
                            var socket = r.AsyncState as Socket;
                            try
                            {
                                socket.EndSend(r);
                                taskCompletionSource.SetResult();
                            }
                            catch (Exception ex)
                            {
                                taskCompletionSource.SetException(ex);
                                if (_alive && ex is SocketException se)
                                {
                                    _alive = false;
                                    Disconnected?.Invoke(this, new() { Socket = socket, Exception = se });
                                    if (_reconnectPeriod > 0)
                                    {
                                        Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                                    }
                                }
                            }
                        },
                        state: _socket);
                }
                catch (Exception ex)
                {
                    _alive = false;
                    taskCompletionSource.SetException(ex);
                    if (ex is SocketException se)
                    {
                        Disconnected?.Invoke(this, new() { Socket = _socket, Exception = se });
                        if (_reconnectPeriod > 0)
                        {
                            Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                        }
                    }
                }
            }
            else
            {
                taskCompletionSource.SetException(new Exception("未建立连接。"));
            }
            return taskCompletionSource.Task;
        }

        /// <summary>
        /// 接收数据
        /// </summary>
        public Task Receive()
        {
            var taskCompletionSource = new TaskCompletionSource();
            if (_alive)
            {
                void callback(IAsyncResult r)
                {
                    var socket = r.AsyncState as Socket;
                    try
                    {
                        int length = socket.EndReceive(r);
                        if (length > 0)
                        {
                            if (Framing != null)
                            {
                                // 先拆包再校验：粘包拆开、半包等凑齐，只把校验通过的整帧交出去
                                _decoder ??= CreateDecoder();
                                foreach (var frame in _decoder.Feed(_buffer.AsSpan(0, length)))
                                {
                                    DataReceived?.Invoke(this, new()
                                    {
                                        Socket = socket,
                                        Data = frame
                                    });
                                }
                            }
                            else
                            {
                                byte[] data = new byte[length];
                                Array.Copy(_buffer, data, length);
                                DataReceived?.Invoke(this, new()
                                {
                                    Socket = socket,
                                    Data = data
                                });
                            }
                        }
                        else
                        {
                            throw new SocketException();
                        }

                    }
                    catch (SocketException ex)
                    {
                        if (_alive)
                        {
                            _alive = false;
                            Disconnected?.Invoke(this, new() { Socket = socket, Exception = ex });
                            if (_reconnectPeriod > 0)
                            {
                                Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                            }
                        }
                    }
                    finally
                    {
                        if (_alive)
                        {
                            try
                            {
                                socket.BeginReceive(_buffer, 0, _buffer.Length, SocketFlags.None, callback, socket);
                            }
                            catch (SocketException ex)
                            {
                                _alive = false;
                                Disconnected?.Invoke(this, new() { Socket = socket, Exception = ex });
                                if (_reconnectPeriod > 0)
                                {
                                    Task.Delay(_reconnectPeriod).ContinueWith(_ => Connect());
                                }
                            }
                        }
                    }
                }
                try
                {
                    _socket.BeginReceive(
                        buffer: _buffer,
                        offset: 0,
                        size: _buffer.Length,
                        socketFlags: SocketFlags.None,
                        callback: callback,
                        state: _socket);
                    taskCompletionSource.SetResult();
                }
                catch (Exception ex)
                {
                    taskCompletionSource.SetException(ex);
                }
            }
            else
            {
                taskCompletionSource.SetException(new Exception("未建立连接。"));
            }
            return taskCompletionSource.Task;
        }

        /*
         * 创建帧解码器，丢弃的数据通过 FrameRejected 通知
         */
        private FrameDecoder CreateDecoder()
        {
            var decoder = new FrameDecoder(Framing);
            decoder.Rejected += (_, e) =>
            {
                e.Socket = _socket;
                FrameRejected?.Invoke(this, e);
            };
            return decoder;
        }

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            _socket?.Dispose();
        }
    }
}
