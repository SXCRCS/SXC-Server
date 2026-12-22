using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动启停命令处理程序
    /// </summary>
    public sealed class ManualEnableCommandHandler(
        ILogger<ManualEnableCommandHandler> logger, // 日志
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        IDeviceRepository deviceRepository,         // 设备仓库
        ISocketConnection socketConnection          // 监控连接
    ) : CommandHandler<ManualEnableCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualEnableCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 获取设备信息
                var device = await deviceRepository.GetDevice(command.Device);
                if (device == null)
                {
                    await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                        cancellationToken: cancellationToken);
                    return;
                }
                // 更新设备状态
                if (device.Enabled = command.Enabled)
                {
                    await deviceRepository.EnableDevice(device.Id);
                    if (device.Routes.Any())
                    {
                        var disabled = await deviceRepository.GetDevices(false);
                        foreach (var item in device.Routes)
                        {
                            if (!disabled.Any(d => d.Routes.Contains(item)))
                            {
                                await deviceRepository.EnableRoutes([item], "device", command.Operator, device.Id);
                            }
                        }
                    }
                }
                else
                {
                    await deviceRepository.DisableDevice(device.Id);
                    if (device.Routes.Any())
                    {
                        await deviceRepository.DisableRoutes([.. device.Routes], "device", command.Operator, device.Id);
                    }
                }
                // 读下位机
                var connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection;
                var response = await connection.Read(device.Id).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);
                if (response is Exception ex)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据读取失败, ex.InnerException,
                        cancellationToken: cancellationToken);
                    return;
                }
                // 广播数据
                var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                var data = response != null ? await driver.DecodeInput(device, response as byte[]) :
                    new Data
                    {
                        Raw = device.Data,
                        Loaded = device.Loaded,
                        State = DeviceState.Offline,
                        Error = device.Error,
                        Instruction = device.Instruction
                    };

                data.Add("enabled", device.Enabled);
                await socketConnection.Broadcast(command.Device, data);
                logger.LogInformation(DomainParameter.LogEventId,
                    $"手动{(command.Enabled ? "启用" : "停用")}：设备【{{Device}}】。",
                    command.Device);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
