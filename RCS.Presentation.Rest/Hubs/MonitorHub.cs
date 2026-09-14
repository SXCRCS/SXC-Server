using Kean.Application.Command.Interfaces;
using Kean.Infrastructure.SignalR;
using Microsoft.AspNetCore.SignalR;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Hubs
{
    /// <summary>
    /// 监控集线器
    /// </summary>
    [Route("signalr/monitor")]
    public sealed class MonitorHub(
        IHubContext<MonitorHub> hub,        // 集线器
        IDeviceService deviceCommandService // 设备命令服务
    ) : Hub
    {
        /*
         * 重写 Microsoft.AspNetCore.SignalR.Hub.OnConnectedAsync() 方法
         */
        public override Task OnConnectedAsync() =>
            deviceCommandService.AcceptConnection(Context.ConnectionId, Broadcast).ContinueWith(ack =>
            hub.Clients.Clients(Context.ConnectionId).SendAsync("broadcast", ack.Result.ToString(Formatting.None)));

        /*
         * 数据广播方法  用messagePack 的二进制协议
         */
        private Task Broadcast(JObject data) =>
            hub.Clients.All.SendAsync("broadcast", data.ToString(Formatting.None));
    }
}
