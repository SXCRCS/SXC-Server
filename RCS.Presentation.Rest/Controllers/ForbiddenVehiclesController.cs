using Kean.Application.Command.ViewModels;
using Kean.Infrastructure.Database.Repository.Default;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 设备服务
    /// </summary>
    [ApiController, Route("api/forbidden")]
    public class ForbiddenVehiclesController(
               Application.Query.Interfaces.IDeviceService deviceQueryService,      // 设备查询服务
               Application.Command.Interfaces.IDeviceService deviceCommandService, // 设备命令服务
               Application.Query.Interfaces.IIdentityService identityQueryService  // 身份查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取设备列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
)
        {
            var items = await deviceQueryService.GetForbiddenVehicleList();
            bool returnValue = true;
            if (items != null)
            {
                if (Convert.ToInt32(items) == 1)
                {
                    returnValue = false;
                }
            }
            return StatusCode(200, returnValue);
        }

        /// <summary>
        /// 禁用所有车
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="422">没停用 / 启用成</response>
        [HttpPut, Menu(Menus.Monitor, Menus.Vehicles)]
        [ProducesResponseType(200)]
        [ProducesResponseType(422)]
        [Log("人工禁用所有车", Data = ["loaded"])]
        public async Task<IActionResult> UpdateCellStatus(
            [FromMember] bool loaded,
            [FromMiddleware] int session
         )
        {
            var (failure, re) = await deviceCommandService.ManualForbiddenVehicles(loaded, (await identityQueryService.GetUser(session))?.Account);
            return failure == null ? StatusCode(200, re) : StatusCode(422, failure);
        }



        /// <summary>
        /// 禁用单车
        /// </summary>
        /// <response code="200">成功</response>
        /// <response code="422">没停用 / 启用成</response>
        [HttpPut("{id}"), Menu(Menus.Monitor, Menus.Vehicles)]
        [ProducesResponseType(200)]
        [ProducesResponseType(422)]
        [Log("人工禁用单车", Data = [ "id", "status"])]
        public async Task<IActionResult> UpdateSingleVehicle(
            [FromRoute] int id,
            [FromMember] string status,
            [FromMiddleware] int session
         )
        {
            var failure = await deviceCommandService.ManualForbiddenSingleVehicles(id, status, (await identityQueryService.GetUser(session))?.Account);
            return failure == null ? StatusCode(200) : StatusCode(422, failure);
        }

    }
}
