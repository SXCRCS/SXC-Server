using Kean.Domain.App.Commands;
using Kean.Domain.App.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.App.CommandHandlers
{
    /// <summary>
    /// 系统参数加载命令处理程序
    /// </summary>
    public sealed class LoadParamCommandHandler(
        IParamRepository paramRepository    // 参数仓库
    ) : CommandHandler<LoadParamCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(LoadParamCommand command, CancellationToken cancellationToken)
        {
            await paramRepository.LoadAll();
        }
    }
}
