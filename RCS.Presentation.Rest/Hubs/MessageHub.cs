using Kean.Application.Command.Interfaces;
using Kean.Infrastructure.SignalR;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Hubs
{
    /// <summary>
    /// 消息集线器
    /// </summary>
    [Route("signalr/message")]
    public sealed class MessageHub(
        IHubContext<MessageHub> hub,    // 集线器
        IMessageService messageService  // 消息命令服务
    ) : Hub
    {
        /*
         * 消息通知
         */
        private Task Notify(IEnumerable<string> connectionIds) =>
            hub.Clients.Clients(connectionIds).SendAsync("notify");

        /*
         * 重写 Microsoft.AspNetCore.SignalR.Hub.OnConnectedAsync() 方法
         */
        public override Task OnConnectedAsync() =>
            messageService.Connect(Context.Features.Get<IHttpContextFeature>().HttpContext.Request.Query["access_token"].ToString(), Context.ConnectionId, Notify);

        /*
         * 重写 Microsoft.AspNetCore.SignalR.Hub.OnDisconnectedAsync(Exception exception) 方法
         */
        public override Task OnDisconnectedAsync(Exception exception) =>
            messageService.Disconnect(Context.Features.Get<IHttpContextFeature>().HttpContext.Request.Query["access_token"].ToString(), Context.ConnectionId);
    }
}
