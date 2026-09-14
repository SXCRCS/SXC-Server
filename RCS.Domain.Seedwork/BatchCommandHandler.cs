using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 批量命令处理程序
    /// </summary>
    public sealed class BatchCommandHandler(ICommandBus commandBus, INotification notification) : CommandHandler<BatchCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(BatchCommand command, CancellationToken cancellationToken)
        {
            if (command.Commands?.Any() == true)
            {
                foreach (var item in command.Commands)
                {
                    await commandBus.Execute(item, cancellationToken);
                    if (notification.Count > 0)
                    {
                        break;
                    }
                }
            }
        }
    }
}
