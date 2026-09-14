using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 获取IO_CONTROL 任务  Hangfire
    /// </summary>
    public class AutoGetManageTaskJob(
        Application.Command.Interfaces.IDeviceService deviceService // 设备命令服务
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */

        [DisallowConcurrentExecution] //同一个任务，绝对不能同时跑两次，防止重复执行、数据错乱
        public async Task Execute()
        {
            await deviceService.AutoGetManageTask();
        }
    }
}
