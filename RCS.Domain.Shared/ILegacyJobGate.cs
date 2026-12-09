namespace Kean.Domain.Shared
{
    /// <summary>
    /// shk：旧调度作业门控（跨领域共享接口，由内核领域实现）：Kernel:Mode = Active 时，面向车的旧 Hangfire 作业在入口跳过；
    /// shk：作用逻辑：不删作业、不改 Hangfire 注册，切回 Off / Shadow 立即恢复旧行为（便于回退）；宿主层只认本接口，不直接依赖内核【迁移方案§2.3.12 E-3 / §3.5】
    /// </summary>
    public interface ILegacyJobGate
    {
        /// <summary>
        /// shk：本轮是否跳过该作业（作业名 = 作业类名，如 RmsTaskScheduleJob）
        /// </summary>
        bool Skip(string jobName);
    }
}
