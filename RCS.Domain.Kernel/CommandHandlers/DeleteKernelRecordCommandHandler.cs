using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Repositories;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// 内核记录清理命令处理程序。写库结果不明时内核几秒内就会来查回执，留一分钟足够。
    /// 单独一个短事务，不和归档放在一起：删除期间内核写库要排队等。
    /// </summary>
    public sealed class DeleteKernelRecordCommandHandler(
        IKernelRuntimeRepository runtimeRepository, // 内核运行态仓库
        KernelOptions options                       // Kernel 配置（场地号）
    ) : CommandHandler<DeleteKernelRecordCommand>
    {
        /// <summary>结束后保留的时长</summary>
        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

        /// <summary>一次每张表最多删多少条</summary>
        public const int Batch = 200;

        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(DeleteKernelRecordCommand command, CancellationToken cancellationToken)
        {
            Output(nameof(command.Deleted), await runtimeRepository.DeleteFinishedAsync(options.SiteId, DateTime.UtcNow - Grace, Batch).ConfigureAwait(false));
        }
    }
}
