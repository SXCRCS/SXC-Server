using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 
    /// 异常完成
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_ErrorComplete(
        IWmsClient wmsClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "ErrorComplete")
            {
                @event.Respond(await wmsClient.UpdateErrorComplete(Convert.ToInt32(@event.Unique), @event.Data.ToString()));
            }
        }
    }
}
