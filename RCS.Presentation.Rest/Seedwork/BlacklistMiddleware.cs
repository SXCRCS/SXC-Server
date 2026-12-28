using Kean.Application.Query.Interfaces;
using Microsoft.AspNetCore.Http;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 黑名单中间件
    /// </summary>
    public sealed class BlacklistMiddleware(RequestDelegate next)
    {
        /// <summary>
        /// 执行方法
        /// </summary>
        public async Task InvokeAsync(HttpContext context, IAppService service)
        {
            var ip = context.Connection.RemoteIpAddress.MapToIPv4().ToString();   // 只认连接地址：请求头里的地址谁都能填
            if (await service.GetBlacklist(ip) == null)
            {
                context.Items["ip"] = ip;
                context.Items["ua"] = context.Request.Headers["User-Agent"].ToString();
                await next(context);
            }
            else
            {
                context.Response.StatusCode = 403;
            }
        }
    }
}
