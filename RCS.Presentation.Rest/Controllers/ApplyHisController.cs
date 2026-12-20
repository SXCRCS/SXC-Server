using Microsoft.AspNetCore.Mvc;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 扫码申请历史
    /// </summary>
    [ApiController, Route("api/applyhis")]
    public class ApplyHisController(
        Application.Query.Interfaces.IDeviceService deviceQueryService  // 设备查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取申请历史列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet, Menu(Menus.ApplyHis)]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] string barcode,
            [FromQuery] string device,
            [FromQuery] string date,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetApplyHisList(barcode, device, date, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetApplyHisCount(barcode, device, date);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }
    }
}
