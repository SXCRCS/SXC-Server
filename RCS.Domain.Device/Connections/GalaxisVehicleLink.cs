using Kean.Domain.Kernel.Vehicles;
using Kean.Domain.Kernel.Vehicles.Galaxis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// shk：穿梭板链路桥接（线 D，用户确认 D-2 放在 Domain.Device）：把现有 GalaxisTcpConnection（一个端口接入全部车、每车一个消费线程）接到内核车辆网关的 IVehicleLink。
    /// shk：作用逻辑：Attach 后连接的 DataHandler 改由本类处理——每帧先按帧生成心跳应答（seqNo ≠ 0 才应答，不等内核、不等数据库），再把整帧交给网关邮箱；
    /// shk：DataChannel 收到 null（离线哨兵）转成 Disconnected。只在内核模式（Kernel:Mode ≠ Off）由线 E 调用 Attach，Off 模式主程序原链路不变【迁移方案§2.3.11 D-2】
    /// </summary>
    public sealed class GalaxisVehicleLink : IVehicleLink
    {
        private readonly GalaxisTcpConnection _connection;
        private readonly Dictionary<string, int> _rmsByDevice;
        private readonly Dictionary<int, string> _deviceByRms;

        /// <summary>
        /// shk：deviceToRms = 设备 ID（WCS_DEVICE.DeviceId 的字符串，连接按它分车）→ 内核车号；为 null 时按"设备 ID 即内核车号"
        /// </summary>
        public GalaxisVehicleLink(GalaxisTcpConnection connection, IReadOnlyDictionary<string, int> deviceToRms = null)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _rmsByDevice = deviceToRms?.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                ?? connection.Device?.Keys.Where(k => int.TryParse(k, out _)).ToDictionary(k => k, int.Parse, StringComparer.Ordinal)
                ?? new Dictionary<string, int>(StringComparer.Ordinal);
            _deviceByRms = _rmsByDevice.ToDictionary(p => p.Value, p => p.Key);
        }

        public event Action<int, byte[]> FrameReceived;
        public event Action<int> Disconnected;

        /// <summary>shk：接管连接的数据回调（在 connection.Open 之前调用）</summary>
        public void Attach()
        {
            _connection.DataHandler = (device, frame) =>
            {
                // shk：快路：先生成应答，由连接消费线程回写；业务交网关邮箱（只入队，不阻塞心跳应答）
                var ack = GalaxisCodec.AckFor(frame);
                if (_rmsByDevice.TryGetValue(device, out var rms))
                {
                    FrameReceived?.Invoke(rms, frame);
                }
                return Task.FromResult(ack);
            };
            _connection.DataChannel = (device, data) =>
            {
                if (data == null && _rmsByDevice.TryGetValue(device, out var rms))
                {
                    Disconnected?.Invoke(rms);
                }
                return Task.CompletedTask;
            };
        }

        /// <summary>shk：按内核车号发帧（连接层 SendGate 串行；未连接抛异常，执行器按回执超时同号重发）</summary>
        public Task SendAsync(int rmsId, byte[] frame, CancellationToken ct = default)
        {
            if (!_deviceByRms.TryGetValue(rmsId, out var device))
            {
                throw new InvalidOperationException($"内核车号 {rmsId} 没有对应的穿梭板设备。");
            }
            return _connection.Write(device, frame);
        }
    }
}
