using Kean.Domain.Kernel.Enums;
using System;

namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// 内核记录清理命令，超期的永久删除。History 不给 = 不留历史的三种：写库回执、已结束的行走意图、已释放的资源占用，过了宽限期就删；
    /// 给了 = 清这一张历史表，Before 之前结束的删。
    /// 一次删一批，Deleted 不小于批量时说明可能还有剩余，由调用方继续执行。
    /// </summary>
    public sealed class DeleteKernelRecordCommand : ICommand
    {
        /// <summary>要清的历史表</summary>
        public HistoryTable? History { get; init; }

        /// <summary>历史表的截止时间（本地时间）。由调用方开始时算一次，各张表删到同一个时间</summary>
        public DateTime Before { get; init; }

        /// <summary>本次删除条数（不留历史的三张表取最多的那一张）</summary>
        [Output]
        public int Deleted { get; private set; }
    }
}
