using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动启停命令处理程序
    /// </summary>
    public sealed class ManualEnableRouteCommandHandler(
        ILogger<ManualEnableRouteCommandHandler> logger, // 日志
        ICommandBus commandBus,                     // 命令总线
        IDeviceRepository deviceRepository         // 设备仓库
    ) : CommandHandler<ManualEnableRouteCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualEnableRouteCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                //flag 是修改路径 可用不可用 
                if (command.flag ==1)
                {
                    if (Convert.ToInt32(command.Enabled) == 0)
                    {
                        await deviceRepository.DisableRoutes([command.ID], "route", command.Operator, null);
                    }
                    else if (Convert.ToInt32(command.Enabled) == 1)
                    {
                        await deviceRepository.EnableRoutes([command.ID], "route", command.Operator, null);
                    }
                    logger.LogInformation(1, "ManualEnableRouteCommandHandler****修改路径****{RouteID}*****路径状态{Enable}:", command.ID.ToString(),command.Enabled.ToString());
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
