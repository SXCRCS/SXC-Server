namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// 内核记录清理命令：写库回执、已结束的行走意图、已释放的资源占用不留历史，超过宽限期的永久删除。
    /// 一次删一批，Deleted 不小于批量时说明可能还有剩余，由调用方继续执行。
    /// </summary>
    public sealed class DeleteKernelRecordCommand : ICommand
    {
        /// <summary>本次删除条数（三张表里最多的那一张）</summary>
        [Output]
        public int Deleted { get; private set; }
    }
}
