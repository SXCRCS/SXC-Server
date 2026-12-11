using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Services;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// 启动内核命令处理程序：仅负责启停串行闸、幂等/模式校验、委托 IKernelSessionFactory 组装会话并挂载至 KernelHost。
    /// </summary>
    public sealed class StartKernelCommandHandler(
        ILogger<StartKernelCommandHandler> logger,
        ICommandBus commandBus,
        KernelHost host,
        KernelOptions options,
        IKernelSessionFactory sessionFactory
    ) : CommandHandler<StartKernelCommand>
    {
        public override async Task Handle(StartKernelCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult is { IsValid: false })
            {
                await commandBus.Notify(command.ValidationResult, cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            var mode = command.Mode ?? options.Mode;
            await host.LifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (host.Session != null)
                {
                    Output(nameof(command.Started), true);
                    Output(nameof(command.Reason), "内核已在运行");
                    return;
                }
                if (mode == KernelMode.Off)
                {
                    await commandBus.Notify(nameof(command.Mode), ErrorEnum.内核模式不允许, mode, nameof(ErrorCode.Precondition),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    return;
                }

                try
                {
                    //shk : 1.开始创建地图
                    var session = await sessionFactory.BuildAsync(mode, command.Operator, cancellationToken).ConfigureAwait(false);
                    if (!host.Attach(session))
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        Output(nameof(command.Reason), "内核已在运行");
                    }
                    else
                    {
                        logger.LogInformation(DomainParameter.LogEventId, "内核已启动：场地 {Site}，模式 {Mode}，地图版本 {Build}，链路车数 {Count}。",
                            options.SiteId, mode, session.Publication.BuildId, session.Link.DeviceNos.Count);
                    }
                    Output(nameof(command.Started), true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(DomainParameter.LogEventId, ex, "内核启动失败（场地 {Site}，模式 {Mode}），本次不挂载，旧系统不受影响。", options.SiteId, mode);
                    await commandBus.Notify(nameof(StartKernelCommand), ErrorEnum.内核启动失败, ex.GetBaseException().Message, nameof(ErrorCode.Unknown),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                host.LifecycleGate.Release();
            }
        }
    }
}
