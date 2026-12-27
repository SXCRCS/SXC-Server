using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 
    /// upStatus  上报状态接口 3.3
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_upStatus(
        IWmsClient wmsClient,    // wms 接口
         IErpClient erpClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "upStatus")
            {
                @event.Respond(await erpClient.upStatus(@event.Unique, @event.Data, @event.Message, @event.Timestamp));
            }
        }
    }
}
