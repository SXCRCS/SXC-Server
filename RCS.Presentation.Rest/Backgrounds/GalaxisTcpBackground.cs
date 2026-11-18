using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Backgrounds
{
    /// <summary>
    /// GALAXIS 穿梭板 TCP 通讯后台
    /// 1.连
    /// </summary>
    public class GalaxisTcpBackground(
        ILogger<GalaxisTcpBackground> logger,                                // 日志
        Application.Command.Interfaces.IDeviceService deviceCommandService  // 设备命令服务
    ) : BackgroundService
    {
        private Func<Task> _finalizer;

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync 方法
         */
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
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
