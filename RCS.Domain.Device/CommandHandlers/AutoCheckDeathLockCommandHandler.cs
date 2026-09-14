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
    /// Kevin 获取T_DEVICE_TASK 表中四向车的任务插入到 rms_tasks
    /// </summary>
    public sealed class AutoCheckDeathLockCommandHandlermandHandler(
        ILogger<AutoCheckDeathLockCommandHandlermandHandler> logger,     // 日志
         PLogicAlgorithm pLogicAlgorithm
    ) : CommandHandler<AutoCheckDeathLockCommand>
    {

        /// <summary>
        /// 处理程序   
        /// 获取T_BASE_TASK表中的任务 
        /// 状态是sent的 四向车任务 
        /// 插入成功后  更新T_DEVICE_TASK  状态变成running
        /// 
        /// 1.自动换层和 2.自动充电
        /// </summary>

        public override async Task Handle(AutoCheckDeathLockCommand command, CancellationToken cancellationToken)
        {
            try
            {
                await pLogicAlgorithm.CheckDeathLock();
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "CheckDeathLock*****死锁代码异常:"+ex.Message);
            }
       
        }
    }
}
