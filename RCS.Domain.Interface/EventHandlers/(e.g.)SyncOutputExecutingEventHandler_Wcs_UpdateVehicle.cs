using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0
    /// 安迈调切换模式原封反回去
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_UpdateVehicle(
          IWmsClient wmsClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "UpdateVehicle")
            {
                @event.Respond(await wmsClient.UpdateRemark(@event.Unique, @event.Message));
            }
        }
    }
}
