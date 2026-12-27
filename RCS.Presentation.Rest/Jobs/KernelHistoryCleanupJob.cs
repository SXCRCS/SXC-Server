using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 历史清理作业（每天一次）：所有历史表（见 HistoryTable）里超过 Kernel:HistoryKeepDays 天的记录永久删除
    /// </summary>
    public class KernelHistoryCleanupJob(
        Application.Command.Interfaces.IKernelService kernelService // 内核命令服务
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            await kernelService.DeleteHistory();
        }
    }
}
