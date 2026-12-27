using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 4.0 通过条码查询取出任务号
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_WCS_GetTaskByBarcode(
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "GetTaskByBarcode")
            {
                @event.Respond(await wmsClient.GetTaskByBarcode(@event.Data.ToString()));
            }
        }
    }
}
