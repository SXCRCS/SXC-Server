using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0
    /// 分发的思路  这时候才真开始调用安迈接口  这是调用3.1的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_ApplyUpdate(
        ICommandBus commandBus, // 命令总线
        IErpClient erpClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "ApplyUpdate")
            {
                try
                {
                    //如果返回的不是 null  就任务是异常 
                    var response = await erpClient.ApplyUpdate(@event.Unique, @event.Data, @event.Message, @event.Timestamp);
                    if (!string.IsNullOrWhiteSpace(response)&& response.ToString().Length>1)
                    {
                        await commandBus.Notify(nameof(SyncOutputExecutingEventHandler_Wcs_ApplyUpdate), ErrorEnum.调用安迈接口失败, response,
                        cancellationToken: cancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.调用安迈接口失败, ex.Message,
                        cancellationToken: cancellationToken);
                }
            }
        }
    }
}
