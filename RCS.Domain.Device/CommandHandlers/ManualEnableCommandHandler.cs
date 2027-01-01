using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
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
        ISocketConnection socketConnection,         // 监控连接
        IKernelManualPort kernelManual              // 停用、启用提升机同时告诉内核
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
                        // 另一端设备还停用着的路径不恢复
                        var disabled = await deviceRepository.GetDevices(false);
                        await deviceRepository.RestoreRoutes([.. device.Routes.Except(disabled.SelectMany(d => d.Routes))], command.Operator, device.Id);
                    }
                }
                else
                {
                    await deviceRepository.DisableDevice(device.Id);
                    if (device.Routes.Any())
                    {
                        await deviceRepository.DisableRoutes([.. device.Routes], RouteFlagSource.Device, command.Operator, device.Id);
                    }
                }
                // 四向车换层用的提升机：内核也要跟着停用、启用
                if (device.Type == DeviceType.Elevator && kernelManual.IsActive)
                {
                    var (done, _) = await KernelManualRoute.ExecuteOrNotify(kernelManual, commandBus, command.Enabled ? "EnableLift" : "DisableLift", null, device.Id,
                        $"页面{(command.Enabled ? "启用" : "停用")}提升机", command.Operator, nameof(command.Device), command.Device, cancellationToken);
                    if (!done) return;   // 内核没做成：库里一起撤销，点的人看到原因
                }
                // 读下位机只为刷新页面，不影响启停：读不到的显示离线，没配连接的显示库里的状态
                var data = Data.Offline(device);
                if (device.Parameter.Value<string>("connection") is { Length: > 0 } name)
                {
                    try
                    {
                        var connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{name}")) as IDeviceConnection;
                        if (await connection.Read(device.Id) is { } response)
                        {
                            data = await Factory.CreateDriverInstance(device.Driver, serviceProvider).DecodeInput(device, response) ?? data;
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(DomainParameter.LogEventId, ex, "启停设备【{Device}】时读不到下位机，页面先显示离线，启停照常生效。", command.Device);
                    }
                }
                else
                {
                    data.State = device.State;
                }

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
