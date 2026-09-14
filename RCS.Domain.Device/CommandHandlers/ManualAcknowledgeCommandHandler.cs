using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动确认命令处理程序
    /// </summary>
    public sealed class ManualAcknowledgeCommandHandler(
        ILogger<ManualAcknowledgeCommandHandler> logger,    // 日志
        IServiceProvider serviceProvider,                   // 服务供应商
        ICommandBus commandBus,                             // 命令总线
        IDeviceRepository deviceRepository                  // 设备仓库
    ) : CommandHandler<ManualAcknowledgeCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualAcknowledgeCommand command, CancellationToken cancellationToken)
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
                // 写入下位机
                var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                    .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, null, InstructionHeader.Acknowledge))
                    .ContinueWith(t => t.Exception, cancellationToken);
                if (exception != null)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                        cancellationToken: cancellationToken);
                    return;
                }
                // 日志
                logger.LogInformation(DomainParameter.LogEventId,
                    "手动应答：设备【{Device}】。",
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
