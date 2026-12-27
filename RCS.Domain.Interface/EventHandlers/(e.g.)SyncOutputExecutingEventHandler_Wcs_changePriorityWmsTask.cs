using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 
    /// 删除模拟管理申请处理的IO_CONTROL 表
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_changePriorityWmsTask(
        IWmsClient wmsClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "changePriorityWmsTask")
            {
                @event.Respond(await wmsClient.changePriorityWmsTask(@event.Unique, @event.Data.ToString()));
            }
        }
    }
}
