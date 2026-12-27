using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 
    /// 异常完成 备注信息
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_cheackBarcodeRemark(
        IWmsClient wmsClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "cheackBarcodeRemark")
            {
                @event.Respond(await wmsClient.cheackBarcodeRemark(Convert.ToInt32(@event.Unique), @event.Data.ToString()));
            }
        }
    }
}
