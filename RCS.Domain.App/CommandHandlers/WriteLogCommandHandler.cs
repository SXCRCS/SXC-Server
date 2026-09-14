using Kean.Domain.App.Commands;
using Kean.Domain.App.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.App.CommandHandlers
{
    /// <summary>
    /// 写系统日志命令处理程序
    /// </summary>
    public sealed class WriteLogCommandHandler(
        ILogRepository logRepository    // 日志仓库
    ) : CommandHandler<WriteLogCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(WriteLogCommand command, CancellationToken cancellationToken)
        {
            await logRepository.Write(command.Time, command.Message, command.Identity, command.Ip, command.Request, command.Data);
        }
    }
}
