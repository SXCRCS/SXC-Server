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
    /// 给AGV写值
    /// </summary>
    public sealed class AutoZZAGVCommandHandler(
        ILogger<AutoZZAGVCommandHandler> logger, // 日志
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        IDeviceRepository deviceRepository,         // 设备仓库
        ISocketConnection socketConnection          // 监控连接
    ) : CommandHandler<AutoZZAGVCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoZZAGVCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 获取设备信息
                var device = await deviceRepository.GetDevice(command.Device.ToString());
                if (device == null)
                {
                    await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                        cancellationToken: cancellationToken);
                    command.Res = false;
                    return;
                }

                // 读下位机
                var connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection;
                var response = await connection.Read(device.Id).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);
                if (response is Exception ex)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据读取失败, ex.InnerException,
                        cancellationToken: cancellationToken);
                    command.Res = false;
                    return;
                }



                var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                                .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(Convert.ToInt32(device.Id), BitConverter.GetBytes(command.PLCValue)))
                                                .ContinueWith(t => t.Exception, cancellationToken);

                if (exception != null)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                        cancellationToken: cancellationToken);
                    command.Res = false;
                    return;
                }

                command.Res = true;
                if (command.Res)
                {
                    await commandBus.Notify(nameof(AutoUpdateInterfaceCommand), ErrorEnum.允许AGV取放, command.Res,
                                cancellationToken: cancellationToken);
                }
               

                logger.LogInformation(DomainParameter.LogEventId,
                    $"AGV写值{(command.PLCValue)}：设备【{command.Device}】。",
                    command.Device);
                return;
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
