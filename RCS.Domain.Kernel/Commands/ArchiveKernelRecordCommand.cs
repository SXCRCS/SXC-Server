namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// 内核记录归档命令：把已结束超过宽限期的作业、行走请求、作业状态消息、内核审计迁入各自的 _his 表。
    /// 一次迁一批，Archived 不小于批量时说明可能还有剩余，由调用方继续执行。
    /// </summary>
    public sealed class ArchiveKernelRecordCommand : ICommand
    {
        /// <summary>本次迁移条数（几类记录里最多的那一类）</summary>
        [Output]
        public int Archived { get; private set; }
    }
}
