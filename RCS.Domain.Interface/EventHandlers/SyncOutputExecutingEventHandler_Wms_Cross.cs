using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 查询任务的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_Cross(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient,    // WMS 接口
          ILogger<SyncOutputExecutingEventHandler_Wms_Cross> _logger
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "Cross")
            {
                try
                {
                    @event.Respond(await wmsClient.GetCrossTask(@event.Data.ToString()));
                    _logger.LogInformation(1, "SyncOutputExecutingEventHandler_Wms_Cross****跨层充电"+ @event.Data.ToString());
                }
                catch (Exception ex)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.调用WMS接口失败, ex.Message,
                        cancellationToken: cancellationToken);
                }
            }
        }
    }
}
