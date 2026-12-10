using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Commands;
using Microsoft.Extensions.Logging;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// shk：停止内核命令处理程序：先卸下会话（之后命令 / 门控立即按"内核未启动"处理），再按"网关 → 链路 → 内核"顺序回收【迁移方案§2.3.12 E-1】
    /// </summary>
    public sealed class StopKernelCommandHandler(
        ILogger<StopKernelCommandHandler> logger,   // 日志
        ICommandBus commandBus,                     // 命令总线
        KernelHost host                             // 内核持有者（单例）
    ) : CommandHandler<StopKernelCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(StopKernelCommand command, CancellationToken cancellationToken)
        {
            // shk：与 StartKernel 共用启停闸：启动组装中不卸载，回收完之前不开始下一次启动【TCP车辆链路补齐方案 T7】
            await host.LifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var session = host.Detach();
                if (session == null)
                {
                    await commandBus.Notify(nameof(StopKernelCommand), ErrorEnum.内核未启动, null, nameof(ErrorCode.Precondition),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return;
                }
                await session.DisposeAsync().ConfigureAwait(false);
                logger.LogInformation(DomainParameter.LogEventId, "内核已停止（模式 {Mode}）。", session.Mode);
                Output(nameof(command.Stopped), true);
            }
            finally
            {
                host.LifecycleGate.Release();
            }
        }
    }
}
