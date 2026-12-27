using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 查询任务的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_WCS_GetByManageId(
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "GetByManageId")
            {
                @event.Respond(await wmsClient.GetTaskByManageId(@event.Data.ToString()));
            }
        }
    }
}
