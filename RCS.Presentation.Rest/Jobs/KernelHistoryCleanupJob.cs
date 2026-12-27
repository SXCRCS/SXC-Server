using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 历史清理作业（每天一次）：内核历史表 kernel_job_his、move_request_his、outbox_msg_his、kernel_audit_his、device_task_his 里
    /// 超过 Kernel:HistoryKeepDays 天的记录永久删除。业务任务历史 rms_tasks_his 不在这里清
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
