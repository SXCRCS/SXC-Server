using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 自动换层
    /// </summary>
    public class AutoChangeLayerTaskJob(
        Application.Command.Interfaces.IDeviceService deviceService // 设备命令服务
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]

        public async Task Execute()
        {
           // await Task.Delay(500);
            await deviceService.TaskAutoChangeLayerTask();
        }
    }
}
