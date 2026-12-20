using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Repositories;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// 设备任务归档命令处理程序。结束后留一分钟宽限：执行器收尾时可能再写一次同一行，宽限期内不迁，避免迁走后被重新插入。
    /// </summary>
    public sealed class ArchiveDeviceTaskCommandHandler(
        IDeviceTaskRepository deviceTaskRepository // 设备任务仓库
    ) : CommandHandler<ArchiveDeviceTaskCommand>
    {
        /// <summary>结束后保留在实时表的时长</summary>
        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

        /// <summary>一次迁移的最大条数（IN 参数个数受 SqlServer 2100 上限约束）</summary>
        public const int Batch = 500;

        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ArchiveDeviceTaskCommand command, CancellationToken cancellationToken)
        {
            var archived = await deviceTaskRepository.ArchiveFinishedAsync(DateTime.UtcNow - Grace, Batch).ConfigureAwait(false);
            Output(nameof(command.Archived), archived);
        }
    }
}
