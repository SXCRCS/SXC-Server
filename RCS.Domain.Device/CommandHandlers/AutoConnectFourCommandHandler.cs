using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
  
    public sealed class AutoConnectFourCommandHandler(
        IServiceProvider serviceProvider,   // 服务供应商
        ICommandBus commandBus,             // 命令总线
        INotification notification,         // 总线通知
        IDeviceRepository deviceRepository, // 设备仓库
        ISocketConnection socketConnection,  // 监控连接
        IWcsDevieRepository wcsDevieRepository
    ) : CommandHandler<AutoConnectFourCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoConnectFourCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 连接到设备
                if (command.ConnectionId == null)
                {
                    //int VehicalNo = 0;
                    //var c = command.ConnectionType;
                    //var a = await wcsDevieRepository.GetDevices();
                    //var b = a.First().Parameter.Value<string>("connection") == command.ConnectionType;
                    if (string.IsNullOrEmpty(command.VehicalNo))
                    {
                        return;
                    }
                    var vehicl =Convert.ToInt32( command.VehicalNo);
                    var devices = await wcsDevieRepository.GetDevices(vehicl);
                    if (devices == null || !devices.Any())
                    {
                        return;
                    }
                    //var device = (await wcsDevieRepository.GetDevices(vehicl)).Where(d => d.Parameter.Value<string>("connection") == command.ConnectionType).ToDictionary(d => d.DeviceId.ToString(), d => d);
                    var device = devices.Where(d => d.Parameter.Value<string>("connection") == command.ConnectionType).ToDictionary(d => d.DeviceId.ToString(), d => d);
                    if (!device.Any())
                    {
                        return;
                    }
                    var driver = device.Values.DistinctBy(d => d.Driver).ToDictionary(d => d.Driver, d => Factory.CreateDriverInstance(d.Driver, serviceProvider));
                    var connection = serviceProvider.GetRequiredService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{command.ConnectionType}")) as SiemensPlcVehicalConnection;
                    if (connection != null)
                    {
                        connection.ConnectionVehicalNo = command.VehicalNo;

                    }
                 
                    
                    connection.Device = device.ToDictionary(d => d.Key, d => d.Value);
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
                    //委托到这 服务端订阅
                    connection.DataHandler = async (de, da) =>
                    {
                        notification.Clear();
                        var command = new AutoReceiveFourCommand
                        {
                            Device = de,
                            Data = da
                        };
                        await commandBus.Execute(command);
                        return command.Acknowledgment;
                    };
                    Output(nameof(command.DeviceConnection), connection);
                }
                // 接受终端连接  客户端接口触发的
                //else
                //{
                //    var data = new JObject();
                //    foreach (var item in await deviceRepository.GetDevices())
                //    {
                //        data[item.Id] = new Data
                //        {
                //            Raw = item.Data,
                //            Loaded = item.Loaded,
                //            State = item.State,
                //            Error = item.Error,
                //            Instruction = item.Instruction
                //        };
                //    }
                //    Output(nameof(command.Acknowledgement), data);
                //    Output(nameof(command.SocketConnection), socketConnection);
                //}
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
