using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    ///Update KUn 3.0 自动充电
    /// </summary>
    public sealed class AutoSafeDoorCommanddHandler(
        ILogger<AutoSafeDoorCommanddHandler> logger,     // 日志
        CommonOption com,
        IV_DeviceMainRepository v_DeviceMainRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        CGetInfo cGetInfo,
        IServiceProvider serviceProvider,
        IDeviceRepository deviceRepository,
        ICommandBus commandBus
    ) : CommandHandler<AutoSafeDoorCommand>
    {

        /// <summary>
        /// 安全门回应答
        /// </summary>
        /// <param name="command"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public override async Task Handle(AutoSafeDoorCommand command, CancellationToken cancellationToken)
        {

            string device = "19001";
            var deviceMain = await v_DeviceMainRepository.GetVDevices(device);
            if (deviceMain is { })
            {
                var strAreaData = deviceMain.FirstOrDefault().Data;
                int flag = strAreaData.Value<int>("flag");
                if (flag ==0)
                {
                    return;
                }

                var layerTotal = com.GetDictValue("货位层数");
                if (layerTotal is not { })
                {
                    return;
                }
                for (int i = 0; i < Convert.ToInt32(layerTotal); i++)
                {
                    int value = strAreaData.Value<int>($"layer{i+1}");
                    if (value !=0 )
                    {
                        bool iftrue = false;
                        string callBackValue = (int.Parse(device) + i+1).ToString();
                        var deviceMaintemp = await v_DeviceMainRepository.GetVDevices(callBackValue);
                        if (deviceMaintemp is { })
                        {
                            var strAreaDatatemp = deviceMaintemp.FirstOrDefault().Data;
                            if (strAreaDatatemp is { })
                            {
                                int valueT = strAreaDatatemp.Value<int>($"layer{i+1}");
                                if (value != valueT)
                                {
                                    //查询当前区域的车是不是都空闲  
                                    //取出区域值
                                    iftrue = true;
                                }
                            }
                        }

                        if (iftrue)
                        {
                            int faultCode1 = value;
                            int[] bits1 = new int[8];
                            for (int k = 0; k < 8; k++)
                            {
                                int mask = 1 << k;
                                bits1[k] = (faultCode1 & mask) != 0 ? 1 : 0;
                                if (bits1[k] == 1)
                                {
                                    string configArea = $"{i+1}层安全区";
                                    string area = $"Area{k+1}";
                                    var areaObj = com.GetDictValue(configArea);
                                    JObject data = JObject.Parse(areaObj);
                                    var areaValue = data[area] as JArray;

                                    List<int> fourAre = new List<int>();
                                    foreach (var item in areaValue)
                                    {
                                        fourAre.Add((int)item);
                                    }
                                    var x1 = fourAre[0];
                                    var x2 = fourAre[1];
                                    var y1 = fourAre[2];
                                    var y2 = fourAre[3];
                                    //取出当前层所有的车 
                                    var currentLayerVehicle = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(i+1);
                                    if (currentLayerVehicle.Count ==0)
                                    {
                                        break;
                                    }
                                    foreach (var itemVehicel in currentLayerVehicle)
                                    {
                                       var vehicleStatus = cGetInfo.GetDeviceInfo(itemVehicel.rms_id);
                                        if (vehicleStatus.MotionStatus != 0)
                                        {
                                            return;
                                        }

                                    }
                                    //给对应设备写值
                                    var deviceTT = await deviceRepository.GetDevice(callBackValue);
                                    var connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{deviceTT.Parameter.Value<string>("connection")}")) as IDeviceConnection;
                                    //Update KUn  4.0 入车完成  改到这  适配胡定聪
                                    //var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{deviceTT.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                    //               .Write(deviceTT.Id, await Factory.CreateDriverInstance(deviceTT.Driver, serviceProvider).EncodeOutput(Convert.ToInt32(callBackValue), value))
                                    //               .ContinueWith(t => t.Exception, cancellationToken);
                                    var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{deviceTT.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                                   .Write(deviceTT.Id, await Factory.CreateDriverInstance(deviceTT.Driver, serviceProvider).EncodeOutput(Convert.ToInt32(callBackValue), BitConverter.GetBytes(value)))
                                                   .ContinueWith(t => t.Exception, cancellationToken);

                                    if (exception != null)
                                    {
                                        await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                                            cancellationToken: cancellationToken);
                                        return;
                                    }
                                }
                            }
                        }
                                
                    }
                }
            }


        }
    }
}
