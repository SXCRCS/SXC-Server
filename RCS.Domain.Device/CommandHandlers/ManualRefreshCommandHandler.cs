using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动刷新命令处理程序
    /// </summary>
    public sealed class ManualRefreshCommandHandler(
        IServiceProvider serviceProvider,   // 服务供应商
        ICommandBus commandBus,             // 命令总线
        IDeviceRepository deviceRepository, // 设备仓库
        ISocketConnection socketConnection  // 监控连接
    ) : CommandHandler<ManualRefreshCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualRefreshCommand command, CancellationToken cancellationToken)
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
                var data = response != null ? await driver.DecodeInput(device, response as byte[]) : Data.Offline(device);
                if (data == null)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据读取失败, $"报文长度不对，只有 {(response as byte[]).Length} 字节",
                        cancellationToken: cancellationToken);
                    return;
                }
                data.Add("enabled", device.Enabled);
                await socketConnection.Broadcast(command.Device, data);
                // 接收数据
                var receive = new AutoReceiveCommand
                {
                    Device = command.Device,
                    Data = response as byte[]
                };
                await commandBus.Execute(receive, cancellationToken);
                Output(nameof(command.Acknowledgment), receive.Acknowledgment);
                Output(nameof(command.DeviceConnection), connection);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
