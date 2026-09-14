using Kean.Domain.App.Commands;
using Kean.Domain.App.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.App.CommandHandlers
{
    /// <summary>
    /// 黑名单加载命令处理程序
    /// </summary>
    public sealed class LoadBlacklistCommandHandler(
        ISecurityRepository securityRepository  // 安全性仓库
    ) : CommandHandler<LoadBlacklistCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoadBlacklistCommand command, CancellationToken cancellationToken)
        {
            await securityRepository.LoadBlacklist();
        }
    }
}
