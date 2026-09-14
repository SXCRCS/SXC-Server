using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 修改货位状态
    /// </summary>
    public sealed class ManualDeleteRmsTaskCommandHandler(
        ILogger<ManualDeleteRmsTaskCommandHandler> logger,     // 日志
        ICellCommonRepository cellCommonRepository,
         ISocketConnection socketConnection,
         IRMSTaskRepository rMSTaskRepository
    ) : CommandHandler<ManualDeleteRmsTaskCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualDeleteRmsTaskCommand command, CancellationToken cancellationToken)
        {
            if (command != null)
            {
                if (command.id !=0)
                {
                    //&& task.Rms_Id != 0
                    var task = await rMSTaskRepository.GetRmsTaskByTaskNo(command.id);
                    if (task != null )
                    {
                        //修改更新900  删除  在清除锁
                        var re = await rMSTaskRepository.updateRmsStatusBayHand(command.id, 900);
                        if (re)
                        {
                            if (command.rmsNo.HasValue)
                            {
                                await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                                logger.LogInformation(1, "在四向车大任务界面手动清除车锁定***" + task.Rms_Id.ToString() + "完成任务***" + task.Task_no);
                            }
                           
                        }
                    }
                }


            }
        }
    }
}
