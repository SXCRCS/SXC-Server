using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 
    /// 删除模拟管理申请处理的IO_CONTROL 表
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_IOControlApplyStation(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "IOControlApplyStation")
            {
                try
                {
                    @event.Respond(await wmsClient.IOControlApplyStation(Convert.ToInt32(@event.Unique), @event.Data.ToString()));
                }
                catch (Exception ex)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.调用WCS接口失败, ex.Message,
                        cancellationToken: cancellationToken);
                }
            }
        }
    }
}
