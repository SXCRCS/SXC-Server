using AutoMapper;
using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.RemoteClients;
using Kean.Domain.Shared;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 
    /// 插入任务接口
    /// </summary>
    public sealed class SyncInputExecutingEventHandler_CreateTask(
            ICommandBus commandBus,     // 命令总线
            IWmsClient wmsClient
    ) : EventHandler<SyncInputExecutingEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncInputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "anmai" && @event.Function == "CreateTask")
            {
                try
                {
                    string jsonData = @event.Data.ToString().Trim();
                    string jsonMessage = @event.Message.ToString().Trim();
                    JObject jObj = JObject.Parse(jsonData);
                    JObject jMessage = JObject.Parse(jsonMessage);
                    //JObject jObj = JObject.Parse(JsonConvert.SerializeObject(@event.Data));
                    @event.Respond( await wmsClient.InsertAMTask(
                              Convert.ToInt32(jObj.Value<int>("type")),
                             1,
                             "CreateTask",
                             jMessage,
                             jObj.Value<DateTime>("timestamp")));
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
