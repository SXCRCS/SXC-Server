using Kean.Domain.Kernel.Vehicles;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// shk：穿梭板链路桥接（线 D，用户确认 D-2 放在 Domain.Device）：只负责内核下行——按内核车号把任务帧交给原 GalaxisTcpConnection.Write。
    /// shk：作用逻辑：TCP 连接归原程序（GalaxisTcpBackground → AutoConnectTcpCommandHandler 建立、接收、应答、关闭），本类不再接管 DataHandler / DataChannel；
    /// shk：上行由 AutoReceiveTcpCommandHandler 用原驱动解码后经网关 PostStatus / PostOffline 投给内核，所以 FrameReceived / Disconnected 不会触发（保留只为满足 IVehicleLink）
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

        // shk：上行不走链路（见类注释），事件只留空实现
        public event Action<int, byte[]> FrameReceived { add { } remove { } }
        public event Action<int> Disconnected { add { } remove { } }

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
