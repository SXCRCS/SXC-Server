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
    /// 设备/终端连接命令处理程序
    /// Update Kun 3.0 输送机部分
    /// </summary>
    public sealed class AutoConnectCommandHandler(
        IServiceProvider serviceProvider,   // 服务供应商
        ICommandBus commandBus,             // 命令总线
        INotification notification,         // 总线通知
        IDeviceRepository deviceRepository, // 设备仓库
        ISocketConnection socketConnection  // 监控连接
    ) : CommandHandler<AutoConnectCommand>
    {
        /// <summary>
        /// 处理程序  测试过了100%
        /// </summary>
        public override async Task Handle(AutoConnectCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 连接到设备
                if (command.ConnectionId == null)
                {
                    //var t = await deviceRepository.GetDevices();
                    //.ContinueWith(t =>
                    //{
                    //    return t.Result;
                    //});
                    //try
                    //{
                    //    var device1 = (await deviceRepository.GetDevices()).Where(d => d.Parameter.Value<string>("connection") == command.ConnectionType).ToDictionary(d => d.Id, d => d);
                    //}
                    //catch (Exception aa)
                    //{

                    //    throw;
                    //}
                   var device = (await deviceRepository.GetDevices()).Where(d => d.Parameter.Value<string>("connection") == command.ConnectionType).ToDictionary(d => d.Id, d => d);
                    var driver = device.Values.DistinctBy(d => d.Driver).ToDictionary(d => d.Driver, d => Factory.CreateDriverInstance(d.Driver, serviceProvider));
                    //var a = typeof(IDeviceConnection).Namespace;
                    //var b = command.ConnectionType;
                    //Kean.Infrastructure.Connection.SiemensPlcConnection}
                    var connection = serviceProvider.GetRequiredService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{command.ConnectionType}")) as IDeviceConnection;
                    connection.Device = device.ToDictionary(d => d.Key, d => d.Value.Parameter);
                    connection.DataChannel ??= async (de, da) =>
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
                    connection.DataHandler ??= async (de, da) =>
                    {
                        notification.Clear();
                        var command = new AutoReceiveCommand
                        {
                            Device = de,
                            Data = da
                        };
                        await commandBus.Execute(command);
                        // 有提示 = 已整笔撤销，和出错一样算没处理成，由连接留着再补
                        if (notification.Count > 0)
                        {
                            throw new InvalidOperationException(string.Join("；", notification.Select(n => $"{n.ErrorMessage}（{n.PropertyName}：{n.AttemptedValue}）")));
                        }
                        return command.Acknowledgment;
                    };
                    Output(nameof(command.DeviceConnection), connection);
                }
                // 接受终端连接
                else
                {
                    var data = new JObject();
                    foreach (var item in await deviceRepository.GetDevices())
                    {
                        data[item.Id] = new Data
                        {
                            Raw = item.Data,
                            Loaded = item.Loaded,
                            State = item.State,
                            Error = item.Error,
                            Instruction = item.Instruction
                        };
                    }

                    //四向车信息？？？ 客户端推送  第一次登录取信息



                    Output(nameof(command.Acknowledgement), data);
                    Output(nameof(command.SocketConnection), socketConnection);

                   



                }
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
