using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// UDP 端点
    /// </summary>
    public sealed class UdpPeer : IDisposable
    {
        private readonly IPEndPoint _endPoint; // 监听终结点
        private readonly Socket _socket; // 套接字
        private readonly byte[] _buffer = new byte[1024 * 256]; // 缓冲区

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.UdpPeer 类的新实例
        /// </summary>
        /// <param name="port">端口</param>
        public UdpPeer(int port)
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, 1);
            _socket.Bind(_endPoint = new IPEndPoint(IPAddress.Any, port));
        }

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.UdpPeer 类的新实例
        /// </summary>
        /// <param name="ip">目标 IP</param>
        /// <param name="port">目标端口</param>
        public UdpPeer(string ip, int port)
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, 1);
            _socket.Bind(_endPoint = new IPEndPoint(Dns.GetHostAddresses(ip)[0], port));
        }

        /// <summary>
        /// 接收数据时发生
        /// </summary>
        public event EventHandler<UdpEventArgs> DataReceived;

        /// <summary>
        /// 广播数据
        /// </summary>
        /// <param name="data">广播的数据</param>
        public Task Broadcast(params byte[] data)
        {
            return Send(new IPEndPoint(IPAddress.Broadcast, _endPoint.Port), data);
        }

        /// <summary>
        /// 发送数据
        /// </summary>
        /// <param name="endPoint">目标终结点</param>
        /// <param name="data">发送的数据</param>
        public Task Send(EndPoint endPoint, params byte[] data)
        {
            var taskCompletionSource = new TaskCompletionSource();
            try
            {
                _socket.BeginSendTo(
                    buffer: data,
                    offset: 0,
                    size: data.Length,
                    socketFlags: SocketFlags.None,
                    remoteEP: endPoint,
                    callback: r =>
                    {
                        var socket = r.AsyncState as Socket;
                        try
                        {
                            socket.EndSendTo(r);
                            taskCompletionSource.SetResult();
                        }
                        catch (Exception ex)
                        {
                            taskCompletionSource.SetException(ex);
                        }
                    },
                    state: _socket);
            }
            catch (Exception ex)
            {
                taskCompletionSource.SetException(ex);
            }
            return taskCompletionSource.Task;
        }

        /// <summary>
        /// 接收数据
        /// </summary>
        public Task Receive()
        {
            var taskCompletionSource = new TaskCompletionSource();
            void callback(IAsyncResult r)
            {
                EndPoint endPoint = new IPEndPoint(IPAddress.Any, 0);
                var socket = r.AsyncState as Socket;
                try
                {
                    int length = socket.EndReceiveFrom(r, ref endPoint);
                    if (length > 0)
                    {
                        byte[] data = new byte[length];
                        Array.Copy(_buffer, data, length);
                        DataReceived?.Invoke(this, new()
                        {
                            EndPoint = endPoint,
                            Data = data
                        });
                    }

                }
                finally
                {
                    socket.BeginReceiveFrom(_buffer, 0, _buffer.Length, SocketFlags.None, ref endPoint, callback, socket);
                }
            }
            try
            {
                EndPoint endPoint = new IPEndPoint(IPAddress.Any, 0);
                _socket.BeginReceiveFrom(
                    buffer: _buffer,
                    offset: 0,
                    size: _buffer.Length,
                    socketFlags: SocketFlags.None,
                    remoteEP: ref endPoint,
                    callback: callback,
                    state: _socket);
                taskCompletionSource.SetResult();
            }
            catch (Exception ex)
            {
                taskCompletionSource.SetException(ex);
            }
            return taskCompletionSource.Task;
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
