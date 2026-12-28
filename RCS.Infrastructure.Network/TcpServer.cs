using Kean.Infrastructure.Utilities;
using System;
using System.Collections.Concurrent;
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
        private readonly ConcurrentDictionary<Socket, byte[]> _buffer = new(); // 各连接的缓冲区
        private readonly ConcurrentDictionary<Socket, FrameDecoder> _decoders = new(); // 各连接的帧解码器（仅设置了 Framing 时使用）
        private Socket _socket; // 套接字
        private volatile bool _alive; // 活动标记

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
        /// <param name="backlog">挂起连接队列的最大长度 同一时间没被EndAccept领走的TCP Client 连接数量  超过的拒绝</param>
        public TcpServer(string ip, int port, int backlog = 10)
        {
            _ip = ip;
            _port = port;
            _backlog = backlog;
        }

        /// <summary>
        /// 获取或设置帧格式（须在 Open 之前设置）
        /// </summary>
        /// <remarks>
        /// 为 null（默认）时 DataReceived 给出的是收到的原始数据，可能是半帧也可能是多帧；
        /// 设置后每个连接独立拆包，DataReceived 只给出校验通过的完整帧，不合格的数据通过 FrameRejected 通知。
        /// </remarks>
        public FrameFormat Framing { get; set; }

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
        /// 客户端接入没成功时发生（刚连上就断了等），服务端照常等下一个
        /// </summary>
        public event EventHandler<Exception> AcceptFailed;

        /// <summary>
        /// 客户端套接字断开时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> ClientDisconnected;

        /// <summary>
        /// 套接字接收数据成功时发生
        /// </summary>
        public event EventHandler<TcpEventArgs> DataReceived;

        /// <summary>
        /// 设置了 Framing 后，丢弃不合格的数据时发生（杂乱数据、长度异常、CRC 错误等）
        /// </summary>
        public event EventHandler<FrameEventArgs> FrameRejected;

        /// <summary>
        /// Update KUn 优化过开始 创建 TCP 
        /// 打开套接字
        /// 缺少client 同一台车多次连接的时候判断当前IP连接在不在，在的话是否做成登出原来的 新建现在的？
        /// 
        /// 流程：
        /// open() : socket ->bind -> listen -> beginAccept -> 返回
        /// 车 1 ：接入 握手（内核）-> 取走 -> callback : 领到 EndAccept - > 初始化车1（执行接收数据的准备工作） - beginAcept
        /// </summary>
        public Task Open()
        {
            //接收缓冲区"的字典
            _buffer.Clear();
            //是"每台车 → 拼帧解码器"的字典
            _decoders.Clear();
            // 是服务端唯一的监听 Socket
            _socket?.Dispose();
            //1.add for KUn 先创建 监听的 socket   创建了个空壳 IPV4 + 字节流 + TCP 协议
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var taskCompletionSource = new TaskCompletionSource();
            try
            {
                //2.add for KUn 第二步 创建 bind 绑定 IP + 端口
                //IP 没配置的的话 绑定0.0.0.0 端口 本机所有网卡都能接受连接
                //IP 有值 把IP的字符串转成 IPaddress 在和端口组合成 IPEndpoint  只在这个IP 上接受这个连接
                // 这一步骤才真正 把这个端口占用  当前这个socket 占用， 其他程序不能在绑定同一个IP ：端口
                _socket.Bind(_ip == null ?
                    new IPEndPoint(IPAddress.Any, _port) :
                    new IPEndPoint(Dns.GetHostAddresses(_ip)[0], _port));
                //3.add for KUn 第三步 创建listen 开始监听 内核开始接受握手  _backlog 限制同一时间没BeginAccept 的
                //这时候才把普通状态切换成了监听状态  
                //这一刻起 操作系统内核 开始替你处理客户端发来的 TCP 三次握手了
                //握手 完全由操作系统内核完成 TCP 的三次握手  握手完成连接进入等待队列，最多排_backlog 个，限制是已经完成握手，但是还没被accept取走的连接数量  
                //但是当前IP 肯定被占用  监听了listening
                _socket.Listen(_backlog);  
                //add  for KUn  这段代码你理解为只定义不执行 ，只有client 连接时候才触发
                // 6.阶段二 ： 每来一台车执行一次 
                
                void callback(IAsyncResult r)
                {
                    if (_alive && r != null)
                    {
                        //拿到监听 socket 
                        var socket = r.AsyncState as Socket;
                        Socket remote = null;
                        try
                        {
                            //7.领取客户端连接 remote
                            remote = socket.EndAccept(r);
                            //新车进来先踢掉旧的 现场需要每台车是独立IP和端口  
                            //8.踢掉旧连接
                            KickOldConnection(remote);
                            //9.分配缓存区
                            _buffer.TryAdd(remote, new byte[1024 * 256]);
                            //10.通知上层 触发接收信息事件  这会开始接电话了
                            ClientConnected?.Invoke(this, new() { Socket = remote });
                        }
                        catch (Exception ex)
                        {
                            // 这里是线程池回调，异常没人接会让整个进程退出：丢掉这一个连接，接着等下一台
                            if (remote != null)
                            {
                                RemoveClientState(remote);
                                CloseQuietly(remote);
                            }
                            if (_alive)
                            {
                                AcceptFailed?.Invoke(this, ex);
                            }
                        }
                        finally
                        {
                            try
                            {
                                //11.在挂个钩子 等下一台车  为了接受下台车
                                socket.BeginAccept(callback, socket);
                            }
                            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                            {
                                _ = Task.Run(async () =>
                                {
                                    // 重试直到挂上 BeginAccept；服务器已关闭或监听 Socket 已被替换时退出
                                    while (_alive && ReferenceEquals(socket, _socket))
                                    {
                                        await Task.Delay(5000);            // 每次尝试间隔 5 秒
                                        try
                                        {
                                            socket.BeginAccept(callback, socket);
                                            return;                        // 挂上了，之后由 callback 接管
                                        }
                                        catch (ObjectDisposedException)
                                        {
                                            return;                        // 监听 Socket 已释放，不再重试
                                        }
                                        catch (Exception)
                                        {
                                               // 仍然失败，5 秒后再试
                                        }
                                    }
                                });
                            }
                            #region AI 大聪明写的 有点瑕疵 哈哈哈
                            //catch (SocketException)
                            //{
                            //    //Task.Delay(5000).ContinueWith(_ => callback(null));
                            //    //Task.Delay(5000).ContinueWith(_ =>
                            //    //{
                            //    //    if (_alive)
                            //    //    {
                            //    //        try { _socket.BeginAccept(callback, _socket); }
                            //    //        catch { }
                            //    //    }
                            //    //});

                            //    Task.Delay(5000).ContinueWith(async _ =>
                            //    {
                            //        // 重试直到挂上 BeginAccept；服务端已关闭或已换新的监听 Socket 时停止
                            //        while (_alive && ReferenceEquals(socket, _socket))
                            //        {
                            //            try
                            //            {
                            //                socket.BeginAccept(callback, socket);
                            //                return;                     // 挂上了，退出重试，之后由 callback 接管
                            //            }
                            //            catch (ObjectDisposedException)
                            //            {
                            //                return;                     // 监听 Socket 已释放，不再重试
                            //            }
                            //            catch (Exception)
                            //            {
                            //                await Task.Delay(5000);     // 仍然失败，5 秒后再试
                            //            }
                            //        }
                            //    });
                            //}
                            #endregion
                        }
                    }
                }
                _alive = true;
                //4.挂上第一个"接客钩子"，立即返回
                // 实际作用就是 告诉系统 有连接就取一个出来 取到后调用callBack  第二个参数 _socket 会原样放进 r.AsyncState
                //这个方法是立即返回的 不会卡在这
                //车发起连接 操作系统内核完成三次握手 beginAccept 发起的操作把连接从队列取走  
                //系统在线程池上调用callback(r) 这个是系统的单独的线程池 能被回收的
                _socket.BeginAccept(callback, _socket);
                //5.通知外部 ： 打开成功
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
        /// 防止Client 同一个IP 连接成功了 还进行连接
        /// 1. 每个Client 的IP 是固定的
        /// 2. 10057 骚
        /// 新车连进来后调用：关掉同 IP 的旧连接。
        /// 只 Shutdown，不删字典、不发事件——旧连接挂着的 BeginReceive 会立刻以 0 字节返回，
        /// 走 Receive 里原有的关闭分支完成清理并发一次断线事件，不会重复。
        /// </summary>
        void KickOldConnection(Socket remote)
        {
            var newEp = remote.RemoteEndPoint as IPEndPoint;
            if (newEp == null) return;

            //变量_buffer 里面所有已登记的连接
            foreach (var kv in _buffer)
            {
                //ReferenceEquals 比的是对象   同一个对象跳过  同一个IP 不会
                //因为这创建连接的线程不是原来的线程 是个系统的单独线程
                //验证过的   老子也不知道这狗东西不是一个线程  是自己启动了个系统的线程池 单独创建新的连接
                //第一次连接 → Socket 对象①（IP 192.168.1.101）   ← 已登记在 _buffer 里
                //重连       → Socket 对象②（IP 192.168.1.101）   ← 这就是 remote
                if (ReferenceEquals(kv.Key, remote)) continue;   // 跳过自己

                // 旧连接可能在本次枚举前已被接收线程清理并 Dispose；此时读 RemoteEndPoint 会抛
                // ObjectDisposedException。直接移除残留项，不能让它逃出 BeginAccept 回调把进程打崩。
                IPEndPoint oldEp;
                try
                {
                    oldEp = kv.Key.RemoteEndPoint as IPEndPoint;
                }
                catch (ObjectDisposedException)
                {
                    _buffer.TryRemove(kv.Key, out _);
                    _decoders.TryRemove(kv.Key, out _);
                    continue;
                }
                catch (SocketException)
                {
                    _buffer.TryRemove(kv.Key, out _);
                    _decoders.TryRemove(kv.Key, out _);
                    continue;
                }
                if (oldEp == null) continue;

                //client 要是每次连接都不同的端口 也给他弄了  默认一个client 只能是一个IP ，不管他能不呢自动生成端口
                if (oldEp.Address.Equals(newEp.Address))         // 只比 IP，不比端口
                {
                    try
                    {
                        //只要socket 对象在 这货就不报错  
                        //测试 2种报错 1. socket close 后 Shutdown: 失败 ObjectDisposedException
                        //2.从来没连接过socket Shutdown: 失败 10057（套接字没有连接） 就是只创建了 Socket 对象，但它从来没有和对方建立过 TCP 连接。这傻逼玩应  第一回测出来
                        kv.Key.Shutdown(SocketShutdown.Both);    // 触发 pending Receive 返回 0 → 原路径清理
                    }
                    catch
                    {
                        // 连接早已损坏、Shutdown 都失败：兜底手动清（此时原路径大概率已走不到）
                        kv.Key.Dispose();
                        _buffer.TryRemove(kv.Key, out _);
                        _decoders.TryRemove(kv.Key, out _);
                    }
                }
            }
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
                _buffer.Clear();
                _decoders.Clear();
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
                                if (_alive)
                                {
                                    RemoveClientState(socket);
                                    ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex as SocketException });
                                }
                            }
                        },
                        state: socket);
                }
                catch (Exception ex)
                {
                    taskCompletionSource.SetException(ex);
                    if (_alive)
                    {
                        RemoveClientState(socket);
                        ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex as SocketException });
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
        /// Update by KUn  优化后的开始 end 循环接收数据
        /// 启动点火后 这在内部循环
        /// </summary>
        /// <param name="socket">套接字</param>
        public Task Receive(Socket socket)
        {
            var taskCompletionSource = new TaskCompletionSource();
            if (_alive)
            {
                //同样是只定义不执行
                //真取到数据
                void callback(IAsyncResult r)
                {
                    var socket = r.AsyncState as Socket;
                    try
                    {
                        //返回实际收了多少字节
                        int length = socket.EndReceive(r);
                        if (length > 0)
                        {
                            #region 防御型编程   校验下已经移除连接的车不在收消息
                            // 发送失败可能已经提前移除该连接状态；此时停止接收，避免继续依赖已释放的缓冲区
                            if (!_buffer.TryGetValue(socket, out var receiveBuffer))
                            {
                                socket = null;
                                return;
                            }
                            #endregion

                            if (Framing != null)
                            {
                                // 先拆包再校验：粘包拆开、半包等凑齐，只把校验通过的整帧交出去
                                var decoder = _decoders.GetOrAdd(socket, CreateDecoder);

                                //receiveBuffer.AsSpan(0, length) 每次传来的都是新值
                                foreach (var frame in decoder.Feed(receiveBuffer.AsSpan(0, length)))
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
                                //因为写了 server.Framing = FrameFormat.Galaxis。
                                byte[] data = new byte[length];
                                Array.Copy(receiveBuffer, data, length);
                                DataReceived?.Invoke(this, new()
                                {
                                    Socket = socket,
                                    Data = data
                                });
                            }
                        }
                        else
                        {
                            //没收到消息的
                            // shk：对端正常断开：关闭序列包一层容错——服务端可能已在别的线程 Close / Dispose 了这个 socket（关服务、KickOldConnection），
                            // shk：此时 Shutdown 抛 ObjectDisposedException；原来只捕获 SocketException，异常逃出线程池回调会让整个进程崩溃【迁移方案§2.3.12 E-Q2】
                            CloseQuietly(socket);
                            throw new SocketException();
                        }

                    }
                    catch (SocketException ex)
                    {
                        if (_alive)
                        {
                            RemoveClientState(socket);
                            ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex });
                            socket = null;
                        }
                    }
                    catch (ObjectDisposedException)
                    {
                        // shk：socket 已被服务端释放（EndReceive / Shutdown 竞态）：按断线处理，不再续收；服务仍在运行时照常移除状态并通知断线【迁移方案§2.3.12 E-Q2】
                        if (_alive)
                        {
                            RemoveClientState(socket);
                            ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = new SocketException((int)SocketError.ConnectionAborted) });
                        }
                        socket = null;
                    }
                    finally
                    {
                        if (_alive && socket != null && _buffer.TryGetValue(socket, out var receiveBuffer))
                        {
                            try
                            {
                                socket.BeginReceive(receiveBuffer, 0, receiveBuffer.Length, SocketFlags.None, callback, socket);
                            }
                            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                            {
                                // shk：续收时 socket 已被释放同样按断线处理（原来只捕获 SocketException）【迁移方案§2.3.12 E-Q2】
                                RemoveClientState(socket);
                                ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex as SocketException ?? new SocketException((int)SocketError.ConnectionAborted) });
                            }
                        }
                    }
                }

                //开始接收数据
                try
                {
                    socket.BeginReceive(
                        buffer: _buffer[socket],// 1.数据放到哪  一开始是空箱子 ，在end 接收到数据后 3.在来新数据是从头开始覆盖，如果数据包比原来小，他覆盖多少后，后面得数据都忽略了
                        offset: 0,              // 2. 从第几个字节开始放
                        size: _buffer[socket].Length, // 3.这次最多放多少字节  决定上限值   open 里得callback 设置得     _buffer.TryAdd(remote, new byte[1024 * 256]);
                        socketFlags: SocketFlags.None,  // 4.接收方式（特殊选项） 有只peek 的 只看不拿
                        callback: callback, //5.系统线程池调用
                        state: socket);
                    taskCompletionSource.SetResult();
                }
                catch (Exception ex)
                {
                    taskCompletionSource.SetException(ex);
                    if (_alive)
                    {
                        //断线移除
                        RemoveClientState(socket);
                        ClientDisconnected?.Invoke(this, new() { Socket = socket, Exception = ex as SocketException });
                    }
                }
            }
            else
            {
                taskCompletionSource.SetException(new Exception("未建立连接。"));
            }
            return taskCompletionSource.Task;
        }

        /*
         * 创建连接对应的帧解码器，丢弃的数据通过 FrameRejected 通知
         */
        private FrameDecoder CreateDecoder(Socket socket)
        {
            var decoder = new FrameDecoder(Framing);
            decoder.Rejected += (_, e) =>
            {
                e.Socket = socket;
                FrameRejected?.Invoke(this, e);
            };
            return decoder;
        }

        /*
         * 断开后立即释放该连接的接收缓冲区和帧解码器，避免车反复重连导致内存持续增长
         */
        private void RemoveClientState(Socket socket)
        {
            _buffer.TryRemove(socket, out _);
            _decoders.TryRemove(socket, out _);
        }

        /// <summary>
        /// shk：容错关闭对端已断开的 socket：Shutdown / Disconnect / Close 任一步遇到"已释放 / 已断开"都忽略，保证后续断线通知照常走【迁移方案§2.3.12 E-Q2】
        /// </summary>
        private static void CloseQuietly(Socket socket)
        {
            try { socket.Shutdown(SocketShutdown.Both); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            try { socket.Disconnect(false); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
            try { socket.Close(); } catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            _alive = false;
            foreach (var item in _buffer.Keys)
            {
                item.Dispose();
            }
            _socket?.Dispose();
            _buffer.Clear();
            _decoders.Clear();
        }
    }
}
