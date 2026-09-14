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
    public sealed class AutoReceiveFourEventHandler_FourCurrentLocal(
        ILogger<AutoReceiveFourEventHandler_FourCurrentLocal> logger, // 日志
          IRmsInstructionsRepository rmsInstructionsRepository
    ) : EventHandler<AutoReceiveFourEvent>
    {
        /// <summary>
        /// 修改小任务当前位置
        /// </summary>
        public override async Task Handle(AutoReceiveFourEvent @event, CancellationToken cancellationToken)
        {
            if (@event.EventName == "FourCurrentLocal" && @event !=null)
            {
                if (@event.instr !=null && @event.instr.Count() !=0 && @event.CurTotalH !=null)
                {
                    //查询下小任务号有没
                    if (@event.instr.FirstOrDefault().instructions_no_send == @event.CommandID && @event.instr.FirstOrDefault().current_cell != @event.CurTotalH.cell_code)
                    {
                        await rmsInstructionsRepository.UpdateCurrentCell(@event.CommandID, @event.CurTotalH.cell_code);
                    }
                }

            }
        }
    }
}
