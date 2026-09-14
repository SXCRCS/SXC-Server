using Kean.Domain.Message.Connections;
using Kean.Domain.Message.Events;
using Kean.Domain.Message.Repositories;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Message.EventHandlers
{
    /// <summary>
    /// 发送消息成功时，通知目标客户端
    /// </summary>
    public sealed class SendMessageSuccessEventHandler_Notify(
        IMessageRepository messageRepository,   // 连接仓库
        ISocketConnection socketConnection      // 消息连接
    ) : EventHandler<SendMessageSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SendMessageSuccessEvent @event, CancellationToken cancellationToken)
        {
            var connectionIds = @event.Targets
                .Select(i => messageRepository.GetConnections(i))
                .SelectMany(t => t.Result);
            if (connectionIds.Any())
            {
                await socketConnection.Notify(connectionIds);
            }
        }
    }
}
