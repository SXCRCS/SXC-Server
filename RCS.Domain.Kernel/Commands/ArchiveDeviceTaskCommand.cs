namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// 设备任务归档命令：把已结束超过宽限期的 device_task 行迁入 device_task_his，device_task 只留执行中的。
    /// 一次迁一批，Archived 等于批量时说明还有剩余，由调用方继续执行。
    /// </summary>
    public sealed class ArchiveDeviceTaskCommand : ICommand
    {
        /// <summary>本次迁移条数</summary>
        [Output]
        public int Archived { get; private set; }
    }
}
