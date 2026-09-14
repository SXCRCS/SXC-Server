using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 更新任务终点
    /// </summary>
    public sealed class AutoUpdateInterfaceCommandHandler(
        ILogger<AutoUpdateInterfaceCommandHandler> logger,   // 日志
        ICommandBus commandBus,                             // 命令总线
        IInstructionRepository instructionRepository,       // 指令仓库
        IInterfaceService interfaceService
    ) : CommandHandler<AutoUpdateInterfaceCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoUpdateInterfaceCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
               var res = await instructionRepository.UpdateStateAndEnd(command.ID, command.send, command.strEnd);
                logger.LogInformation(2,$"申请选点更新1****任务号{command.ID}****更新终点位置****{command.strEnd}");
                command.res = res;
                if (!res)
                {
                    await commandBus.Notify(nameof(AutoUpdateInterfaceCommand), ErrorEnum.申请选点失败, command.res,
                                cancellationToken: cancellationToken);
                }
                else
                {
                    await interfaceService.SyncOutput("WCS", "IOControlApplyStation", command.GroupId.ToString(), null, command.strEnd.ToString());
                    logger.LogInformation(2, $"申请选点更新2****任务号{command.ID}****更新终点位置****{command.strEnd}");
                }
               
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
