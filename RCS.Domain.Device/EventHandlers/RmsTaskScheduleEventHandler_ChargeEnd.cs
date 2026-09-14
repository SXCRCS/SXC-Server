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
    public sealed class RmsTaskScheduleEventHandler_ChargeEnd(
        ILogger<RmsTaskScheduleEventHandler_ChargeEnd> logger, // 日志
         AutoBettey autoBettey,
            IRMSTaskRepository irmstaskRepository,
              IServiceProvider serviceProvider,
                CommonOption com
    ) : EventHandler<RmsTaskScheduleEvent>
    {
        /// <summary>
        /// 给充电位解锁
        /// </summary>
        public override async Task Handle(RmsTaskScheduleEvent @event, CancellationToken cancellationToken)
        {
            if (@event.EventName == "ChargeEndS" && @event != null)
            {
                logger.LogInformation(1, "1AutoReceiveFourEventHandler_ChargeEnd****选车触发充电结束DealTaskWithStatus_SelectRms***车号****" + @event.Vehicale.rms_id.ToString());
                var curCount = await irmstaskRepository.GetCurrentVehicleTask(@event.Vehicale.rms_id);
                var barring = curCount.Where(a=>a.task_kind ==98).Count();
                if (barring == 0)
                {
                    //z-x-y
                    var Tier = Convert.ToInt32(@event.CurrentCell.Substring(0, 2));
                    //生成结束充电任务
                    string SeDevice1 = $"{180}{Tier}";
                    var cell = @event.CurrentCell;
                    var bean11 = new RMSTasks
                    {
                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                        Relative_task_no = -1,
                        Start_Device = Convert.ToInt32(SeDevice1),
                        End_Device = Convert.ToInt32(SeDevice1),
                        Start_cell = cell,
                        Current_Cell = "0",
                        End_Cell = cell,
                        Rms_Id = @event.Vehicale.rms_id,
                        Rms_no = @event.Vehicale.rms_id,
                        pallet_barcode = @event.Vehicale.rms_id.ToString(),
                        status = 4,
                        origin_pallet_barcode = "-",
                        deal_flag = 0,
                        task_level = 0,
                        remark = "满电充电结束",
                        task_kind = 98,
                        br_back = 0,
                        create_time = DateTime.Now,
                        Start_Z = Tier,
                        End_Z = Tier,
                        Error_SplitStatus = 0
                    };
                    await autoBettey.CreateBetteyTaskAsync(bean11);

                    logger.LogInformation(1, "2AutoReceiveFourEventHandler_ChargeEnd****满电自动解除充电***车号****" + @event.Vehicale.rms_id.ToString());
                }




            }
        }
    }
}
