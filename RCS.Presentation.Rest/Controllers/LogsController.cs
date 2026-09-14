using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 日志服务
    /// </summary>
    [ApiController, Route("api/logs")]
    public class LogsController(
        Application.Query.Interfaces.IAppService appQueryService    // 应用程序查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取日志列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] string @operator,
            [FromQuery] string ipAddress,
            [FromQuery] string message,
            [FromQuery] DateTime? start,
            [FromQuery] DateTime? end,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await appQueryService.GetLogList(@operator, ipAddress, message, start, end, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await appQueryService.GetLogCount(@operator, ipAddress, message, start, end);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }
    }
}
