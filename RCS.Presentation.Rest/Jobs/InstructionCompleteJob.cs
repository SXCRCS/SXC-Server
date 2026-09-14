using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 设备指令组完成作业
    /// </summary>
    public class InstructionCompleteJob(
        Application.Command.Interfaces.IDeviceService deviceService // 设备命令服务
    ) : IRecurringJob
    {
        /*
         * 实现 Kean.Infrastructure.Hangfire.IRecurringJob.Execute 方法
         */
        [DisallowConcurrentExecution]
        public async Task Execute()
        {
            await deviceService.CompleteInstruction();
        }
    }
}
