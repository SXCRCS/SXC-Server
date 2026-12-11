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
    /// GALAXIS 穿梭板 TCP 通讯后台：连接归原程序，内核启用时打开监听；完全经应用层接口驱动，不直接引用 Domain.Kernel，且通过 IScopeFactory 安全调用 Scoped 服务。
    /// </summary>
    public class GalaxisTcpBackground(
        ILogger<GalaxisTcpBackground> logger,
        IKernelRuntimeDriver kernelDriver,
        IScopeFactory<IDeviceService> deviceServices
    ) : BackgroundService
    {
        private Func<Task> _finalizer;
        private IScoped<IDeviceService> _scope;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!kernelDriver.IsEnabled)
            {
                logger.LogInformation("调度内核未启用（Kernel:Mode = Off），不打开穿梭板 TCP 通讯。");
                return;
            }
            try
            {
                // TCP 连接的回调会长期使用这个 Scope 里的驱动、仓储和通知服务，不能像短事务一样建完即释放。
                _scope = deviceServices.Create();
                _finalizer = await _scope.Service.CreateConnectionTcp("GalaxisTcpConnection");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "穿梭板 TCP 通讯启动失败。");
                _scope?.Dispose();
                _scope = null;
            }
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            var finalizer = _finalizer;
            if (finalizer != null)
            {
                try
                {
                    await finalizer();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "关闭穿梭板 TCP 通讯失败。");
                }
            }
            _scope?.Dispose();
            _scope = null;
        }
    }
}
