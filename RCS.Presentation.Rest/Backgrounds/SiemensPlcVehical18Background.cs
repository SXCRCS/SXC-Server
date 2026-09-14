using Microsoft.Extensions.Hosting;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Backgrounds
{
    /// <summary>
    /// 西门子 PLC 通讯后台（OPC UA Client）
    /// </summary>
    public class SiemensPlcVehical18Background(
        Application.Command.Interfaces.IDeviceService deviceCommandService  // 设备命令服务
    ) : BackgroundService
    {
        private Func<Task> _finalizer;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            //SiemensPlcVehical6Connection
            _finalizer = await deviceCommandService.CreateConnectionFour("SiemensPlcVehical18Connection", "1038");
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
