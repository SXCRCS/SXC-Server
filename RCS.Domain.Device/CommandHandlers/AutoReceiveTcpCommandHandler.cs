using Kean.Domain.Device.Commands;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 接收 TCP 设备数据命令处理程序
    /// </summary>
    /// <remarks>
    /// 只处理状态变化后的业务；解码、监控推送、内存状态刷新和心跳应答都在 AutoConnectTcpCommandHandler 的快路完成。
    /// </remarks>
    public sealed class AutoReceiveTcpCommandHandler(
        ILogger<AutoReceiveTcpCommand> logger        // 日志
    ) : CommandHandler<AutoReceiveTcpCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override Task Handle(AutoReceiveTcpCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid || command.Data == null)
            {
                return Task.CompletedTask;
            }

            logger.LogInformation(DomainParameter.LogEventId,
                "收到穿梭板状态变化：设备【{Device}】，状态【{State}】，载物【{Loaded}】，故障【{Error}】，任务序号【{Instruction}】。",
                command.Device,
                command.Data.State,
                command.Data.Loaded,
                command.Data.Error,
                command.Data.Instruction);

            // 穿梭板任务状态与 AutoReceiveFourEvent 的映射（任务完成、解锁货位等）待业务口径确认后再接。
            return Task.CompletedTask;
        }
    }
}
