using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 后台任务基类
    /// </summary>
    /// <typeparam name="T">后台任务类型</typeparam>
    public sealed class BackgroundService<T>(
        IServiceProvider serviceProvider,
        ILogger<BackgroundService<T>> logger
    ) : BackgroundService where T : BackgroundService
    {
        private IServiceScope _serviceScope;
        private T _backgroundService;

        /// <summary>
        /// 获取实例
        /// </summary>
        public T Service => _backgroundService ??= (_serviceScope = serviceProvider.CreateScope()).ServiceProvider.GetRequiredService<T>();

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public override void Dispose()
        {
            _backgroundService.Dispose();
            _serviceScope.Dispose();
            base.Dispose();
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.StartAsync(CancellationToken cancellationToken) 方法
         */
        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogInformation("Starting BackgroundService {Service}", typeof(T).FullName);
            try
            {
                await Service.StartAsync(cancellationToken);
            }
            catch (Exception) when (Service.ExecuteTask?.IsFaulted == true)
            {
                // 一启动就出错的，和后面才出错的一样，由 WatchAsync 记日志，不连累别的服务
            }
            _ = WatchAsync();
        }

        /// <summary>
        /// 宿主只看得到这层外壳，里面的任务出错停了它不知道：在这里统一记错误日志
        /// </summary>
        private async Task WatchAsync()
        {
            try
            {
                await (Service.ExecuteTask ?? Task.CompletedTask);
            }
            catch (OperationCanceledException)
            {
                // 正常停机
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "后台服务 {Service} 出错停止，要重启后端才会再启动。", typeof(T).FullName);
            }
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.StopAsync(CancellationToken cancellationToken) 方法
         */
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            logger.LogInformation("Stopping BackgroundService {Service}", typeof(T).FullName);
            return Service.StopAsync(cancellationToken);
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync(CancellationToken stoppingToken) 方法
         */
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            return Task.CompletedTask;
        }
    }
}
