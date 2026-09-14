using Microsoft.AspNetCore.Mvc.Filters;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 全局操作过滤器
    /// </summary>
    public sealed class ActionFilter(Application.Command.Interfaces.IAppService commandService, Application.Query.Interfaces.IAppService queryService) : IAsyncActionFilter
    {
        /// <summary>
        /// 在调用操作方法时发生
        /// </summary>
        /// <param name="context">操作上下文</param>
        /// <param name="next">操作方法委托</param>
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            // 为调用方法补充参数
            foreach (var item in context.HttpContext.Items)
            {
                context.ActionArguments[item.Key.ToString()] = item.Value;
            }
            // 操作日志
            if (context.ActionDescriptor.EndpointMetadata.FirstOrDefault(m => m is LogAttribute) is LogAttribute logAttribute)
            {
                JObject data = null;
                if (logAttribute.Data?.Length > 0)
                {
                    data = [];
                    foreach (var item in logAttribute.Data)
                    {
                        if (context.ActionArguments.TryGetValue(item, out var value))
                        {
                            data.Add(item, value == null ? null : JToken.FromObject(value));
                        }
                    }
                }
                await commandService.WriteLog(
                    time: DateTime.Now,
                    message: logAttribute.Message,
                    identity: context.ActionArguments.TryGetValue("session", out var session) ? Convert.ToInt32(session) : null,
                    ip: context.ActionArguments["ip"]?.ToString(),
                    request: $"{context.HttpContext.Request.Method} '{context.HttpContext.Request.Path}'",
                    data: data?.ToString(Formatting.None)
                );
            }
            await next.Invoke();
            context.HttpContext.Response.Headers["Access-Control-Expose-Headers"] = "Server-Info";
            context.HttpContext.Response.Headers["Server-Info"] = $"{Environment.MachineName},{DateTime.Now:yyyy-MM-ddTHH:mm:ss.fff},{await queryService.GetParam("safety_value")}";
        }
    }
}
