using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 归档作业：已结束的四向车设备任务、作业、行走请求、作业状态消息、内核审计迁入各自的 _his 表；写库回执、行走意图、资源占用到期删除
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
            await kernelService.ArchiveFinished();
        }
    }
}
