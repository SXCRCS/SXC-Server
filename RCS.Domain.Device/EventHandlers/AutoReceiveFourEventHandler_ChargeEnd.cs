using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理扫码申请
    /// </summary>
    [EventHandlerIndex(40)]
    public sealed class AutoReceiveFourEventHandler_ChargeEnd(
        ILogger<AutoReceiveFourEventHandler_ChargeEnd> logger, // 日志
        IServiceProvider serviceProvider,
        CommonOption com,
        IRMSTaskRepository irmstaskRepository,
        AutoBettey autoBettey
    ) : EventHandler<AutoReceiveFourEvent>
    {
        /// <summary>
        /// 更新任务为已发送状态
        /// </summary>
        public override async Task Handle(AutoReceiveFourEvent @event, CancellationToken cancellationToken)
        {
            if (@event.EventName == "ChargeEnd" && @event !=null)
            {
                //大于等于95 就算满电了
                if (@event.BatteryStatus >=95 )
                {
                    if (@event.ChargeStatus ==1)
                    {
                        logger.LogInformation(1, "1AutoReceiveFourEventHandler_ChargeEnd****满电自动解除充电***车号****" + @event.intDevice.ToString());
                        var curCount = await irmstaskRepository.GetCurrentVehicleTask(@event.intDevice);
                        if (curCount.Count == 0)
                        {
                            //生成结束充电任务
                            string SeDevice1 = $"{180}{@event.Tier}";
                            var cell = @event.CurTotalH.cell_code;
                            var bean11 = new RMSTasks
                            {
                                Task_no = await com.GetRmsTaskNo(serviceProvider),
                                Relative_task_no = -1,
                                Start_Device = Convert.ToInt32(SeDevice1),
                                End_Device = Convert.ToInt32(SeDevice1),
                                Start_cell = cell,
                                Current_Cell = "0",
                                End_Cell = cell,
                                Rms_Id = @event.intDevice,
                                Rms_no = @event.intDevice,
                                pallet_barcode = @event.intDevice.ToString(),
                                status = 4,
                                origin_pallet_barcode = "-",
                                deal_flag = 0,
                                task_level = 0,
                                remark = "满电充电结束",
                                task_kind = 98,
                                br_back = 0,
                                create_time = DateTime.Now,
                                Start_Z = @event.Tier,
                                End_Z = @event.Tier,
                                Error_SplitStatus = 0
                            };
                            await autoBettey.CreateBetteyTaskAsync(bean11);

                            logger.LogInformation(1, "2AutoReceiveFourEventHandler_ChargeEnd****满电自动解除充电***车号****" + @event.intDevice.ToString());
                        }
                         
                    }

                    //FourChargeEvent.EventName = "ChargeEnd";
                    //FourChargeEvent.CurTotalH = CurTotalH;
                    //FourChargeEvent.FullBattery = devinfo.FullBattery;
                    //FourChargeEvent.BatteryStatus = devinfo.BatteryStatus;
                    //FourChargeEvent.Tier = devinfo.Tier;
                    //FourChargeEvent.ChargeStatus = devinfo.ChargeStatus;
                }
            }
        }
    }
}
