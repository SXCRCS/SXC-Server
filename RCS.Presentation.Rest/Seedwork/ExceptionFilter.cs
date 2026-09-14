using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using System.Linq;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 全局异常过滤器
    /// </summary>
    public class ExceptionFilter(ILogger<ExceptionFilter> logger) : IExceptionFilter
    {
        /// <summary>
        /// 出现异常时发生
        /// </summary>
        /// <param name="context">发生异常的上下文</param>
        public void OnException(ExceptionContext context)
        {
            logger.LogError(context.Exception, "{Method} '{Path}' Exception:", context.HttpContext.Request.Method, context.HttpContext.Request.Path);
            context.ExceptionHandled = true;
            context.Result = (context.ActionDescriptor.EndpointMetadata.FirstOrDefault(a => a is ServerErrorFallbackAttribute) as ServerErrorFallbackAttribute)?.Result(context.Exception) ??
                new ContentResult
                {
                    StatusCode = Infrastructure.Database.Deadlock.Assert(context.Exception) ? 555 : 500,
                    Content = context.Exception.Message
                };
        }
    }
}
