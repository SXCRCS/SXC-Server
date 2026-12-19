using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices.JavaScript;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 后台线程初始化数据
    /// </summary>
    public sealed class InitDictDataRepCommandHandler(
        IServiceProvider serviceProvider,
        IDictDataRepRepository _dictDataRepRepository,
        IWcsDevieRepository devieRepository,
        CommonOption com,
        CGetInfo cGetInfo
    ) : CommandHandler<InitDictDataRepCommand>
    {
        /// <summary>
        /// 初始化sys_dict_data 数据库表 将表中的数据取出来放到内存里
        /// </summary>
        public override async Task Handle(InitDictDataRepCommand command, CancellationToken cancellationToken)
        {
            //顺序不能变
            await AddDeviceInfo();

            var _dictdata = await _dictDataRepRepository.GetDictionary();
            com._dictDataRep = _dictdata;

            await com.InitConnectRmsServer(serviceProvider);

        }
        /// <summary>
        /// 初始化 将 T_DEVICE_MAIN 里的四向车加载到内存里
        /// </summary>
        /// <returns></returns>
        public async Task AddDeviceInfo()
        {

            cGetInfo._DeviceInfo ??= new Dictionary<int, MDevice>();
            //初始化将数据加载到Base表
            var _wcsDevice = await devieRepository.GetWCSDeviceList();
            foreach (var item in _wcsDevice)
            {
                var devinfo = new MDevice
                {
                    DeviceIndex = item.DeviceId,
                    DeviceIndexNo = item.DeviceNo,
                    DeviceName = item.DeviceId.ToString(),
                    DeviceKind = 3,   // 3 = 四向车，AutoReceiveFourCommandHandler 按它解析
                    DeviceDisable = item.Enabled ? 0 : 1,
                    DeviceDriver = item.Driver,
                    Parameter = item.Parameter
                };
                //将内存值加到字典中
                if (cGetInfo._DeviceInfo.ContainsKey(devinfo.DeviceIndex) == false)
                {
                    cGetInfo._DeviceInfo.TryAdd(devinfo.DeviceIndex, devinfo);
                }
            }

        }
    }
}
