using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Infrastructure.Database.Repository.Default.Entities;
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
    public sealed class RmsTaskScheduleEventHandler_Status(
        ILogger<RmsTaskScheduleEventHandler_Status> logger, // 日志
        ICellCommonRepository cellCommonRepository,
        CommonOption com
    ) : EventHandler<RmsTaskScheduleEvent>
    {
        /// <summary>
        /// 给充电位解锁
        /// </summary>
        public override async Task Handle(RmsTaskScheduleEvent @event, CancellationToken cancellationToken)
        {
            if (@event != null && @event.EventName == "ChargeLockedClear")
            {
                string charge = com.GetDictValue("AllChargingPositions") ?? "None";
                if (@event.task.task_kind == 99 && charge.Contains(@event.task.End_Cell))
                {
                   // await wcsDevieRepository.UpdateState(@event.task.End_Cell, @event.UpdateStatus);
                    await cellCommonRepository.UpdateAsyncCellStatus(@event.task.End_Cell, 1,0);
                    logger.LogInformation(1, "RmsTaskScheduleEventHandler_Status****充电位置解锁****任务号****"+ @event.task.Task_no.ToString());
                }
            }
        }
    }
}
