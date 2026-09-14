using AutoMapper;
using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.Models;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输入命令完成时，记录日志
    /// </summary>
    public sealed class SyncInputExecutedEventHandler_Log(
        IMapper mapper,     // 模型映射
        IEventBus eventBus  // 事件总线
    ) : EventHandler<SyncInputExecutedEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncInputExecutedEvent @event, CancellationToken cancellationToken)
        {
            var protocol = mapper.Map<Protocol>(@event);
            protocol.Type = "Input";
            await eventBus.Publish("Interface.Log", protocol, cancellationToken);
        }
    }
}
