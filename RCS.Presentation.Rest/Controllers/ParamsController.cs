using Microsoft.AspNetCore.Mvc;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 参数服务
    /// </summary>
    [ApiController, Route("api/params")]
    public class ParamsController(
        Application.Command.Interfaces.IAppService appCommandService,   // 应用程序命令服务
        Application.Query.Interfaces.IAppService appQueryService        // 应用程序查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取参数：只给参数设置页面能改的，别的返回空
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet, Menu(Menus.Param)]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetValue(
            [FromQuery] string key)
        {
            return StatusCode(200, $"\"{await appQueryService.GetEditableParam(key)}\"");
        }

        /// <summary>
        /// 设置参数
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost, Menu(Menus.Param)]
        [ProducesResponseType(200)]
        [ProducesResponseType(422)]
        [Log("配置系统参数", Data = ["key", "value"])]
        public async Task<IActionResult> SetValue(
            [FromMember] string key,
            [FromMember] string value)
        {
            var failure = await appCommandService.SetParam(key, value);
            return StatusCode(failure == null ? 200 : 422, failure);
        }
    }
}
