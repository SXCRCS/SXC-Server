using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using Newtonsoft.Json.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// 同步输出命令执行时，处理向 WMS 查询任务的接口
    /// </summary>
    public sealed class SyncOutputExecutingEventHandler_Wms_InsertCross(
        ICommandBus commandBus, // 命令总线
        IWmsClient wmsClient    // WMS 接口
    ) : EventHandler<SyncOutputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WMS" && @event.Function == "InsertCross")
            {
                try
                {
               
                    var data = @event.Data as JObject;
                    //var a =  data["id"]?.Value<int>();
                    await wmsClient.InsertTask(
                        data.Value<int>("id"),
                        data.Value<int>("Warehouse"),
                        data.Value<string>("Device"),
                        data,
                        data.Value<DateTime>("Timestamp"));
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
