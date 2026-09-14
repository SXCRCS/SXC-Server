using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Asn1.Crmf;
using System;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理扫码申请
    /// </summary>
    [EventHandlerIndex(40)]
    public sealed class StationModesScheduleEventHandler_UpdateInterface(
        ILogger<StationModesScheduleEventHandler_UpdateInterface> logger, // 日志
        IInterfaceService interfaceService
    ) : EventHandler<StationModesScheduleEvent>
    {
        /// <summary>
        /// 更新任务为已发送状态
        /// </summary>
        public override async Task Handle(StationModesScheduleEvent @event, CancellationToken cancellationToken)
        {
            if (@event != null && @event.EventName == "UpdateInterface")
            {
                if (@event.whArea is { } )
                {
                    try
                    {
                       
                        var count = await interfaceService.SyncOutput("WCS", "UpdateInterface", @event.whArea, @event.stationNode, @event.intOutModel);
                    }
                    catch (Exception ex)
                    {

                        throw;
                    }
                            
                }
            }
        }
    }
}
