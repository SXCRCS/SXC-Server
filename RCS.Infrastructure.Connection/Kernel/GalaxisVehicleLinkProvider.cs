using Kean.Domain.Device.Checks;
using Kean.Domain;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Vehicles;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GalaxisTcpBase = Kean.Domain.Device.Connections.GalaxisTcpConnection;

namespace Kean.Infrastructure.Connection.Kernel
{
    /// <summary>
    /// shk：穿梭板链路提供者（实现内核的 IVehicleLinkProvider，E-1）：按 T_DEVICE_MAIN.DEVICE_PARAMS.connection = "GalaxisTcpConnection" 取车，
    /// shk：设备 ID 即内核车号，车载设备号取参数 tcpNo、没有则取 DeviceNo（与 GalaxisTcpConnection 分车规则一致，E-Q5）；建 GalaxisVehicleLink（只管下行）。
    /// shk：TCP 连接归原程序：本类不设置连接的设备表、不接管回调、不打开也不关闭连接；内核启动时连接没在监听就启动失败，由宿主按 StartRetrySec 重试。
    /// shk：作用逻辑：只在内核模式（Kernel:Mode ≠ Off）由 StartKernel 调用；Off 模式不会被解析，GalaxisTcpConnection 的原链路不变【迁移方案§2.3.12 E-1 / E-Q4】
    /// </summary>
    public sealed class GalaxisVehicleLinkProvider : IVehicleLinkProvider
    {
        /// <summary>shk：四向车参数里表示穿梭板连接的值</summary>
        public const string ConnectionType = "GalaxisTcpConnection";

        private readonly GalaxisTcpBase _connection;
        private readonly Func<Task<IEnumerable<WCSDEVICE>>> _loadDevices;
        // shk：会话代次（单调递增）：每次 CreateAsync 分配新代次，旧会话的链路随即拒发（GalaxisVehicleLink.SendAsync 校验）
        private long _activeEpoch;

        /// <summary>shk：容器构造：设备从 T_DEVICE_MAIN 读（仓储是 Scoped，每次加载开一个作用域）</summary>
        public GalaxisVehicleLinkProvider(GalaxisTcpBase connection, IScopeFactory<IWcsDevieRepository> repositories)
            : this(connection, async () =>
            {
                using var scoped = repositories.Create();
                return (await scoped.Service.GetDevices().ConfigureAwait(false)).ToList();
            })
        {
        }

        private GalaxisVehicleLinkProvider(GalaxisTcpBase connection, Func<Task<IEnumerable<WCSDEVICE>>> loadDevices)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _loadDevices = loadDevices;
        }

        /// <summary>shk：验收用：设备清单由调用方给（不读库，不往原库写车配置，E-Q5）</summary>
        public static GalaxisVehicleLinkProvider ForDevices(GalaxisTcpBase connection, IEnumerable<WCSDEVICE> devices)
        {
            var list = devices.ToList();
            return new GalaxisVehicleLinkProvider(connection, () => Task.FromResult<IEnumerable<WCSDEVICE>>(list));
        }

        /*
         * 实现 Kean.Domain.Kernel.Vehicles.IVehicleLinkProvider.CreateAsync 方法
         */
        public async Task<VehicleLinkSession> CreateAsync(CancellationToken ct = default)
        {
            var devices = (await _loadDevices().ConfigureAwait(false))
                .Where(d => d.Parameter?.Value<string>("connection") == ConnectionType)
                .ToDictionary(d => d.DeviceId.ToString(), d => d);
            if (devices.Count == 0)
            {
                // shk：一台穿梭板都没配：内核启动失败并说明原因（没有车可观察 / 调度），宿主按 StartRetrySec 重试，配好车后自动起来
                throw new InvalidOperationException($"T_DEVICE_MAIN 里没有 connection = {ConnectionType} 的四向车，内核模式需要先配置 TCP 车（Q-8）。");
            }
            // 车载号超范围或重复会让报文串车，内核不带着问题启动
            var problems = FourWayVehicleCheck.Problems(devices.Values);
            if (problems.Count > 0)
            {
                throw new InvalidOperationException($"T_DEVICE_MAIN 里的四向车配置有问题，内核不启动：{string.Join("；", problems)}。");
            }
            var deviceToRms = devices.ToDictionary(p => p.Key, p => p.Value.DeviceId, StringComparer.Ordinal);
            var deviceNos = devices.Values.ToDictionary(d => d.DeviceId, FourWayVehicleCheck.VehicleNo);

            long epoch = Interlocked.Increment(ref _activeEpoch);
            var link = new GalaxisVehicleLink(_connection, deviceToRms, epoch, () => Interlocked.Read(ref _activeEpoch));
            return new VehicleLinkSession
            {
                Link = link,
                DeviceNos = deviceNos,
                // shk：连接由原程序 GalaxisTcpBackground 打开，这里只确认在监听；还没起来（启动顺序）、端口被占或配置无效都抛出 → 内核启动失败、不挂载，宿主按 StartRetrySec 重试【迁移方案§2.3.12 E-3 遗留】
                OpenAsync = () => _connection.IsListening
                    ? Task.CompletedTask
                    : Task.FromException(new InvalidOperationException("穿梭板 TCP 服务没有在监听（原程序通讯尚未启动、端口被占用或 Connections:Tcp:Server:Galaxis 配置无效），内核暂不启动。")),
                // shk：连接归原程序，内核停止时不关闭；只封住本会话的下行口（之后本会话残留的重发 / 急停 / 自恢复一律拒发）
                CloseAsync = () => { link.Close(); return Task.CompletedTask; },
                IsListening = () => _connection.IsListening,   // shk：状态查询显示链路是否在监听【迁移方案§2.3.12 E-4】
            };
        }
    }
}
