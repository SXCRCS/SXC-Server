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
    public sealed class RmsInstructionsScheduleEventHandler_UpNextStatus(
        ILogger<RmsInstructionsScheduleEventHandler_UpNextStatus> logger, // 日志
         IRmsInstructionsRepository rmsInstructionsRepository
    ) : EventHandler<RmsInstructionsScheduleEvent>
    {
        /// <summary>
        /// 更新任务为已发送状态
        /// </summary>
        public override async Task Handle(RmsInstructionsScheduleEvent @event, CancellationToken cancellationToken)
        {
            if (@event != null && @event.EventName == "ForwardAndForward")
            {
                //if (@event.ForwardAndForward)
                //{
                //    @event.instr.status = -1;
                //    @event.instr.remark = "ForwardAndForward";

                //    //直行+直行发送成功 
                //    // 2.当前任务发送成功的时候  给自己状态更新为 - 1   下一条小任务发送时候有执行 + 直行标识  不判断车运动和静止
                //    await rmsInstructionsRepository.updateRmsStatusSending(@event.instr);

                //}
                //else
                //{
                try
                {
                    if (@event.instr != null )
                    {
                        //修改语句  事件去触发   修改对应的小任务状态   小任务一条一条的
                        var re = await rmsInstructionsRepository.updateRmsStatusSending(@event.instr);
                        if (re)
                        {
                            logger.LogInformation(1, "RmsInstructionsSchedule****发送成功*****任务号****" + @event.instr.task_no + "****小任务号****" + @event.instr.instructions_no);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogInformation(1, "RmsInstructionsSchedule****发送异常****" + ex.StackTrace);
                }
               
               // }
            }
        }
    }
}
