using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 修改货位状态
    /// </summary>
    public sealed class ManualUpdateChargeStationCommandHandler(
        ILogger<ManualUpdateChargeStationCommandHandler> logger,     // 日志
         ISocketConnection socketConnection,
         IWcsDevieRepository wcsDevieRepository
    ) : CommandHandler<ManualUpdateChargeStationCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualUpdateChargeStationCommand command, CancellationToken cancellationToken)
        {
            if (command != null)
            {
                int intCellStatus = 0;
                if (!command.cellStatus)
                {
                    intCellStatus = 1;
                }

                var re = await wcsDevieRepository.UpdateStateByID(command.Id, intCellStatus);
                if (re)
                {
                    logger.LogInformation(1, "前端界面修改充电站状态:" + intCellStatus + "****货位****" + command.Id);

                    if (!string.IsNullOrEmpty(command.Id))
                    {

                        await socketConnection.Broadcast(command.Id, new JObject() { ["state"] = "Idle", ["enabled"] = command.cellStatus });
                    }

                }
                
            }
        }
    }
}
