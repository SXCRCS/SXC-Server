using Kean.Application.Query.ViewModels;
using Microsoft.AspNetCore.Mvc;
using Mysqlx.Crud;
using System;
using System.Linq;
using System.Threading.Tasks;
using static Google.Protobuf.WellKnownTypes.Field.Types;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 指令服务
    /// </summary>
    [ApiController, Route("api/vehiclesview")]
    public class VehiclesController(
        Application.Query.Interfaces.IDeviceService deviceQueryService      // 设备查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取车表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] int? rmsNo,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetVehiclesList(rmsNo, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetVehiclesCount(rmsNo);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }





    }
}
