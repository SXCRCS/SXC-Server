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
    public sealed class ManualUpdateCellStatusCommandHandler(
        ILogger<ManualUpdateCellStatusCommandHandler> logger,     // 日志
        ICellCommonRepository cellCommonRepository,
        ISocketConnection socketConnection,
        IKernelManualPort kernelManual
    ) : CommandHandler<ManualUpdateCellStatusCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualUpdateCellStatusCommand command, CancellationToken cancellationToken)
        {
            if (command != null)
            {
                int intCellStatus = 0;
                if (command.cellStatus)
                {
                    intCellStatus = 1;
                }
                var re = await cellCommonRepository.UpdateAsyncCellStatus(command.Id, 1, intCellStatus);
                if (re)
                {
                    logger.LogInformation(1, "前端界面修改货位状态:" + intCellStatus + "****货位****" + command.Id);
                    if (!string.IsNullOrEmpty(command.Id))
                    {

                        await socketConnection.Broadcast(command.Id, new JObject() { ["loaded"] = intCellStatus, ["state"] = "offline" });
                        if (kernelManual.IsRunning)
                        {
                            var (done, msg) = await kernelManual.Execute("SetCellGoods", null, command.Id, intCellStatus.ToString(), "manual");
                            if (!done)
                                logger.LogWarning(1, "同步货位有货态到内核未生效（货位 {Cell}，状态 {Status}）：{Message}", command.Id, intCellStatus, msg);
                        }
                    }
                }
                else
                {
                    logger.LogInformation(1, "前端界面修改货位状态失败:" + intCellStatus + "****货位****" + command.Id);
                }

            }
        }
    }
}
