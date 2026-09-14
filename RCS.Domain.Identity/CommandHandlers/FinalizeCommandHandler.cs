using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 终结命令处理程序
    /// </summary>
    public sealed class FinalizeCommandHandler(
        ICommandBus commandBus,                 // 命令总线
        ISessionRepository sessionRepository    // 会话仓库
    ) : CommandHandler<FinalizeCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(FinalizeCommand command, CancellationToken cancellationToken)
        {
            var session = await sessionRepository.LoadKeys();
            foreach (var item in session)
            {
                if (await sessionRepository.IsTimeout(item))
                {
                    await sessionRepository.RemoveSession(item);
                }
            }
            await commandBus.Trigger(new FinalizeSuccessEvent { Session = session }, cancellationToken);
        }
    }
}
