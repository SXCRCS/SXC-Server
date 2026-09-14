using Microsoft.Extensions.Hosting;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Backgrounds
{
    /// <summary>
    /// 西门子 PLC 通讯后台（OPC UA Client）
    /// </summary>
    public class SiemensPlcBackground(
        Application.Command.Interfaces.IDeviceService deviceCommandService  // 设备命令服务
    ) : BackgroundService
    {
        private Func<Task> _finalizer;

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync 方法
         */
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            //SiemensPlcConnection
            //SiemensPlcConnection
            _finalizer = await deviceCommandService.CreateConnection("SiemensPlcConnection");
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.StopAsync 方法
         */
        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await _finalizer?.Invoke().ContinueWith(t => t.Exception?.Handle(_ => true), cancellationToken);
        }
    }
}
