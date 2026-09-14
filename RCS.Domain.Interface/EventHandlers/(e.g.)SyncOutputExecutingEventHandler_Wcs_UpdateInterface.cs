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
    /// 安迈调切换模式原封反回去
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_UpdateInterface(
        ICommandBus commandBus, // 命令总线
        IErpClient erpClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "UpdateInterface")
            {
                try
                {
                     await erpClient.UpdateStationModelReport(@event.Unique, @event.Data, @event.Message, @event.Timestamp);
                    //if (response is { })
                    //{
                    //    //记录到历史记录表
                    //    await commandBus.Notify(nameof(SyncOutputExecutingEventHandler_Wcs_ApplyIn), ErrorEnum.调用安迈接口失败, response,
                    //    cancellationToken: cancellationToken);
                    //}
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
