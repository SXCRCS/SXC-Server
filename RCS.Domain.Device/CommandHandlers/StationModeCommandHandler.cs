using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// Update KUn 4.0 安迈对应站台模式切换WMS发起
    /// </summary>
    public sealed class StationModeCommandHandler(
        ILogger<StationModeCommandHandler> logger,   // 日志
        ICommandBus commandBus,                      // 命令总线
        IDictDataRepRepository dictDataRep,
        IConfiguration configuration
    ) : CommandHandler<StationModeCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(StationModeCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var modeStation = await dictDataRep.GetDictionaryValue(command.Device);
                if (modeStation is { })
                {
                    int mode = (Convert.ToInt32(modeStation) / 10) | (Convert.ToInt32(modeStation) % 10);
                    if (mode != Convert.ToInt32(command.Mode))
                    {
                        //操作sys_dict_data 
                        int valueL = command.Mode;
                        var updateRes = await dictDataRep.UpdateValue(valueL.ToString(), command.Device);
                        command.res = updateRes == 1 ? true : false;
                        logger.LogInformation(DomainParameter.LogEventId,
                                               $"切换站台模式{command.Mode}：设备【{{Device}}】。",
                                               command.Device);


                    }
                }
                else
                {
                    await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                            cancellationToken: cancellationToken);
                    command.res = false;

                }
                string whArea = configuration["whArea"];
                StationModesScheduleEvent sm = new StationModesScheduleEvent();
                sm.EventName = "UpdateInterface";
                sm.whArea = whArea;
                sm.stationNode = command.Device;
                sm.intOutModel = command.Mode;
                await commandBus.Trigger(sm, cancellationToken);
            }
        }
    }
}
