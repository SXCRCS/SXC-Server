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
    public sealed class SyncOutputExecutingEventHandler_Wcs_UpdateVehicle(
        ICommandBus commandBus, // 命令总线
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
                try
                {
                    @event.Respond(await wmsClient.UpdateRemark(@event.Unique, @event.Message));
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
