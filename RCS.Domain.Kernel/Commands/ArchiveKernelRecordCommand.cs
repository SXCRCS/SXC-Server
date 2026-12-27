namespace Kean.Domain.Kernel.Commands
{
    /// <summary>要归档的内核记录种类</summary>
    public enum KernelRecord
    {
        /// <summary>内核审计</summary>
        Audit,
        /// <summary>作业状态消息</summary>
        Outbox,
        /// <summary>作业和行走请求</summary>
        Job
    }

    /// <summary>
    /// 内核记录归档命令：把一类已结束超过宽限期的记录迁入 _his 表。一类一次提交，一类出错不影响别的。
    /// 一次迁一批，Archived 不小于批量时说明可能还有剩余，由调用方继续执行。
    /// </summary>
    public sealed class ArchiveKernelRecordCommand : ICommand
    {
        /// <summary>归档哪一类</summary>
        public KernelRecord Kind { get; init; }

        /// <summary>本次迁移条数</summary>
        [Output]
        public int Archived { get; private set; }
    }
}
