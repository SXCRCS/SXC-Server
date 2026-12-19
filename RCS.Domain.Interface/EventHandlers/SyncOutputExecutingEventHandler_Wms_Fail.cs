using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 反馈任务做不下去的原因的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_Fail(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "Fail")
            {
                try
                {
                    await wmsClient.FailTask(int.Parse(@event.Unique), @event.Data.ToString());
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
