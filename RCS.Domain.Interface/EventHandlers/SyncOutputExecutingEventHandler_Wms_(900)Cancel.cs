using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 反馈任务取消的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_Cancel(
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            
            if (@event.Scope == "WMS" && @event.Function == "Cancel")
            {
                @event.Respond(await wmsClient.CancelTask(int.Parse(@event.Unique), @event.Message));
            }
        }
    }
}
