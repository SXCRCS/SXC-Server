using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 加载任务的接口
    /// Update KUn 2.0 获取WMS任务 接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_WCS_ReportStatusQuery(
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "ReportStatusQuery")
            {
                @event.Respond(await wmsClient.GetTasksExceptZ());
            }
        }
    }
}
