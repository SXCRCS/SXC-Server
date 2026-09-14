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
        /// 初始化 将WCS_DEVICE表中的数据加载到内存里
        /// </summary>
        /// <returns></returns>
        public async Task AddDeviceInfo()
        {

            cGetInfo._DeviceInfo ??= new Dictionary<int, MDevice>();
            //初始化将数据加载到Base表
            var _wcsDevice = await devieRepository.GetWCSDeviceList();
            foreach (var item in _wcsDevice)
            {
                MDevice devinfo = new MDevice();

                //DeviceId
                //if (item.DeviceId is  null)
                //{
                //    devinfo.DeviceIndex = 0;
                //}
                //else
                //{
                //    //int? 可空   转int 非可空
                //    devinfo.DeviceIndex = (int)item.DeviceId;
                //}
              
                devinfo.DeviceIndex = item.DeviceId;

                //DeviceNo
                //if (item.DeviceNo == null)
                //{
                //    devinfo.DeviceIndexNo = 0;
                //}
                //else
                //{
                //    devinfo.DeviceIndexNo = (int)item.DeviceNo;
                //}
                devinfo.DeviceIndexNo = item.DeviceNo;
                //device_name
                if (item.device_name is null)
                {
                    devinfo.DeviceName = null;
                }
                else
                {
                    devinfo.DeviceName = item.device_name;
                }
                //设备类型
                devinfo.DeviceKind = item.device_kind;
                //plc_write_address
                if (item.plc_write_address is null)
                {
                    devinfo.Dbw2Address = -1;
                }
                else
                {
                    devinfo.Dbw2Address = (int)item.plc_write_address;
                }

                //wcs_write_address
                if (item.wcs_write_address is null )
                {
                    devinfo.Dbw1Address = -1;
                }
                else
                {
                    devinfo.Dbw1Address = (int)item.wcs_write_address;
                }

                //plc_write_length
                if (item.plc_write_length is null)
                {
                    devinfo.Dbw2Getlength =0;
                }
                else
                {
                    devinfo.Dbw2Getlength = (int)item.plc_write_length;
                }
                //wcs_write_length
                if (item.wcs_write_length is null)
                {
                    devinfo.Dbw1SendLength = 0;
                }
                else
                {
                    devinfo.Dbw1SendLength = (int)item.wcs_write_length;
                }
                //plc_write_db_no
                if (item.plc_write_db_no is null)
                {
                    devinfo.Plc_write_db_no = "DB2";
                }
                else
                {
                    devinfo.Plc_write_db_no = item.plc_write_db_no;
                }
                //wcs_write_db_no
                if (item.wcs_write_db_no is null)
                {
                    devinfo.Wcs_write_db_no = "DB1";
                }
                else
                {
                    devinfo.Wcs_write_db_no = item.wcs_write_db_no;
                }
                //key_device
                if (item.key_device is null)
                {
                    devinfo.IfKeyDevice = 0;
                }
                else
                {
                    devinfo.IfKeyDevice = (int)item.key_device;
                }
                //read_subscription
                if (item.read_subscription is null)
                {
                    devinfo.ReadSubscription = "0";
                }
                else
                {
                    devinfo.ReadSubscription = item.read_subscription;
                }
                //comm_type
                if (item.comm_type is null)
                {
                    devinfo.CommType = null;
                }
                else
                {
                    devinfo.CommType = item.comm_type;
                }
                //double_fork
                if (item.double_fork is null)
                {
                    devinfo.DoubleFork = 0;
                }
                else
                {
                    devinfo.DoubleFork = (int)item.double_fork;
                }
                //have_goods
                if (item.have_goods is null)
                {
                    devinfo.LogicHaveGoods = false;
                }
                else
                {
                    devinfo.LogicHaveGoods = Convert.ToInt32(item.have_goods) > 0 ? true : false;
                }
                //error_task_no
                if (item.error_task_no is null)
                {
                    devinfo.ErrorTaskNo = 0;
                }
                else
                {
                    devinfo.ErrorTaskNo = (int)item.error_task_no;
                }
                //max_send_count
                if (item.max_send_count is null)
                {
                    devinfo.MaxSendCount = 0;
                }
                else
                {
                    devinfo.MaxSendCount = (int)item.max_send_count;
                }
                //send_interval
                if (item.send_interval is null)
                {
                    devinfo.SendInterval = 0;
                }
                else
                {
                    devinfo.SendInterval = (int)item.send_interval;
                }
                //local_ip
                if (item.local_ip is null)
                {
                    devinfo.LocalIP = "";
                }
                else
                {
                    devinfo.LocalIP = item.local_ip;
                }
                //local_port
                if (item.local_port is null)
                {
                    devinfo.LocalPort = "0";
                }
                else
                {
                    devinfo.LocalPort = item.local_port;
                }
                //remote_ip
                if (item.remote_ip is null)
                {
                    devinfo.RemoteIP = "";
                }
                else
                {
                    devinfo.RemoteIP= item.remote_ip;
                }
                //remote_port
                if (item.remote_port is null)
                {
                    devinfo.RemotePort ="0";
                }
                else
                {
                    devinfo.RemotePort=item.remote_port;
                }
                //connection_setting
                if (item.connection_setting is null)
                {
                    devinfo.S7Connection = "S7:[S7 connection_1]";
                }
                else
                {
                    devinfo.S7Connection = item.connection_setting;
                }
                //device_status
                //BeDetected1
                if (item.BeDetected1 is  null)
                {
                    devinfo.BeDetected1 = "";
                }
                else
                {
                    devinfo.BeDetected1 = item.BeDetected1;
                }
                //BeDetected2
                if (item.BeDetected2 is null)
                {
                    devinfo.BeDetected2 = "";
                }
                else
                {
                    devinfo.BeDetected2 = item.BeDetected2;
                }
                //BeDetected3
                if (item.BeDetected3 is null)
                {
                    devinfo.BeDetected3 = "";
                }
                else
                {
                    devinfo.BeDetected3 = item.BeDetected3;
                }
                //BeDetected4
                if (item.BeDetected4 is null)
                {
                    devinfo.BeDetected4 = "";
                }
                else
                {
                    devinfo.BeDetected4 = item.BeDetected4;
                }
                //DEVICE_PARAMS
                if (item.DEVICE_PARAMS is null)
                {
                    devinfo.DeviceParams = "";
                }
                else
                {
                    devinfo.DeviceParams = item.DEVICE_PARAMS;
                }
                //DEVICE_ROUTES
                if (item.Routes is null)
                {
                    devinfo.DeviceRoutes = "";
                }
                else
                {
                    devinfo.DeviceRoutes = item.Routes;
                }
                //DEVCE_DISABLE
                if (item.DEVCE_DISABLE is null)
                {
                    devinfo.DeviceDisable = 0;
                }
                else
                {
                    devinfo.DeviceDisable = Convert.ToInt32(item.DEVCE_DISABLE);
                }
                //DEVICE_TYPE
                if (item.DEVICE_TYPE is null)
                {
                    devinfo.DeviceType ="";
                }
                else
                {
                    devinfo.DeviceType = item.DEVICE_TYPE;
                }
                //DeviceDriver
                devinfo.DeviceDriver = item.Driver;

                devinfo.Parameter = item.Parameter ;
                //将内存值加到字典中
                if (cGetInfo._DeviceInfo.ContainsKey(devinfo.DeviceIndex) == false)
                {
                    cGetInfo._DeviceInfo.TryAdd(devinfo.DeviceIndex, devinfo);
                }
            }

        }
    }
}
