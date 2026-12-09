using Kean.Infrastructure.Hangfire;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Jobs
{
    /// <summary>
    /// 设备指令发送作业
    /// </summary>
    public class RmsTaskScheduleJob(
        Application.Command.Interfaces.IDeviceService deviceService, // 设备命令服务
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
            if (gate.Skip(nameof(RmsTaskScheduleJob))) return;
          //  await Task.Delay(500);
          //  await Task.Delay(500);
            await deviceService.RmsTaskSchedule();
        }
    }
}
