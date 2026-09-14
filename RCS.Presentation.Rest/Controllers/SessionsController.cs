using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 会话服务
    /// </summary>
    [ApiController, Route("api/sessions")]
    public class SessionsController(
        IAppService appCommandService,          // 应用命令服务
        IIdentityService identityCommandService // 身份命令服务
    ) : ControllerBase
    {
        /// <summary>
        /// 创建资源（登录）
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="401">账号或密码错误</response>
        /// <response code="423">账号被冻结</response>
        [HttpPost, Anonymous]
        [ProducesResponseType(201)]
        [ProducesResponseType(401)]
        [ProducesResponseType(423)]
        public async Task<IActionResult> Login(
            [FromBody] User user,
            [FromMiddleware] string ip,
            [FromMiddleware] string ua)
        {
            var timestamp = DateTime.Now;
            var token = await identityCommandService.Login(user, ip, ua);
            switch (token)
            {
                case null:
                    return StatusCode(401);
                case "":
                    return StatusCode(423);
                default:
                    var session = await identityCommandService.Authenticate(token);
                    await appCommandService.WriteLog(timestamp, "登录系统", session, ip, "POST '/api/sessions'", null);
                    return StatusCode(201, new { token });
            }
        }

        /// <summary>
        /// 删除资源（注销）
        /// </summary>
        /// <response code="204">成功</response>
        [HttpDelete, Anonymous]
        [ProducesResponseType(204)]
        public async Task<IActionResult> Logout(
            [FromMiddleware] string token,
            [FromMiddleware] string ip,
            [FromQuery] string reason)
        {
            var session = await identityCommandService.Authenticate(token);
            if (session.HasValue)
            {
                await appCommandService.WriteLog(DateTime.Now, "登出系统", session, ip, "DELETE '/api/sessions'", null);
            }
            await identityCommandService.Logout(token, reason);
            return StatusCode(204);
        }
    }
}
