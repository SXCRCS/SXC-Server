using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 总线通知处理程序
    /// </summary>
    public class NotificationEventHandler(INotification notification) : IEventHandler<NotificationEvent>
    {
        /*
         * 事件处理程序
         */
        public virtual Task Handle(NotificationEvent @event, CancellationToken cancellationToken)
        {
            notification.Add(@event);
            return Task.CompletedTask;
        }
    }
}
