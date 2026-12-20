using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 四向车工单历史（rms_tasks_his）
    /// </summary>
    [ApiController, Route("api/rmstaskhis")]
    public class RmsTaskHisController(
        Application.Query.Interfaces.IDeviceService deviceQueryService  // 设备查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取四向车工单历史列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet, Menu(Menus.RmsTaskHis)]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] long? taskNo,
            [FromQuery] long? relativeTaskNo,
            [FromQuery] int? kind,
            [FromQuery] int? rmsNo,
            [FromQuery] string barcode,
            [FromQuery] DateTime? endTimeFrom,
            [FromQuery] DateTime? endTimeTo,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetRmsTaskHisList(taskNo, relativeTaskNo, kind, rmsNo, barcode, endTimeFrom, endTimeTo, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetRmsTaskHisCount(taskNo, relativeTaskNo, kind, rmsNo, barcode, endTimeFrom, endTimeTo);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }
    }
}
