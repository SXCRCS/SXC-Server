using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 设备指令发送作业
    /// </summary>
    public class RmsTaskScheduleJob(
        Application.Command.Interfaces.IDeviceService deviceService // 设备命令服务
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
          //  await Task.Delay(500);
          //  await Task.Delay(500);
            await deviceService.RmsTaskSchedule();
        }
    }
}
