using Kean.Application.Command.Interfaces;
using Kean.Domain.Kernel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Backgrounds
{
    /// <summary>
    /// shk：调度内核后台（常驻单实例，C-4）：Kernel:Mode = Off 直接返回，主程序行为与迁移前一致；
    /// shk：否则经 IKernelService 启动内核（失败按 StartRetrySec 重试，期间内核不挂载、旧系统不受影响），再用 PeriodicTimer 按 Kernel:TickMs 驱动内核定时拍；
    /// shk：关停时先停定时、再停内核（网关 → 链路 → 内核）。不用 Hangfire 驱动：内核拍必须是单实例、不重入、不被清空的常驻循环【迁移方案§2.3.12 E-1 / §3.5】
    /// </summary>
    public class KernelBackground(
        ILogger<KernelBackground> logger,   // 日志
        KernelOptions options,              // Kernel 配置
        KernelHost host,                    // 内核持有者
        IServiceScopeFactory scopes         // 作用域工厂（应用服务是 Scoped，每次调用开一个作用域）
    ) : BackgroundService
    {
        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync 方法
         */
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (options.Mode == KernelMode.Off)
            {
                logger.LogInformation("调度内核未启用（Kernel:Mode = Off）。");
                return;
            }
            // shk：启动（失败重试）
            while (!stoppingToken.IsCancellationRequested)
            {
                // shk：任何异常都不能冒出 ExecuteAsync（.NET 8 后台服务异常默认会停掉整个宿主，连带旧系统），一律按"未启动"处理
                bool started;
                string reason;
                try { (started, reason) = await Call(s => s.Start(stoppingToken)); }
                catch (Exception ex) { (started, reason) = (false, ex.GetBaseException().Message); }
                if (started) break;
                if (options.StartRetrySec <= 0)
                {
                    logger.LogError("调度内核未启动：{Reason}；未配置重试（Kernel:StartRetrySec = 0）。", reason);
                    return;
                }
                logger.LogWarning("调度内核未启动：{Reason}；{Sec} 秒后重试。", reason, options.StartRetrySec);
                try { await Task.Delay(TimeSpan.FromSeconds(options.StartRetrySec), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
            // shk：执行器循环（Active 才有派车执行器与业务桥接）：与内核定时拍分开跑，派车轮耗时、读写业务库都不拖慢内核 Pump【迁移方案§2.3.12 E-3】
            var executorLoop = Task.Run(() => ExecutorLoopAsync(stoppingToken), CancellationToken.None);
            // shk：定时拍：单拍异常在会话内只记日志，不中断循环
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, options.TickMs)));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    host.Session?.Pump();
                }
            }
            catch (OperationCanceledException)
            {
            }
            await executorLoop;
        }

        /// <summary>shk：执行器循环：按 Kernel:Bridge:TickMs 调当前会话的执行器拍（派车执行器 Tick + 业务桥接；会话为空 / 非 Active 时空转）；任何异常不冒出【迁移方案§2.3.12 E-3】</summary>
        private async Task ExecutorLoopAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, options.Bridge.TickMs)));
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    try
                    {
                        if (host.Session is { } s) await s.PumpExecutorAsync();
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

        /*
         * 重写 Microsoft.Extensions.Hosting.BackgroundService.StopAsync 方法
         */
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            if (host.Session == null) return;
            try
            {
                await Call(s => s.Stop(cancellationToken));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "停止调度内核失败。");
            }
        }

        /// <summary>shk：在独立作用域里调应用服务（不把 Scoped 服务注入单例后台）</summary>
        private async Task<T> Call<T>(Func<IKernelService, Task<T>> body)
        {
            using var scope = scopes.CreateScope();
            return await body(scope.ServiceProvider.GetRequiredService<IKernelService>());
        }
    }
}
