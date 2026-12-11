using Kean.Application.Command.Interfaces;
using Kean.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Backgrounds
{
    /// <summary>
    /// 调度内核后台（常驻单实例）：完全经应用层接口 IKernelService / IKernelRuntimeDriver 驱动，不直接引用 Domain.Kernel 内部对象。
    /// </summary>
    public class KernelBackground(
        ILogger<KernelBackground> logger,
        IKernelRuntimeDriver driver,
        IScopeFactory<IKernelService> services
    ) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!driver.IsEnabled)
            {
                logger.LogInformation("调度内核未启用（Kernel:Mode = Off）。");
                return;
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                bool started;
                string reason;
                try
                {
                    var (ok, msg, failure) = await Call(s => s.Start(stoppingToken));
                    started = ok;
                    reason = failure?.ToString() ?? msg;
                }
                catch (Exception ex) { (started, reason) = (false, ex.GetBaseException().Message); }
                if (started) break;
                if (driver.StartRetrySec <= 0)
                {
                    logger.LogError("调度内核未启动：{Reason}；未配置重试（Kernel:StartRetrySec = 0）。", reason);
                    return;
                }
                logger.LogWarning("调度内核未启动：{Reason}；{Sec} 秒后重试。", reason, driver.StartRetrySec);
                try { await Task.Delay(TimeSpan.FromSeconds(driver.StartRetrySec), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }

            var executorLoop = Task.Run(() => ExecutorLoopAsync(stoppingToken), CancellationToken.None);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, driver.TickMs)));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    await driver.PumpAsync();
                }
            }
            catch (OperationCanceledException)
            {
            }
            await executorLoop;
        }

        private async Task ExecutorLoopAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, driver.BridgeTickMs)));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    try
                    {
                        await driver.PumpExecutorAsync();
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "执行器循环异常。");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            if (!driver.IsRunning) return;
            try
            {
                await Call(s => s.Stop(cancellationToken));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "停止调度内核失败。");
            }
        }

        private async Task<T> Call<T>(Func<IKernelService, Task<T>> body)
        {
            using var scoped = services.Create();
            return await body(scoped.Service);
        }
    }
}
