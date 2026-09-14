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
               Application.Command.Interfaces.IDeviceService deviceCommandService // 设备命令服务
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
        [HttpPut]
        [ProducesResponseType(200)]
        [Log("人工禁用所有车", Data = ["loaded"])]
        public async Task<IActionResult> UpdateCellStatus(
            [FromMember] bool loaded
         )
        {

            var re = await deviceCommandService.ManualForbiddenVehicles(loaded);
            return StatusCode(200, re);
        }



        /// <summary>
        /// 禁用单车
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPut("{id}")]
        [ProducesResponseType(200)]
        [Log("人工禁用单车", Data = [ "id", "status"])]
        public async Task<IActionResult> UpdateSingleVehicle(
            [FromRoute] int id,
            [FromMember] string status

         )
        {

            await deviceCommandService.ManualForbiddenSingleVehicles(id, status);
            return StatusCode(200);
        }

    }
}
