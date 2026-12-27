using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0
    /// 取出非1任务等待的任务数量
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_WCS_GetTasksWhichWaiting(
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "GetTasksWhichWaiting")
            {
                @event.Respond(await wmsClient.GetTasksWhichWaiting());
            }
        }
    }
}
