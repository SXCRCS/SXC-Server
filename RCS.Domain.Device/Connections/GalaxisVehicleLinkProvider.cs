using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Connections
{
    /// <summary>
    /// shk：穿梭板链路提供者（实现内核的 IVehicleLinkProvider，E-1）：按 WCS_DEVICE.DEVICE_PARAMS.connection = "GalaxisTcpConnection" 取车，
    /// shk：设备 ID 即内核车号，车载设备号取参数 tcpNo、没有则取 DeviceNo（与 GalaxisTcpConnection 分车规则一致，E-Q5）；建 GalaxisVehicleLink 并接管连接回调，打开 / 关闭交给内核组装方。
    /// shk：作用逻辑：只在内核模式（Kernel:Mode ≠ Off）由 StartKernel 调用；Off 模式不会被解析，GalaxisTcpConnection 的原链路不变【迁移方案§2.3.12 E-1 / E-Q4】
    /// </summary>
    public sealed class GalaxisVehicleLinkProvider : IVehicleLinkProvider
    {
        /// <summary>shk：WCS_DEVICE 参数里表示穿梭板连接的值</summary>
        public const string ConnectionType = "GalaxisTcpConnection";

        private readonly GalaxisTcpConnection _connection;
        private readonly Func<Task<IEnumerable<WCSDEVICE>>> _loadDevices;

        /// <summary>shk：容器构造：设备从 WCS_DEVICE 读（仓储是 Scoped，每次加载开一个作用域）</summary>
        public GalaxisVehicleLinkProvider(GalaxisTcpConnection connection, IServiceScopeFactory scopes)
            : this(connection, async () =>
            {
                using var scope = scopes.CreateScope();
                return (await scope.ServiceProvider.GetRequiredService<IWcsDevieRepository>().GetDevices().ConfigureAwait(false)).ToList();
            })
        {
        }

        private GalaxisVehicleLinkProvider(GalaxisTcpConnection connection, Func<Task<IEnumerable<WCSDEVICE>>> loadDevices)
        {
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _loadDevices = loadDevices;
        }

        /// <summary>shk：验收用：设备清单由调用方给（不读 WCS_DEVICE，不往原库写车配置，E-Q5）</summary>
        public static GalaxisVehicleLinkProvider ForDevices(GalaxisTcpConnection connection, IEnumerable<WCSDEVICE> devices)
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
                throw new InvalidOperationException($"WCS_DEVICE 里没有 connection = {ConnectionType} 的穿梭板，内核模式需要先配置 TCP 车（Q-8）。");
            }
            var deviceToRms = devices.ToDictionary(p => p.Key, p => p.Value.DeviceId, StringComparer.Ordinal);
            var deviceNos = devices.Values.ToDictionary(d => d.DeviceId, d => d.Parameter?.Value<int?>("tcpNo") ?? d.DeviceNo);

            _connection.Device = devices;
            var link = new GalaxisVehicleLink(_connection, deviceToRms);
            link.Attach();
            return new VehicleLinkSession
            {
                Link = link,
                DeviceNos = deviceNos,
                // shk：打开后确认真的在监听（端口被占 / 配置无效时 Open 只记日志不抛）；未监听抛出 → 内核启动失败、链路回收、不挂载，宿主按 StartRetrySec 重试【迁移方案§2.3.12 E-3 遗留】
                OpenAsync = async () =>
                {
                    await _connection.Open().ConfigureAwait(false);
                    if (!_connection.IsListening)
                        throw new InvalidOperationException("穿梭板 TCP 服务没有在监听（端口被占用或 Connections:Tcp:Server:Galaxis 配置无效），内核不启动。");
                },
                CloseAsync = _connection.Close,
                IsListening = () => _connection.IsListening,   // shk：状态查询显示链路是否在监听【迁移方案§2.3.12 E-4】
            };
        }
    }
}
