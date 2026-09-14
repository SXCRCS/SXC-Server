using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using Newtonsoft.Json.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0
    /// 接口查询异常完成
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wcs_InsertControlHis(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS" && @event.Function == "InsertControlHis")
            {
                try
                {
                    @event.Respond(await wmsClient.InsertIO_CONTROL_HIS(@event.Data as JObject));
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
