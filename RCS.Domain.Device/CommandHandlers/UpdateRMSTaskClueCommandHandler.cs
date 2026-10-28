using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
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
    /// 修改RMSTask的提示信息 2.0
    /// Update KUn 
    /// 增加版本号概念 保证事务一致性 和 规避死锁问题
    /// </summary>
    /// <param name="irmstaskRepository"></param>
    public sealed class UpdateRMSTaskClueCommandHandler(
        IRMSTaskRepository irmstaskRepository,
        GuidS guidS,
        ICommandBus commandBus
    ) : CommandHandler<UpdateRMSTaskClueCommand>
    {
        /// <summary>
        /// 终点这个方法不能加try catch   需要触发回滚重试的机制
        /// 注意：备注相同或库中已是目标备注时禁止 Notify，否则会回滚外层整批选车事务
        /// </summary>
        /// <param name="command"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public override async Task Handle(UpdateRMSTaskClueCommand command, CancellationToken cancellationToken)
        {
            if (command == null || command.task == null)
            {
                return;
            }
            if (!string.Equals(command.task.remark, command.clue))
            {
                var oriGuid = await irmstaskRepository.GetGuid(command.task);
                var newGuid = guidS.GenerateGuidWithoutHyphens();
                bool success = false;
                if (command.ErrorSplitStatus.HasValue && command.ErrorSplitStatus != 0)
                {
                    success = await irmstaskRepository.UpdateRmstaskRemarkAndError(command.task, oriGuid, newGuid, command.clue);
                }
                else
                {
                    success = await irmstaskRepository.UpdateRmstaskRemark(command.task, oriGuid, newGuid, command.clue);
                }

                if (!success)
                {
                    // 并发下可能已被写成目标备注，此时不能 Notify（会回滚外层选车）
                    var dbTask = await irmstaskRepository.GetRmsTaskByTaskNo(command.task.Task_no);
                    if (dbTask != null && string.Equals(dbTask.remark, command.clue))
                    {
                        return;
                    }

                    await commandBus.Notify(nameof(UpdateRMSTaskClueCommand), $"更新RMSTask提示信息异常{command.clue}", $"任务号:{command.task.Task_no}", cancellationToken: cancellationToken);
                    return;
                }
            }
            else
            {
                // 备注与目标相同，无需更新；原逻辑此处 Notify 会导致整批选车回滚
                return;
            }
        }
    }
}
