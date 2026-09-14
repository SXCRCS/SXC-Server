using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 接口用的取出申请的思路
    /// 同步输出命令执行时，处理向 WCS 获取申请的接口
    /// 接口测试2
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_ApplyQuery(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient    // wms 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "ApplyQuery")
            {
                try
                {
                    @event.Respond(await wmsClient.GetApply());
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
