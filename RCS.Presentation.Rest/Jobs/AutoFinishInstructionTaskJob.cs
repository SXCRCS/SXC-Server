using Kean.Infrastructure.Hangfire;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 四向车小任务完成
    /// </summary>
    public class AutoFinishInstructionTaskJob(
        Application.Command.Interfaces.IDeviceService deviceService, // 设备命令服务
        ILogger<RmsInstructionsScheduleJob> logger
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            await deviceService.AutoFinishInstructionTask();
         
        }
    }
}
