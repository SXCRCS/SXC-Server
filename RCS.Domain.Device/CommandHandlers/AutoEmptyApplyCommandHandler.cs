using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Utilities;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Asn1.Crmf;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// Kevin 获取T_DEVICE_TASK 表中四向车的任务插入到 rms_tasks
    /// </summary>
    public sealed class AutoEmptyApplyCommandHandler(
        ILogger<AutoEmptyApplyCommandHandler> logger,     // 日志
        IDeviceRepository deviceRepository,
        IInterfaceService interfaceService
    ) : CommandHandler<AutoEmptyApplyCommand>
    {

        /// <summary>
        /// 处理程序   
        /// 空托盘向管理申请 12119 
        /// </summary>

        public override async Task Handle(AutoEmptyApplyCommand command, CancellationToken cancellationToken)
        {
            //判断 12118 和 12119 需要空托盘不 
            // 不主动读开关了  从数据库里取 
            //判断 .3 – 允许放货 RCS    .0当前位置没货
            //.4允许申请空托
            // 1. 配置需要检查的设备ID（后续新增设备直接在此添加）
            var targetDeviceIds = new List<string> { "12108"};
            //var targetDeviceIds = new List<string> { "12115" };

            // 2. 获取目标设备
            var devices = (await deviceRepository.GetDevices(DeviceType.Conveyor))
                .Where(d => targetDeviceIds.Contains(d.Id))
                .ToList();

            // 3. 处理每个设备
            foreach (var device in devices)
            {
                // 解析sensor信息
                if (!int.TryParse(device.Data.Value<string>("sensor"), out int faultCode))
                {
                    logger.LogWarning("设备[{DeviceId}]的sensor值解析失败", device.Id);
                    continue;
                }

                // 转换为bit数组
                int[] bits = new int[8];
                for (int i = 0; i < 8; i++)
                {
                    bits[i] = (faultCode & (1 << i)) != 0 ? 1 : 0;
                }
                int[] bits1 = new int[8];

                // 检查触发条件（可根据需要修改）
                if (bits.Length >= 4 && bits[4] == 1 && bits[0] == 0)
                {

                    string strApplyID = string.Empty;
                    //if (Convert.ToInt32(device.Id) == 12106)
                    //{
                    //    strApplyID = "12119";
                    //}else  if(Convert.ToInt32(device.Id) == 12117)
                    //{
                    //    strApplyID = "12118";
                    //}
                    if (Convert.ToInt32(device.Id) == 12108)
                    {
                        strApplyID = "12106";
                    }
                   


                    if (!string.IsNullOrEmpty(strApplyID))
                    {
                        //IO_Control 中没这个任务在查 
                        var IOControlMessage = await interfaceService.SyncOutput("WMS", "ApplyCount", null, null, strApplyID) ;
                        ////取值为空 设置为3  管理把这任务删了这种
                        //var task_kind = IOControlMessage?.Value<int>("Type") ?? 3;
                        if (IOControlMessage == null || Convert.ToInt32(IOControlMessage) == 0)
                        {
                            var ApplyCount  = await interfaceService.SyncOutput("WMS", "ApplyCountInsert", null, null, strApplyID) ;

                            if (ApplyCount == null || Convert.ToInt32(ApplyCount) == 0)
                            {
                                //ApplyCountInsert

                                // 写申请
                                var trigger = new Trigger
                                {
                                    Id = 2,
                                    Warehouse = 1,
                                    Device = strApplyID,
                                    Parameter = new JObject(), // 空对象
                                    Timestamp = DateTime.Now
                                };
                                await interfaceService.SyncOutput("WMS", "Apply", null, JsonHelper.Serialize(trigger), trigger);

                                logger.LogInformation(DomainParameter.LogEventId,
                                    "收到读码器触发：设备【{Device}】，内容【{TriggerId}】。",
                                    strApplyID, 2);

                            }
                       
                        }
                    }
                  
                }
            }
















        }
    }
}
