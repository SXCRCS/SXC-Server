using Kean.Domain.Device.Commands;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 接收 TCP 设备状态变化命令处理程序（仅在状态字段发生变化时由 AutoConnectTcpCommandHandler 触发；
    /// 调度内核的每帧实时上报已由 AutoConnectTcpCommandHandler 通过 Domain.Shared.IKernelVehicleFeed 单例直投，不再经此 Handler）
    /// </summary>
    public sealed class AutoReceiveTcpCommandHandler(
        ILogger<AutoReceiveTcpCommand> logger // 日志
    ) : CommandHandler<AutoReceiveTcpCommand>
    {
        public override Task Handle(AutoReceiveTcpCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid || command.Data == null)
            {
                return Task.CompletedTask;
            }

            if (command.Changed)
            {
                logger.LogInformation(DomainParameter.LogEventId,
                    "收到穿梭板状态变化：设备【{Device}】，状态【{State}】，载物【{Loaded}】，故障【{Error}】，任务序号【{Instruction}】。",
                    command.Device,
                    command.Data.State,
                    command.Data.Loaded,
                    command.Data.Error,
                    command.Data.Instruction);
            }

            return Task.CompletedTask;
        }
    }
}
