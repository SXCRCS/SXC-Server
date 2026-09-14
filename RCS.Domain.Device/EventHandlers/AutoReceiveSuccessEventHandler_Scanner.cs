using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理扫码申请
    /// </summary>
    [EventHandlerIndex(40)]
    public sealed class AutoReceiveSuccessEventHandler_Scanner(
        ILogger<AutoReceiveSuccessEventHandler_Scanner> logger, // 日志
        IEventBus eventBus                                      // 事件总线
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// Update KUn 3.0  增加接口逻辑   requestTaskType = @event.Device.Parameter.Value<int?>("triggerT") ?? 0, 新增
        /// 接口测试新增 1
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Device.Type == DeviceType.Scanner)
            {
                if (@event.Data.Value<byte?>("flag") == 1 && @event.Device.Data.Value<byte?>("flag") != 1)
                {
                    await eventBus.Publish("Device.Trigger", new Trigger
                    {
                        Id = @event.Device.Parameter.Value<int>("trigger"),
                        requestTaskType = @event.Device.Parameter.Value<int?>("triggerT") ?? 0,
                        Warehouse = @event.Device.Parameter.Value<int>("warehouse"),
                        Device = @event.Device.Parameter.Value<string>("conveyor"),
                        Parameter = @event.Data.DeepClone() as JObject,
                        Timestamp = DateTime.Now
                    }, cancellationToken);
                    logger.LogInformation(DomainParameter.LogEventId,
                        "收到读码器触发：设备【{Device}】，内容【{Parameter}】。",
                        @event.Device.Id,
                        @event.Data.ToString(Formatting.None));
                }
            }
        }
    }
}
