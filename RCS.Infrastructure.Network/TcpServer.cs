using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// TCP 服务端
    /// </summary>
    public sealed class TcpServer : IDisposable
    {
        private readonly string _ip; // 监听 IP
        private readonly int _port; // 监听端口
        private readonly int _backlog; // 挂起连接队列的最大长度
        private readonly IDictionary<Socket, byte[]> _buffer = new Dictionary<Socket, byte[]>(); // 缓冲区
        private Socket _socket; // 套接字
        private bool _alive; // 活动标记

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.TcpServer 类的新实例
        /// </summary>
        /// <param name="port">目标端口</param>
        /// <param name="backlog">挂起连接队列的最大长度</param>
        public TcpServer(int port, int backlog = 10)
        {
            _port = port;
            _backlog = backlog;
        }

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.TcpServer 类的新实例
        /// </summary>
        /// <param name="ip">目标 IP</param>
        /// <param name="port">目标端口</param>
        /// <param name="backlog">挂起连接队列的最大长度</param>
        public TcpServer(string ip, int port, int backlog = 10)
        {
            _ip = ip;
            _port = port;
            _backlog = backlog;
        }

        /// <summary>
        /// 套接字打开成功时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> OpenSuccess;

        /// <summary>
        /// 套接字打开失败时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> OpenFail;

        /// <summary>
        /// 套接字关闭成功时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> CloseSuccess;

        /// <summary>
        /// 套接字关闭失败时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> CloseFail;

        /// <summary>
        /// 客户端接入时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> ClientConnected;

        /// <summary>
        /// 客户端套接字断开时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> ClientDisconnected;

        /// <summary>
        /// 套接字接收数据成功时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> DataReceived;

        /// <summary>
        /// 打开套接字
        /// </summary>
        public Task Open()
        {
            _buffer.Clear();
            _socket?.Dispose();
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var taskCompletionSource = new TaskCompletionSource();
            try
            {
                _socket.Bind(_ip == null ?
                    new IPEndPoint(IPAddress.Any, _port) :
                    new IPEndPoint(Dns.GetHostAddresses(_ip)[0], _port));
                _socket.Listen(_backlog);
                void callback(IAsyncResult r)
                {
                    if (_alive && r != null)
                    {
                        var socket = r.AsyncState as Socket;
                        Socket remote = null;
                        try
                        {
                            remote = socket.EndAccept(r);
                            _buffer.Add(remote, new byte[1024 * 256]);
                            ClientConnected?.Invoke(this, new() { Socket = remote });
                        }
                        finally
                        {
                            try
                            {
                                socket.BeginAccept(callback, socket);
                            }
                            catch (SocketException)
                            {
                                Task.Delay(5000).ContinueWith(_ => callback(null));
                            }
                        }
                    }
                }
                _alive = true;
                _socket.BeginAccept(callback, _socket);
                taskCompletionSource.SetResult();
                OpenSuccess?.Invoke(this, new() { Socket = _socket });
            }
            catch (Exception ex)
            {
                taskCompletionSource.SetException(ex);
                if (ex is SocketException se)
                {
                    OpenFail?.Invoke(this, new() { Socket = _socket, Exception = se });
                }
            }
            return taskCompletionSource.Task;
        }

        /// <summary>
        /// 关闭套接字
        /// </summary>
        public Task Close()
        {
            var taskCompletionSource = new TaskCompletionSource();
            try
            {
                _alive = false;
                foreach (var item in _buffer.Keys)
                {
                    if (item.Connected)
                    {
                        item.Shutdown(SocketShutdown.Both);
                        item.Disconnect(false);
                        item.Close();
                    }
                }
                _socket.Dispose();
                taskCompletionSource.SetResult();
                CloseSuccess?.Invoke(this, new() { Socket = _socket });
            }
            catch (Exception ex)
            {
                taskCompletionSource.SetException(ex);
                if (ex is SocketException se)
                {
                    CloseFail?.Invoke(this, new() { Socket = _socket, Exception = se });
                }
            }
            return taskCompletionSource.Task;
        }

        /// <summary>
        /// 发送数据
        /// </summary>
        /// <param name="socket">套接字</param>
        /// <param name="data">发送的数据</param>
        public Task Send(Socket socket, params byte[] data)
        {
            var taskCompletionSource = new TaskCompletionSource();
            if (_alive)
            {
                try
                {
                    socket.BeginSend(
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
                                    ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = se });
                                }
                            }
                        },
                        state: socket);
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

        /// <summary>
        /// 接收数据
        /// </summary>
        /// <param name="socket">套接字</param>
        public Task Receive(Socket socket)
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
                            byte[] data = new byte[length];
                            Array.Copy(_buffer[socket], data, length);
                            DataReceived?.Invoke(this, new()
                            {
                                Socket = socket,
                                Data = data
                            });
                        }
                        else
                        {
                            socket.Shutdown(SocketShutdown.Both);
                            socket.Disconnect(false);
                            socket.Close();
                            throw new SocketException();
                        }

                    }
                    catch (SocketException ex)
                    {
                        if (_alive)
                        {
                            ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex });
                            socket = null;
                        }
                    }
                    finally
                    {
                        if (_alive && socket != null)
                        {
                            try
                            {
                                socket.BeginReceive(_buffer[socket], 0, _buffer[socket].Length, SocketFlags.None, callback, socket);
                            }
                            catch (SocketException ex)
                            {
                                ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex });
                            }
                        }
                    }
                }
                try
                {
                    socket.BeginReceive(
                        buffer: _buffer[socket],
                        offset: 0,
                        size: _buffer[socket].Length,
                        socketFlags: SocketFlags.None,
                        callback: callback,
                        state: socket);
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
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            foreach (var item in _buffer.Keys)
            {
                item.Dispose();
            }
            _socket?.Dispose();
        }
    }
}
