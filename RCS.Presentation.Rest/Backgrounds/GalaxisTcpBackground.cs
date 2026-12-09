using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Backgrounds
{
    /// <summary>
    /// GALAXIS 穿梭板 TCP 通讯后台：连接归原程序，内核只经 TcpVehicleGateway 入队、启动时校验链路在监听。
    /// Kernel:Mode = Off 时不打开（穿梭板只由内核调度，旧调度不支持 Galaxis 协议），保持迁移前行为。
    /// </summary>
    public class GalaxisTcpBackground(
        ILogger<GalaxisTcpBackground> logger,                                // 日志
        Domain.Kernel.KernelOptions kernelOptions,                           // 内核配置（Off 时不打开穿梭板通讯）
        Application.Command.Interfaces.IDeviceService deviceCommandService  // 设备命令服务
    ) : BackgroundService
    {
        private Func<Task> _finalizer;

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync 方法
         */
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (kernelOptions.Mode == Domain.Kernel.KernelMode.Off)
            {
                logger.LogInformation("调度内核未启用（Kernel:Mode = Off），不打开穿梭板 TCP 通讯。");
                return;
            }
            try
            {
                _finalizer = await deviceCommandService.CreateConnectionTcp("GalaxisTcpConnection");
            }
            catch (Exception ex)
            {
                // 穿梭板通讯启动失败不应拖垮整个宿主。
                logger.LogError(ex, "穿梭板 TCP 通讯启动失败。");
            }
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.StopAsync 方法
         */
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
        }
    }
}
