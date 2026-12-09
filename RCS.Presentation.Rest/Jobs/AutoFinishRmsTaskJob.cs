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
         ILogger<AutoFinishRmsTaskJob> logger,
        Domain.Shared.ILegacyJobGate gate   // shk：旧作业门控：Kernel:Mode = Active 时跳过本作业【迁移方案§2.3.12 E-3】
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            // shk：内核 Active 时面向车的旧作业不执行（不删作业、不改 Hangfire 注册，切回 Off / Shadow 即恢复）；判断在拿写任务门闩之前【迁移方案§2.3.12 E-3】
            if (gate.Skip(nameof(AutoFinishRmsTaskJob))) return;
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
