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
    /// 在线集线器
    /// </summary>
    [Route("signalr/identity")]
    public sealed class IdentityHub(
        IHubContext<IdentityHub> hub,       // 集线器
        IIdentityService identityService    // 身份命令服务
    ) : Hub
    {
        /*
         * 账号踢出
         */
        public Task Kickout(IEnumerable<string> connectionIds) =>
            hub.Clients.Clients(connectionIds).SendAsync("kickout");

        /*
         * 重写 Microsoft.AspNetCore.SignalR.Hub.OnConnectedAsync() 方法
         */
        public override Task OnConnectedAsync() =>
            identityService.Connect(Context.Features.Get<IHttpContextFeature>().HttpContext.Request.Query["access_token"].ToString(), Context.ConnectionId, Kickout);

        /*
         * 重写 Microsoft.AspNetCore.SignalR.Hub.OnDisconnectedAsync(Exception exception) 方法
         */
        public override Task OnDisconnectedAsync(Exception exception) =>
            identityService.Disconnect(Context.Features.Get<IHttpContextFeature>().HttpContext.Request.Query["access_token"].ToString(), Context.ConnectionId);
    }
}
