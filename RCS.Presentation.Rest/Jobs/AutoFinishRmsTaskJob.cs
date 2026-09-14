using Kean.Infrastructure.Hangfire;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 四向车小任务完成
    /// </summary>
    public class AutoFinishRmsTaskJob(
        Application.Command.Interfaces.IDeviceService deviceService, // 设备命令服务
         ILogger<AutoFinishRmsTaskJob> logger
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            //await deviceService.AutoFinishRmsTask();
            //Update KUn 109.0: 完成抢写任务锁；拿不到立即跳过，不堵发送
            //await deviceService.AutoFinishRmsTask();
            var entered = await WcsTaskWriteGate.TryEnterAsync(TimeSpan.FromSeconds(1));
            if (!entered)
            {
                logger.LogInformation(1, "Update KUn 109.0 AutoFinishRmsTaskJob****未拿到写任务锁，本轮跳过");
                return;
            }
            try
            {
                await deviceService.AutoFinishRmsTask();
            }
            finally
            {
                WcsTaskWriteGate.Exit();
            }
        }
    }
}
