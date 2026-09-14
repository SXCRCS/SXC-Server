using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 更新任务终点
    /// </summary>
    public sealed class AutoAGVInterfaceCommandHandler(
        ILogger<AutoAGVInterfaceCommandHandler> logger,   // 日志
        ICommandBus commandBus,                             // 命令总线
        IDeviceRepository deviceRepository,
        IServiceProvider serviceProvider
    ) : CommandHandler<AutoAGVInterfaceCommand>
    {
        /// <summary>
        /// 处理程序
        /// 1 取货  2 放货
        /// </summary>
        public override async Task Handle(AutoAGVInterfaceCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {


                var strStation = command.device.ToString();
                var device = await deviceRepository.GetDevice(command.device.ToString());
                if (device.Parameter.TryGetValue("connection", out var c))
                {
                    var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                    var connection = default(IDeviceConnection);
                    connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                    var response = await connection.Read(strStation).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);
                    var data = response == null ? null : await driver.DecodeInput(device, response as byte[]);
                    if (data != null)
                    {

                        string strState = data.Value<string>("state");
                        string strSensor = data["raw"].Value<string>("sensor");
                        int faultCode1 = Convert.ToInt32(strSensor);
                        int[] bits1 = new int[8];


                        // 从0开始循环，正确获取每一位
                        for (int i = 0; i < 8; i++)
                        {
                            int mask = 1 << i;  // 使用i作为位移量，从0开始
                            bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                        }


                        //1取货
                        if (command.value == 1)
                        {
                            if (bits1[1] != 1)
                            {
                                command.res = false;
                                return;
                            }


                        }
                        else
                        {
                            if (bits1[3] != 1)
                            {
                                command.res = false;
                                return;
                            }
                        }



                        command.res = true;
                        if (command.res)
                        {
                            await commandBus.Notify(nameof(AutoUpdateInterfaceCommand), ErrorEnum.允许AGV取放, command.res,
                                        cancellationToken: cancellationToken);
                        }




                        return;

                    }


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
