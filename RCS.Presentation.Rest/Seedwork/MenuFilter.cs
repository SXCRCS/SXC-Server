using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Linq;
using System.Threading.Tasks;
using System.Web;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 全局菜单授权过滤器：对标记了 MenuAttribute 的 Action，校验当前用户拥有其中任一菜单
    /// </summary>
    public sealed class MenuFilter(Application.Command.Interfaces.IIdentityService identityService) : IAsyncAuthorizationFilter
    {
        /// <summary>
        /// 在授权阶段发生
        /// </summary>
        /// <param name="context">授权上下文</param>
        public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
        {
            if (context.ActionDescriptor.EndpointMetadata.FirstOrDefault(m => m is MenuAttribute) is not MenuAttribute menu)
            {
                return;
            }
            if (context.HttpContext.Items["token"] is not string token)
            {
                context.Result = new UnauthorizedResult();
                return;
            }
            Failure failure = null;
            foreach (var url in menu.Urls)
            {
                var access = await identityService.Navigate(token, HttpUtility.UrlEncode(url));
                if (access.Permission != null)
                {
                    return;
                }
                failure = access.Failure;
                // 密码初始化 / 过期是会话级问题，换菜单也不会通过
                if (failure?.ErrorCode is nameof(ErrorCode.Precondition) or nameof(ErrorCode.Expired))
                {
                    break;
                }
            }
            context.Result = new ObjectResult(failure)
            {
                StatusCode = failure?.ErrorCode switch
                {
                    nameof(ErrorCode.Precondition) => 428,
                    nameof(ErrorCode.Expired) => 419,
                    _ => 403
                }
            };
        }
    }
}
