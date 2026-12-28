using Kean.Domain.Device;
using Kean.Domain.Shared;
using Kean.Infrastructure.Network;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Relational;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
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

        /// <summary>
        /// 【TCP车辆链路补齐方案 C1】监听打开失败后的后台重试间隔（毫秒）：端口被占用等情况下每 5 秒重试一次，直到成功或 Close
        /// </summary>
        private const int OpenRetryIntervalMs = 5000;
        /// <summary>
        /// 【TCP车辆链路补齐方案 C1】重试期间每失败多少次再记一次 Warning（首次失败走 Error，其余按此间隔记，避免刷屏）
        /// </summary>
        private const int OpenRetryLogEvery = 12;
        /// <summary>
        /// 【TCP车辆链路补齐方案 C2】车辆静默超时（毫秒）：已在线的车超过该时长没有新帧，按半开连接处理，走离线通知。
        /// 本类没有现成的离线时长配置，取 3000，与内核 Kernel:Gateway:OfflineMs 默认值一致（车约 0.5 秒发一帧）
        /// </summary>
        private const int SilentTimeoutMs = 3000;
        /// <summary>
        /// 【TCP车辆链路补齐方案 C4】连续多少帧都被判为 seq 回退时，认定车已重启，以新帧 seq 重置基准
        /// </summary>
        private const int SeqRegressRebaseCount = 3;

        /// <summary>
        /// 生命周期锁  考虑点是open() 和 close() 同一时刻只允许一个线程进入
        /// 举例 正在open 进行到listen  这时候close  =》实际得消费线程是另一个线程这货来了 发现 server== null 了这server 就占了端口关不掉成了孤儿 哈哈哈
        /// </summary>
        private readonly object _lifecycle = new();


        /// <summary>
        /// 每台车一个处理队列（键 = 设备ID，值 = 有界 Channel FIFO 队列，满了 TryWrite 返回 false 由调用方丢帧告警）。
        /// 生产者：Enqueue 把该车的帧 TryWrite 进来；
        /// 消费者：该车自己的 Consume 循环 ReadAllAsync 按顺序取走。
        /// shk：原先用 BlockingCollection + GetConsumingEnumerable：async Consume 第一次 await 之后就落到线程池，没帧时同步阻塞一个线程池线程，
        /// shk：车多时会把线程池占满（Web 请求、定时器、内核循环一起变慢）；改成 Channel 异步读，没帧时不占线程，顺序与"一车一串行"语义不变
        /// StringComparer.Ordinal：键比较按字符码值直接比（最快、不受语言文化影响），适合设备ID这类标识符。
        /// </summary>
        private readonly Dictionary<string, Channel<byte[]>> _buffers = new(StringComparer.Ordinal);
        /// <summary>
        /// 每台车一个连接状态（键 = 设备ID，值 = DeviceConnectionState）。
        /// 里面存：这台车"当前连接"的 Socket、最近收到的一帧、发送闸（SendGate，串行化应答）。
        /// Attach 更新、DisconnectIfCurrent 验断、Detach 摘除，都围绕它。
        /// </summary>
        private readonly Dictionary<string, DeviceConnectionState> _connections = new(StringComparer.Ordinal);
        /// <summary>
        /// 车号 → 设备ID 的对照表（键 = 车载设备号 1~255，值 = 设备ID）。
        /// 启动时 BuildDeviceState 照设备表登记；运行时 Enqueue 拿报文里的 frame[6]（车号）查它认车。
        /// </summary>
        private readonly Dictionary<int, string> _deviceByVehicleNo = new();
        /// <summary>
        /// 反向映射：Socket → 设备ID（键 = 连接 Socket 对象，值 = 设备ID）。
        /// Enqueue 时登记；断线时 HandleDisconnect 靠它反查"断的是哪台车"。
        /// 用 ConcurrentDictionary 因为它在多个线程池线程上并发读写。
        /// </summary>
        private readonly ConcurrentDictionary<Socket, string> _deviceBySocket = new();
        /// <summary>
        /// 消费线程的"取消令牌源"：Open 时创建，Close 时 Cancel，
        /// 让所有车 Consume 循环从 ReadAllAsync 里醒来退出。
        /// 非 readonly：每次 Open 都要换一个新的（旧的 Cancel 过不能复用）。
        /// </summary>
        private CancellationTokenSource _consumersCts;
        /// <summary>
        /// 当前正在运行的 TcpServer（监听服务器）。
        /// 非 null = 服务器在跑（Open 的防重入闸门靠它）；Close() 或打开失败时置回 null。
        /// </summary>
        private TcpServer _server;
        /// <summary>
        /// 【TCP车辆链路补齐方案 C1】监听是否真正成功：打开成功置真；打开失败（后台重试期间）、Close 置假。
        /// 重试期间 _server 仍保留（Close 靠它停止重试并释放），所以 IsListening 不能再只看 _server。读写均在 _lifecycle 锁内。
        /// </summary>
        private bool _listening;

        /*
         * 实现 Kean.Domain.Device.Connections.GalaxisTcpConnection.Open 方法
         */
        /// <summary>
        /// shk：是否正在监听：服务端对象在跑即为真（监听配置无效时没建服务端、绑定失败时 OpenServer 已置空，Close 后也为空）【迁移方案§2.3.12 E-3 遗留】
        /// </summary>
        public override bool IsListening
        {
            get { lock (_lifecycle) return _server != null && _listening; }   // 【TCP车辆链路补齐方案 C1】重试期间 _server 非空但未监听
        }

        public override Task Open()
        {
          //         DeviceService.CreateConnectionTcp
          //└─ await connection.Open()          ← 拿到"打开结果"Task
          //     └─ Open()：准备 5 步 → return OpenServer(server)
          //          └─ await server.Open()    ← TcpServer.Open：Bind / Listen / BeginAccept + SetResult
          //               └─ Task 完成 → 一路返回到最上层
            //生命周期锁
            lock (_lifecycle)
            {
                if (_server != null)
                {
                    return Task.CompletedTask;
                }
                //读配置，按配置把 TcpServer  对应的配置文件里的端口和IP 取出来，做了校验
                //正常无需校验  为了哥们以后可以犯错
                var server = CreateServer();
                //返回 TcpServer 类  返回个对象 起飞
                if (server == null)
                {
                    return Task.CompletedTask;
                }

                BuildDeviceState();

                server.Framing = FrameFormat.Galaxis;
                //下面就是做事件登记注册了
                server.OpenSuccess += (_, _) => logger.LogInformation(DomainParameter.LogEventId, "穿梭板 TCP 服务已启动。");
                // 【TCP车辆链路补齐方案 C1】失败日志统一由 OpenServer / 重试循环按节流规则记录，这里降为 Debug，避免每 5 秒重试都刷 Error
                server.OpenFail += (_, e) => logger.LogDebug(DomainParameter.LogEventId, e.Exception, "穿梭板 TCP 服务启动失败。");
                //在TcpServer 里面open() 开启的invoke
                server.ClientConnected += (_, e) =>
                {
                    logger.LogInformation(DomainParameter.LogEventId, "穿梭板接入：{Endpoint}。", SafeEndpoint(e.Socket));
                    //接收到切好的完整数据 业务使用********  触发DataReceived
                    server.Receive(e.Socket).ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                        {
                            logger.LogError(DomainParameter.LogEventId, t.Exception.InnerException, "穿梭板连接接收失败。");
                        }
                    });
                };


                //收到的数据投给队列  被recive 触发   
                server.DataReceived += (_, e) => Enqueue(e.Socket, e.Data);

                //收到的报文异常丢弃了  这就是个通知事件 没业务逻辑  不要纠结哈
                server.FrameRejected += (_, e) =>
                {
                    logger.LogWarning(DomainParameter.LogEventId,
                        "丢弃穿梭板报文【{Data}】：{Reason}。",
                        string.Join(',', e.Data.Select(i => $"0x{i:X2}")),
                        e.Reason);
                };
                
                server.AcceptFailed += (_, ex) => logger.LogError(DomainParameter.LogEventId, ex, "有一台穿梭板接入没成功，等它重新连接。");

                //推送当前车离线的
                server.ClientDisconnected += (_, e) => HandleDisconnect(e.Socket);

                _server = server;
                _listening = false;
                _consumersCts = new CancellationTokenSource();
                var token = _consumersCts.Token;
                foreach (var deviceId in _buffers.Keys)
                {
                    // shk：Consume 全程异步（ReadAllAsync），不需要 LongRunning 专用线程
                    _ = Task.Run(() => Consume(deviceId, token), token);
                }

                return OpenServer(server);
            }
        }

        /*
         * 实现 Kean.Domain.Device.Connections.GalaxisTcpConnection.Close 方法
         * 连接层
         */
        public override async Task Close()
        {
            TcpServer server;
            lock (_lifecycle)
            {
                server = _server;
                _server = null;
                _listening = false;
            }
            if (server == null)
            {
                return;
            }

            foreach (var buffer in _buffers.Values)
            {
                buffer.Writer.TryComplete();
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
                    // 【TCP车辆链路补齐方案 C2】静默超时已通知过离线的车不再重复通知
                    if (!pair.Value.IsSilent)
                    {
                        await NotifyOffline(pair.Key);
                    }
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
            var error = FrameFormat.Galaxis.Check(data, strictCrc: true);   // shk：发帧口径严格校验 CRC（自己 Seal 的帧不允许 00 00）；收帧口径放过未填 CRC 只用于上行【迁移方案§2.3.11 D-1】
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
         * 哥们这写法不支持 localhost:8181 这写法  得写IP 哈哈哈 
         */
        private TcpServer CreateServer()
        {
            var endpoint = configuration["Connections:Tcp:Server:Galaxis"];
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                logger.LogError(DomainParameter.LogEventId, "未配置 Connections:Tcp:Server:Galaxis。");
                return null;
            }
            //从后往前找最后一个冒号  127.0.0..0:9001  那冒号就是第9个  colon ==9
            int colon = endpoint.LastIndexOf(':');
            //有冒号  且从0到第9个不包含 ：   代码只支持IPV4  排除IPV6 多个冒号得
            bool hasHost = colon >= 0 && !endpoint[..colon].Contains(':');
            //取出 IP
            string host = hasHost ? endpoint[..colon].Trim() : null;
            //取出端口
            string portText = hasHost ? endpoint[(colon + 1)..].Trim() : endpoint.Trim();
            //加个傻缺校验 端口不是整形  端口是大于1小于65535的
            if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
            {
                logger.LogError(DomainParameter.LogEventId, "穿梭板监听配置无效：{Endpoint}。", endpoint);
                return null;
            }
            //没IP 就只传端口  否则 按IP :端口
            return string.IsNullOrEmpty(host) || host is "*" or "0.0.0.0"? new TcpServer(port): new TcpServer(host, port);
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
                    _buffers[pair.Key] = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(BufferCapacity)
                    {
                        FullMode = BoundedChannelFullMode.Wait,   // shk：Wait 模式下 TryWrite 满了返回 false（不阻塞），由 Enqueue 丢帧告警，与原 TryAdd 一致
                        SingleReader = true,
                        SingleWriter = false,
                    });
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
        private static int ResolveVehicleNo(Domain.Device.Models.WCSDEVICE device) => Domain.Device.Checks.FourWayVehicleCheck.VehicleNo(device);

        /*
         * 打开服务端，端口绑定失败只记日志，并在后台按固定间隔重试直到成功
         * 【TCP车辆链路补齐方案 C1】原先失败后 _server 置空、消费循环全部退出，进程不重启就再也不监听；
         * 现在失败时保留 _server 与各车消费循环，仅 _listening 为假，由 RetryOpenServer 重试，Close 时取消令牌停止重试。
         * 注意：本方法在 Open 的 _lifecycle 锁内同步执行到第一个 await，此时 _consumersCts 正是本次 Open 创建的
         */
        private async Task OpenServer(TcpServer server)
        {
            var token = _consumersCts.Token;
            try
            {
                await server.Open();
                await MarkListeningAsync(server);
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "穿梭板 TCP 服务打开失败，{Seconds} 秒后后台重试。", OpenRetryIntervalMs / 1000);
                _ = Task.Run(() => RetryOpenServer(server, token));
            }
        }

        /*
         * 【TCP车辆链路补齐方案 C1】登记监听成功；若期间已被 Close（_server 不再是它），则把刚打开的监听关掉，防止孤儿占端口
         */
        private async Task MarkListeningAsync(TcpServer server)
        {
            bool current;
            lock (_lifecycle)
            {
                current = ReferenceEquals(_server, server);
                if (current)
                {
                    _listening = true;
                }
            }
            if (!current)
            {
                try
                {
                    await server.Close();
                }
                catch (Exception)
                {
                }
                server.Dispose();
            }
        }

        /*
         * 【TCP车辆链路补齐方案 C1】后台重试打开监听：每 OpenRetryIntervalMs 重试一次（TcpServer.Open 可重复调用，会自行换新监听 Socket），
         * 首次失败已由 OpenServer 记 Error，之后每 OpenRetryLogEvery 次失败记一条 Warning；成功或 Close（令牌取消 / _server 被摘除）后退出
         */
        private async Task RetryOpenServer(TcpServer server, CancellationToken token)
        {
            int failures = 1;   // OpenServer 里的首次失败
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(OpenRetryIntervalMs, token);
                    lock (_lifecycle)
                    {
                        if (!ReferenceEquals(_server, server))
                        {
                            return;     // 已 Close（或已换成新一轮 Open）
                        }
                    }
                    try
                    {
                        await server.Open();
                        logger.LogInformation(DomainParameter.LogEventId, "穿梭板 TCP 服务重试打开成功（共失败 {Failures} 次）。", failures);
                        await MarkListeningAsync(server);
                        return;
                    }
                    catch (Exception ex)
                    {
                        failures++;
                        if (failures % OpenRetryLogEvery == 0)
                        {
                            logger.LogWarning(DomainParameter.LogEventId, ex, "穿梭板 TCP 服务仍无法监听，已重试 {Failures} 次，继续重试。", failures);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "穿梭板 TCP 服务重试循环异常退出。");
            }
        }

        /*
         * 识别设备并投递到该设备自己的处理队列
         *  frame  拆好的完整帧
         *  特殊写的 适配 协议  动态调整
         */
        private void Enqueue(Socket socket, byte[] frame)
        {
            //校验报文合规不合规
            //7单位是字节   加校验CRC 肯定是不小于7
            if (frame == null || frame.Length < 7)
            {
                logger.LogWarning(DomainParameter.LogEventId, "收到过短的穿梭板报文，丢弃。");
                return;
            }
            //车号  按字节算的
            //下标(字节):   0     1     2     3     4           5      6      7...
            //             CD    20    长度 长度   报文号  设备类型  车号   任务号
            //             第1   第2   第3     第4   第5     第6       第7    第8
            int vehicleNo = frame[6];

            //校验当前车 连接 和 数据都有没有（有键就行）
            if (!_deviceByVehicleNo.TryGetValue(vehicleNo, out var deviceId) || !_connections.TryGetValue(deviceId, out var state) || !_buffers.TryGetValue(deviceId, out var buffer))
            {
                logger.LogWarning(DomainParameter.LogEventId, "收到未知穿梭板【{VehicleNo}】的报文，丢弃。", vehicleNo);
                return;
            }

            // ★③ 序号校验：frame[4] = 报文序号（1 字节 0~255 循环）
            //    重复/回退的帧直接丢，不入队（Consume 不用白处理）
            int seq = frame[4];
            if (!state.AcceptSeq(socket, seq, out int gap, out bool rebased))
            {
                logger.LogWarning(DomainParameter.LogEventId,
                    "穿梭板【{Device}】报文序号重复/回退（seq={Seq}），丢弃。", deviceId, seq);
                return;                          // ← 不入队，直接结束
            }
            if (rebased)
            {
                // 【TCP车辆链路补齐方案 C4】连续多帧回退：车重启但沿用同一连接，以新帧 seq 重置基准并接受
                logger.LogWarning(DomainParameter.LogEventId,
                    "穿梭板【{Device}】报文序号连续 {Count} 帧回退，判定车已重启，以 seq={Seq} 重置基准并接受。", deviceId, SeqRegressRebaseCount, seq);
            }
            if (gap > 0)
            {
                // 跳号 = 中间丢帧：不拒绝，只告警（丢的帧确实没了，但后面的帧照样处理）
                logger.LogWarning(DomainParameter.LogEventId,
                    "穿梭板【{Device}】报文丢帧 {Gap} 帧（seq 跳到 {Seq}）。", deviceId, gap, seq);
            }


            var previous = state.Attach(socket, frame);
            _deviceBySocket[socket] = deviceId;

            //判断每次接收数据的连接 跟上一个连接一样不一样  不一样关闭旧的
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
            if (state.IsSilent)
            {
                // 【TCP车辆链路补齐方案 C2】静默超时已通知过离线，断开时不再重复通知
                return;
            }
            if (!TryEnqueue(buffer, null))
            {
                // 队列已满或已关闭：离线状态不能丢，绕过队列直接通知监控。
                _ = NotifyOffline(deviceId);
            }
        }

        /*
         * 投递到处理队列，队列已满或已停止接收时返回 false，不抛异常
         */
        private static bool TryEnqueue(Channel<byte[]> buffer, byte[] item)
        {
            return buffer.Writer.TryWrite(item);
        }

        /*
         * 每台车一个消费循环（异步，不独占线程），保证监控推送、业务处理和应答顺序一致
         */
        private async Task Consume(string deviceId, CancellationToken cancellationToken)
        {
            try
            {
                var reader = _buffers[deviceId].Reader;
                var state = _connections[deviceId];
                while (true)
                {
                    if (!reader.TryRead(out var frame))
                    {
                        // 【TCP车辆链路补齐方案 C2】队列空时带静默超时等下一帧：超时只通知离线，不关 socket、不解绑车，车再来帧按正常路径恢复在线
                        using var silentCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        silentCts.CancelAfter(SilentTimeoutMs);
                        try
                        {
                            if (!await reader.WaitToReadAsync(silentCts.Token))
                            {
                                break;      // 队列已关闭且读完（Close）
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            // 静默超时：同一段静默只通知一次，Close 之后不再触发
                            if (state.TryMarkSilent(SilentTimeoutMs) && !cancellationToken.IsCancellationRequested)
                            {
                                logger.LogWarning(DomainParameter.LogEventId, "穿梭板【{Device}】超过 {Ms} 毫秒无新帧，按半开连接处理，通知离线。", deviceId, SilentTimeoutMs);
                                await NotifyOffline(deviceId);
                            }
                        }
                        continue;
                    }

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
         * update KUn 让界面显示当前车离线了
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

            // ===== 新增：报文序号校验状态（每车一份）=====
            private int _lastSeq = -1;        // 上一次接受的 seq；-1 = 还没收到过
            private Socket _seqSocket;        // 这个 seq 属于哪条连接（换连接即复位）
            private int _regressCount;        // 【TCP车辆链路补齐方案 C4】连续被判回退的帧数（接受前进帧即清零）

            // 【TCP车辆链路补齐方案 C2】静默超时状态（lock(this) 保护）
            private long _lastRecvTick;       // 最近一帧到达的 Environment.TickCount64；0 = 还没收到过（不算在线）
            private bool _silent;             // 本段静默是否已通知过离线（新帧到达即清除）

            /// <summary>
            /// 【TCP车辆链路补齐方案 C2】本段静默是否已通知过离线
            /// </summary>
            public bool IsSilent
            {
                get
                {
                    lock (this)
                    {
                        return _silent;
                    }
                }
            }

            /// <summary>
            /// 【TCP车辆链路补齐方案 C2】静默超时判定：车已在线（收到过帧且连接仍在）、距最近一帧不少于 timeoutMs、且本段静默尚未通知，
            /// 满足则标记已通知并返回 true（调用方负责通知离线）；不关 socket、不动连接绑定
            /// </summary>
            public bool TryMarkSilent(int timeoutMs)
            {
                lock (this)
                {
                    if (_silent || _socket == null || _lastRecvTick == 0 || Environment.TickCount64 - _lastRecvTick < timeoutMs)
                    {
                        return false;
                    }
                    _silent = true;
                    return true;
                }
            }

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
            /// 报文序号校验（Galaxis 的 frame[4]，心跳序号 1~255，0 是独立应答）：
            ///   差值 1~127 → 前进，接受（可检测跳号）
            ///   差值 0     → 重复，拒绝
            ///   差值 128~254 → 回退/迟到旧报文，拒绝
            ///   换连接（重连）→ 自动复位，接受第一条
            /// </summary>
            /// <param name="gapCount">返回中间缺了几帧（0 = 连续）</param>
            public bool AcceptSeq(Socket socket, int seq, out int gapCount, out bool rebased)
            {
                lock (this)
                {
                    rebased = false;
                    if (!ReferenceEquals(_seqSocket, socket))
                    {
                        // 新连接 = 新的一轮序号，首个非零心跳重建基准
                        _seqSocket = socket;
                        _lastSeq = -1;
                        _regressCount = 0;
                    }

                    gapCount = 0;
                    // shk：seqNo = 0 是车"收到任务后的状态回复"（不需要应答），不参与去重、也不改最近序号；
                    // shk：作用逻辑：否则它把最近序号拉成 0，之后与 0 差 ≥ 128 的心跳被判回退全部丢弃（最长约 64 秒收不到位置 / 回执），它自己也可能被判回退丢掉回执【迁移方案§2.3.11 D-1 / F-2】
                    if (seq == 0)
                    {
                        return true;
                    }
                    if (_lastSeq >= 0)
                    {
                        int diff = (seq - _lastSeq + 255) % 255;
                        if (diff == 0)
                        {
                            return false;          // 重复 → 调用方丢弃
                        }
                        if (diff >= 128)
                        {
                            // 【TCP车辆链路补齐方案 C4】回退：连续 SeqRegressRebaseCount 帧都回退，说明车重启但沿用同一连接，
                            // 以新帧 seq 重置基准并接受，否则会连续丢约 64 秒；未达次数仍丢弃
                            if (++_regressCount < SeqRegressRebaseCount)
                            {
                                return false;      // 回退 → 调用方丢弃
                            }
                            _regressCount = 0;
                            _lastSeq = seq;
                            rebased = true;
                            return true;
                        }
                        gapCount = diff - 1;       // 跳号：缺了几帧
                    }
                    _regressCount = 0;

                    _lastSeq = seq;
                    return true;
                }
            }
            /// <summary>
            /// 保存新连接和最近一帧，返回被替换的旧连接
            /// 这台车每来一帧就调一次：把"当前连接"换成发来这帧的 socket、存下最新一帧，
            /// 并把旧连接交回去——调用方拿旧连接判断"是不是换了新连接"，是就关掉旧的。
            /// </summary>
            public Socket Attach(Socket socket, byte[] frame)
            {
                lock (this)
                {
                    var previous = _socket;
                    _socket = socket;
                    _lastRecvTick = Environment.TickCount64;   // 【TCP车辆链路补齐方案 C2】新帧到达：刷新静默计时，清除"已通知离线"标记
                    _silent = false;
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
