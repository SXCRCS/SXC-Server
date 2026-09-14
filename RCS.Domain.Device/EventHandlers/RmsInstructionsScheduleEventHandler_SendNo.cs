using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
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
    public sealed class RmsInstructionsScheduleEventHandler_SendNo(
        ILogger<RmsInstructionsScheduleEventHandler_SendNo> logger, // 日志
         IRmsInstructionsRepository rmsInstructionsRepository
    ) : EventHandler<RmsInstructionsScheduleEvent>
    {
        /// <summary>
        /// 更新任务为已发送状态
        /// </summary>
        public override async Task Handle(RmsInstructionsScheduleEvent @event, CancellationToken cancellationToken)
        {
            if (@event != null && @event.EventName == "SendNo")
            {
                if (@event.intInstructionNoSend != 0 && @event.instr != null)
                {
                    //直行+直行发送成功 
                    // 2.当前任务发送成功的时候  给自己状态更新为 - 1   下一条小任务发送时候有执行 + 直行标识  不判断车运动和静止
                    await rmsInstructionsRepository.updateRmsSendinstructions_no_send(@event.instr, @event.intInstructionNoSend);
                }




            }
        }
    }
}
