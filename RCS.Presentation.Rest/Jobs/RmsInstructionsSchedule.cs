using Kean.Infrastructure.Hangfire;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 设备指令发送作业
    /// </summary>
    public class RmsInstructionsScheduleJob(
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
            //await Task.Delay(500);
            //await deviceService.RmsInstructionsSchedule();
            //await Task.Delay(500);
            //Update KUn 109.0: 发送优先抢写任务锁（超时较短等待），与 AutoFinishRmsTask 互斥
            //await deviceService.RmsInstructionsSchedule();
            var entered = await WcsTaskWriteGate.TryEnterAsync(TimeSpan.FromSeconds(5));
            if (!entered)
            {
                logger.LogInformation(1, "Update KUn 109.0 RmsInstructionsScheduleJob****未拿到写任务锁，本轮跳过");
                return;
            }
            try
            {
                await deviceService.RmsInstructionsSchedule();
            }
            finally
            {
                WcsTaskWriteGate.Exit();
            }
        }
    }
}
