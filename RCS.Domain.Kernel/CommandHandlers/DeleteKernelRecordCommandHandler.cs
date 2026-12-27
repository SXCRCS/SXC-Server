using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Repositories;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// 内核记录清理命令处理程序。单独一个短事务，不和归档放在一起。
    /// </summary>
    public sealed class DeleteKernelRecordCommandHandler(
        IKernelRuntimeRepository runtimeRepository, // 内核运行态仓库
        KernelOptions options                       // Kernel 配置（场地号、历史保留天数）
    ) : CommandHandler<DeleteKernelRecordCommand>
    {
        /// <summary>结束后保留的时长</summary>
        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

        /// <summary>一次每张表最多删多少条</summary>
        public const int Batch = 200;

        /// <summary>历史表一次最多删多少条：没有时间索引的表每批都要从头找，批量取大一点少找几遍</summary>
        public const int HistoryBatch = 1000;

        /// <summary>历史表每条 SQL 限时（秒）：没有时间索引的表，没东西可删时要整表看一遍</summary>
        private const int HistoryTimeoutSeconds = 300;

        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(DeleteKernelRecordCommand command, CancellationToken cancellationToken)
        {
            if (command.History is { } table)
            {
                if (options.HistoryKeepDays <= 0) return;
                runtimeRepository.SetCommandTimeout(HistoryTimeoutSeconds);
                // 按整天算：同一次清理里各张表删到同一个时间
                var before = DateTime.UtcNow.Date.AddDays(-options.HistoryKeepDays);
                Output(nameof(command.Deleted), await runtimeRepository.DeleteHistoryAsync(table, options.SiteId, before, HistoryBatch).ConfigureAwait(false));
                return;
            }
            Output(nameof(command.Deleted), await runtimeRepository.DeleteFinishedAsync(options.SiteId, DateTime.UtcNow - Grace, Batch).ConfigureAwait(false));
        }
    }
}
