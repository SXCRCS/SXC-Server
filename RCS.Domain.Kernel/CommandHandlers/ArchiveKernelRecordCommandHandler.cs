using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Repositories;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// 内核记录归档命令处理程序。作业结束后内核还要关闭认领、结束最后一段行走请求，留一分钟宽限，避免迁走后又被插回来。
    /// </summary>
    public sealed class ArchiveKernelRecordCommandHandler(
        IKernelJobRepository jobRepository,     // 内核作业仓库
        IKernelAuditRepository auditRepository, // 内核审计仓库
        KernelOptions options                   // Kernel 配置（场地号）
    ) : CommandHandler<ArchiveKernelRecordCommand>
    {
        /// <summary>结束后保留在实时表的时长</summary>
        private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

        /// <summary>一次最多迁多少条，取小一点，锁表时间短</summary>
        public const int Batch = 200;

        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ArchiveKernelRecordCommand command, CancellationToken cancellationToken)
        {
            var before = DateTime.UtcNow - Grace;
            Output(nameof(command.Archived), await (command.Kind switch
            {
                KernelRecord.Audit => auditRepository.ArchiveAuditAsync(options.SiteId, before, Batch),
                KernelRecord.Outbox => jobRepository.ArchiveOutboxAsync(options.SiteId, before, Batch),
                KernelRecord.Job => jobRepository.ArchiveFinishedAsync(options.SiteId, before, Batch),
                _ => throw new ArgumentOutOfRangeException(nameof(command))
            }).ConfigureAwait(false));
        }
    }
}
