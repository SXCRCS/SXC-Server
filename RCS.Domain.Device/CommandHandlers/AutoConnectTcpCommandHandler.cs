using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// TCP 设备连接命令处理程序
    /// </summary>
    /// <remarks>
    /// 设备参数（WCS_DEVICE.Parameter）的 connection 等于连接类型的设备，都归这一个连接管理。
    /// 收到的数据先推送监控，再交给 AutoReceiveTcpCommand 做业务处理，处理程序有返回数据时写回车辆。
    /// </remarks>
    public sealed class AutoConnectTcpCommandHandler(
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        ISocketConnection socketConnection,         // 监控连接
        IWcsDevieRepository wcsDevieRepository      // 设备仓库
    ) : CommandHandler<AutoConnectTcpCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoConnectTcpCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var device = (await wcsDevieRepository.GetDevices())
                    .Where(d => d.Parameter?.Value<string>("connection") == command.ConnectionType)
                    .ToDictionary(d => d.DeviceId.ToString(), d => d);
                var driver = device.Values.DistinctBy(d => d.Driver).ToDictionary(d => d.Driver, d => Factory.CreateDriverInstance(d.Driver, serviceProvider));
                var connection = serviceProvider.GetRequiredService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{command.ConnectionType}")) as GalaxisTcpConnection;
                connection.Device = device;
                connection.DataChannel = async (de, da) =>
                {
                    if (da == null)
                    {
                        await socketConnection.Broadcast(de, new Data { State = DeviceState.Offline });
                    }
                    else
                    {
                        var obj = await driver[device[de].Driver].DecodeInput(device[de], da);
                        if (obj != null)
                        {
                            obj.Remove("ack");
                            await socketConnection.Broadcast(de, obj);
                        }
                    }
                };
                connection.DataHandler = async (de, da) =>
                {
                    // 多台车并发消费，必须为每一帧建独立 scope，避免 scoped CommandBus/Notification 互相污染。
                    using var scope = serviceProvider.CreateScope();
                    var scopedCommandBus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
                    var scopedNotification = scope.ServiceProvider.GetRequiredService<INotification>();
                    scopedNotification.Clear();
                    var command = new AutoReceiveTcpCommand
                    {
                        Device = de,
                        Data = da
                    };
                    await scopedCommandBus.Execute(command);
                    return command.Acknowledgment;
                };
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
