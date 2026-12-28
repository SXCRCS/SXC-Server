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
        ICommandBus commandBus,                 // 命令总线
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
                // 库里已经是这个状态的也要告诉内核：上次可能只改了库、内核没改到
                var changed = await cellCommonRepository.UpdateAsyncCellStatus(command.Id, 1, intCellStatus);
                if (kernelManual.IsRunning)
                {
                    var (done, _) = await KernelManualRoute.ExecuteOrNotify(kernelManual, commandBus, "SetCellGoods", null, command.Id, intCellStatus.ToString(),
                        command.Operator, nameof(command.Id), command.Id, cancellationToken);
                    if (!done) return;   // 内核没改到：库里一起撤销，页面回失败
                }
                logger.LogInformation(1, "前端界面修改货位状态:" + intCellStatus + "****货位****" + command.Id + (changed ? "" : "（库里没有变化）"));
                await socketConnection.Broadcast(command.Id, new JObject() { ["loaded"] = intCellStatus, ["state"] = "offline" });
            }
        }
    }
}
