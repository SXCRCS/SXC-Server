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
        IInterfaceService interfaceService,
        IInstructionRepository instructionRepository,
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
                if (command.Number == 1)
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
                    return;
                }
                else if (command.Number == 2)
                {
                    var ioControl = await interfaceService.SyncOutput("WCS", "GetByManageId", null, null, command.Device) as JObject;
                    var taskGroup = ioControl.Value<int>("Id");
                    var group = await instructionRepository.GetInstructions(("Task", taskGroup));
                    if (group.Any(i => i.State == InstructionState.ReadyAm))
                    {
                        var next = group.First(i => i.Type == InstructionType.LanewayVirtual && i.State == InstructionState.ReadyAm);

                        if (next != null)
                        {
                            string endD2 = command.pointCode is not null && command.pointCode.Length >= 6
                         ? $"{int.Parse(command.pointCode[^2..]):D2}-{int.Parse(command.pointCode[^4..^2]):D2}-{int.Parse(command.pointCode[^6..^4]):D2}" : "";

                            var res = await instructionRepository.UpdateStateAndEnd(next.Id, InstructionState.Sent, endD2);
                            if (res)
                            {
                                await interfaceService.SyncOutput("WCS", "IOControlApplyStation", taskGroup.ToString(), null, endD2.ToString());

                            }
                            logger.LogInformation(2,$"申请选点反馈****更新成功**异常回调****任务号：{next.Id}***条码****{next.Barcode}****返回新终点***{command.pointCode}");
                        }
                    }
                    command.res = true;
                    return;
                }
                else
                {
                    await commandBus.Notify(command.ValidationResult,
                        cancellationToken: cancellationToken);
                }
            }
        }
    }
}
