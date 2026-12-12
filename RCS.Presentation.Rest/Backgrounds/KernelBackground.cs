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
                    // 保留后台循环，供管理员手动启动或模拟重置后挂载的新会话使用。
                    break;
                }
                logger.LogWarning("调度内核未启动：{Reason}；{Sec} 秒后重试。", reason, driver.StartRetrySec);
                try { await Task.Delay(TimeSpan.FromSeconds(driver.StartRetrySec), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }

            // 派车执行器与业务桥接各走各的循环：派车算得久不拖住取放货
            var executorLoop = Task.Run(() => LoopAsync("执行器", driver.PumpExecutorAsync, stoppingToken), CancellationToken.None);
            var bridgeLoop = Task.Run(() => LoopAsync("业务桥接", driver.PumpBridgeAsync, stoppingToken), CancellationToken.None);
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
            await Task.WhenAll(executorLoop, bridgeLoop);
        }

        private async Task LoopAsync(string name, Func<Task> pump, CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, driver.BridgeTickMs)));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    try
                    {
                        await pump();
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "{Name}循环异常。", name);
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
