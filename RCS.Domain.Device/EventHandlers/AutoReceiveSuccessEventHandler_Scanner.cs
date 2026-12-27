using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Shared;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理扫码申请：和设备状态同一个事务，要么都写成要么都没写
    /// </summary>
    [EventHandlerIndex(40)]
    public sealed class AutoReceiveSuccessEventHandler_Scanner(
        ILogger<AutoReceiveSuccessEventHandler_Scanner> logger, // 日志
        IInterfaceService interfaceService                      // 接口域共享服务
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Device.Type == DeviceType.Scanner)
            {
                if (@event.Data.Value<byte?>("flag") == 1 && @event.Device.Data.Value<byte?>("flag") != 1)
                {
                    var trigger = new Trigger
                    {
                        Id = @event.Device.Parameter.Value<int>("trigger"),
                        Warehouse = @event.Device.Parameter.Value<int>("warehouse"),
                        Device = @event.Device.Parameter.Value<string>("conveyor"),
                        Parameter = @event.Data.DeepClone() as JObject,
                        Timestamp = DateTime.Now
                    };
                    await interfaceService.SyncOutput("WMS", "Apply", null, JsonHelper.Serialize(trigger), trigger);
                    logger.LogInformation(DomainParameter.LogEventId,
                        "收到读码器触发：设备【{Device}】，内容【{Parameter}】。",
                        @event.Device.Id,
                        @event.Data.ToString(Formatting.None));
                }
            }
        }
    }
}
