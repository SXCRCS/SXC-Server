using Kean.Domain;
using Kean.Domain.Device;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ElevatorDevice = Kean.Domain.Device.Models.Device;

namespace Kean.Infrastructure.Connection.Kernel
{
    /// <summary>
    /// shk：提升机乘梯端口提供者（实现内核的 ILiftPortProvider，TCP车辆链路补齐方案 L3）：按内核提升机配置（Kernel:Map:Lifts）的 DeviceId，
    /// shk：从 WCS_DEVICE 取提升机设备（取不到再兜底读原提升机所在的 T_DEVICE_MAIN，旧程序的提升机实际登记在那里），
    /// shk：用 Factory.CreateDriverInstance 按设备的 Driver 建原提升机驱动（ElevatorStandardDriver），按设备参数 connection 取原连接（SiemensPlcConnection，OPC UA），组装 ElevatorLiftPort。
    /// shk：复用原驱动与原连接，不重写 OPC UA 通讯、不打开也不关闭连接（连接归原程序）；一台都建不起来返回 null，内核据此让换层段报 LiftUnavailable。
    /// shk：作用逻辑：只在内核模式（Kernel:Mode ≠ Off）由 StartKernel 调用；Off 模式不会被解析，原提升机链路不变【TCP车辆链路补齐方案 L3】
    /// </summary>
    public sealed class ElevatorLiftPortProvider : ILiftPortProvider
    {
        private readonly IServiceProvider _services;
        private readonly IScopeFactory<IWcsDevieRepository> _wcsDevices;
        private readonly IScopeFactory<IDeviceRepository> _mainDevices;
        private readonly ILoggerFactory _loggers;

        /// <summary>shk：容器构造：设备仓库是 Scoped，每次加载开一个作用域；驱动 / 连接按原程序写法经 Factory 从根容器取（连接是单例）</summary>
        public ElevatorLiftPortProvider(IServiceProvider services, IScopeFactory<IWcsDevieRepository> wcsDeviceRepositories,
            IScopeFactory<IDeviceRepository> mainDeviceRepositories, ILoggerFactory loggers)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _wcsDevices = wcsDeviceRepositories ?? throw new ArgumentNullException(nameof(wcsDeviceRepositories));
            _mainDevices = mainDeviceRepositories ?? throw new ArgumentNullException(nameof(mainDeviceRepositories));
            _loggers = loggers ?? throw new ArgumentNullException(nameof(loggers));
        }

