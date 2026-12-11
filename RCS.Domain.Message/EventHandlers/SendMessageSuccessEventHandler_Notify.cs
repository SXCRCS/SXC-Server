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
            // 异步并发取各目标用户的连接（不再 .Result 同步阻塞）；会话未绑定消息连接时 Redis 返回空值，过滤掉并去重
            var groups = await Task.WhenAll(@event.Targets.Select(messageRepository.GetConnections));
            var connectionIds = groups
                .SelectMany(g => g ?? Enumerable.Empty<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();
            if (connectionIds.Count > 0)
            {
                await socketConnection.Notify(connectionIds);
            }
        }
    }
}
