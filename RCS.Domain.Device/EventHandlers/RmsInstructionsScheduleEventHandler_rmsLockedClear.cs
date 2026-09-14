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
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理扫码申请
    /// </summary>
    [EventHandlerIndex(40)]
    public sealed class RmsInstructionsScheduleEventHandler_rmsLockedClear(
        ILogger<RmsInstructionsScheduleEventHandler_rmsLockedClear> logger, // 日志
           ICellCommonRepository cellCommonRepository
    ) : EventHandler<RmsInstructionsScheduleEvent>
    {
        /// <summary>
        /// 发送前清除重复锁
        /// </summary>
        public override async Task Handle(RmsInstructionsScheduleEvent @event, CancellationToken cancellationToken)
        {
            if (@event != null && @event.EventName =="LockedClear")
            {

                if (@event.intInstructionNoSend != 0 && @event.instr != null)
                {
                  //await cellCommonRepository.UpdateRunStatusRmsCurrentCarExceptWillLocked(@event.DeviceNo, @event.current_cell, @event.willLockCell);
                }
            }
        }
    }
}
