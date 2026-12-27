using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 加载任务的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_ChangeLayer(
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "ChangeLayer")
            {
                //@event.Respond = (qqq) => { var res = qqq; };
                @event.Respond(await wmsClient.GetChangeLayerTasks(@event.Data.ToString()));
                 
            }
        }
    }
}
