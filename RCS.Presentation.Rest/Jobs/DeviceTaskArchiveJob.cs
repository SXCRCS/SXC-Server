using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 设备任务归档作业：已结束的四向车设备任务从 device_task 迁入 device_task_his
    /// </summary>
    public class DeviceTaskArchiveJob(
        Application.Command.Interfaces.IKernelService kernelService // 内核命令服务
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            await kernelService.ArchiveDeviceTasks();
        }
    }
}