        /*
         * 实现 Kean.Domain.Kernel.Vehicles.ILiftPortProvider.CreateAsync 方法
         */
        public async Task<ILiftPort> CreateAsync(IReadOnlyList<LiftOptions> lifts, CancellationToken ct = default)
        {
            var logger = _loggers.CreateLogger<ElevatorLiftPortProvider>();
            var targets = (lifts ?? Array.Empty<LiftOptions>()).Where(l => l.DeviceId > 0).ToList();
            if (targets.Count == 0)
            {
                logger.LogInformation(DomainParameter.LogEventId, "内核提升机配置里没有设 DeviceId 的提升机，不建提升机端口。");
                return null;
            }

            // shk：先读 WCS_DEVICE（与 GalaxisVehicleLinkProvider 同样的作用域写法）；读失败记 Warning 当作空表，后面逐台报"找不到"
            var wcsDevices = new Dictionary<int, ElevatorDevice>();
            Dictionary<string, ElevatorDevice> mainDevices = null;
            using (var wcs = _wcsDevices.Create())
            {
                try
                {
                    foreach (var d in await wcs.Service.GetDevices().ConfigureAwait(false))
                    {
                        // shk：IDriver 的提升机编解码只认 Models.Device，这里按 WCS_DEVICE 行在内存里构造一个（只用 Id / Driver / Parameter）
                        wcsDevices[d.DeviceId] = new ElevatorDevice
                        {
                            Id = d.DeviceId.ToString(),
                            Type = DeviceType.Elevator,
                            Driver = d.Driver,
                            Parameter = d.Parameter,
                            Enabled = true,
                            Data = new JObject(),
                        };
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(DomainParameter.LogEventId, ex, "读取 WCS_DEVICE 失败，提升机端口按找不到设备处理。");
                }

                // shk：旧程序的提升机登记在 T_DEVICE_MAIN（DeviceType.Elevator，连接的设备表也按它加载）；WCS_DEVICE 里没有的才去兜底读
                if (targets.Any(t => !wcsDevices.ContainsKey(t.DeviceId)))
                {
                    try
                    {
                        using var main = _mainDevices.Create();
                        mainDevices = (await main.Service.GetDevices().ConfigureAwait(false))
                            .Where(d => d.Type == DeviceType.Elevator)
                            .GroupBy(d => d.Id)
                            .ToDictionary(g => g.Key, g => g.First());
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(DomainParameter.LogEventId, ex, "读取 T_DEVICE_MAIN 失败，WCS_DEVICE 里没有的提升机无法兜底。");
                    }
                }
            }

            var units = new Dictionary<int, ElevatorLiftPort.Unit>();
            foreach (var lift in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (units.ContainsKey(lift.Id))
                {
                    logger.LogWarning(DomainParameter.LogEventId, "内核提升机编号 {LiftId} 重复配置，只取第一条。", lift.Id);
                    continue;
                }

                if (!wcsDevices.TryGetValue(lift.DeviceId, out var device) && !(mainDevices?.TryGetValue(lift.DeviceId.ToString(), out device) ?? false))
                {
                    logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（{Code}）：WCS_DEVICE / T_DEVICE_MAIN 里找不到设备号 {DeviceId}，该提升机不能乘梯。", lift.Id, lift.Code, lift.DeviceId);
                    continue;
                }

                var unit = BuildUnit(lift, device, logger);
                if (unit != null)
                {
                    units.Add(lift.Id, unit);
                }
            }

            if (units.Count == 0)
            {
                logger.LogWarning(DomainParameter.LogEventId, "没有一台提升机建成端口，换层段将报 LiftUnavailable。");
                return null;
            }
            logger.LogInformation(DomainParameter.LogEventId, "提升机乘梯端口已建立：{Count} 台（{Ids}）。", units.Count, string.Join(',', units.Keys));
            return new ElevatorLiftPort(units, _loggers.CreateLogger<ElevatorLiftPort>());
        }

        /// <summary>shk：为一台提升机建驱动和连接；任何一步建不起来记 Warning 返回 null（不抛）</summary>
        private ElevatorLiftPort.Unit BuildUnit(LiftOptions lift, ElevatorDevice device, ILogger logger)
        {
            try
            {
                if (device.Driver == null || !typeof(ElevatorAbstractDriver).IsAssignableFrom(device.Driver))
                {
                    logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）：设备驱动 {Driver} 不是提升机驱动，不能乘梯。", lift.Id, device.Id, device.Driver?.Name ?? "（空）");
                    return null;
                }
                var parameter = device.Parameter;
                var connectionName = parameter?.Value<string>("connection");
                if (string.IsNullOrEmpty(connectionName))
                {
                    logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）：设备参数里没有 connection，不能乘梯。", lift.Id, device.Id);
                    return null;
                }
                // shk：与旧程序同一写法：按参数 connection 的名字取 Kean.Domain.Device.Connections 下的连接类型，再从容器取（SiemensPlcConnection 是单例）
                var connectionType = typeof(IDeviceConnection).Assembly.GetType($"{typeof(IDeviceConnection).Namespace}.{connectionName}");
                var connection = connectionType == null ? null : _services.GetService(connectionType) as IDeviceConnection;
                if (connection == null)
                {
                    logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）：取不到连接 {Connection}，不能乘梯。", lift.Id, device.Id, connectionName);
                    return null;
                }
                var driver = Factory.CreateDriverInstance(device.Driver, _services);
                if (driver == null)
                {
                    logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）：创建驱动 {Driver} 失败，不能乘梯。", lift.Id, device.Id, device.Driver.Name);
                    return null;
                }

                // shk：内核各层都要有 conveyor{层} 参数（进梯 / 乘梯的目标设备）；缺了只告警，真正用到那层时再失败
                foreach (var layer in lift.Layers ?? [])
                {
                    if (string.IsNullOrEmpty(parameter.Value<string>($"conveyor{layer}")))
                    {
                        logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）：设备参数缺少 conveyor{Layer}，到这一层的换层会失败。", lift.Id, device.Id, layer);
                    }
                }
                return new ElevatorLiftPort.Unit(lift.Id, device, driver, connection);
            }
            catch (Exception ex)
            {
                logger.LogWarning(DomainParameter.LogEventId, ex, "提升机 {LiftId}（设备 {DeviceId}）：建驱动 / 连接出错，不能乘梯。", lift.Id, device.Id);
                return null;
            }
        }
    }
}
