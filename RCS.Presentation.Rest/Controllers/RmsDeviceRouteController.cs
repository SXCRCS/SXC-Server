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
    ///路径表
    /// </summary>
    [ApiController, Route("api/deviceroute")]
    public class RmsDeviceRouteController(
        Application.Query.Interfaces.IDeviceService deviceQueryService,    // 设备查询服务
        Application.Command.Interfaces.IDeviceService deviceCommandService,
        Application.Query.Interfaces.IIdentityService identityQueryService
    ) : ControllerBase
    {
        /// <summary>
        /// 获取路径表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetrouteList(
            [FromQuery] int? ID,
            [FromQuery] string start,
            [FromQuery] string end,
            [FromQuery] bool? flag,
            [FromQuery] DateTime? Time,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetRoutesList(ID, start, end, flag, Time, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetRouteCount(ID, start, end, flag);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }


        /// <summary>
        /// Update KUn 3.0  新增 
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPut("{routeId}"), Menu(Menus.DeviceRoute)]
        [ProducesResponseType(200)]
        [Log("人工修改路径状态", Data = ["routeId", "status"])]
        public async Task<IActionResult> ForrbiddenRoute(
            [FromRoute] int routeId,
            [FromMember] string status,
            [FromMiddleware] int session
         )
        {
           var account = (await identityQueryService.GetUser(session))?.Account;
           var res = await deviceCommandService.UpdateRouteStatus(routeId, 1, status, account);
            if (res !=null)
            {
                return StatusCode(405, new
                {
                    errorMessage = res.ErrorMessage
                });
            }
           return StatusCode(200);
        }







    }
}
