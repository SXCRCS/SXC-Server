using Kean.Application.Command.ViewModels;
using Kean.Infrastructure.Database.Repository.Default;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 设备服务
    /// </summary>
    [ApiController, Route("api/cells")]
    public class RCSCellController(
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
            [FromQuery] string id,
            [FromQuery] string type,
            [FromQuery] string state,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetCellStatusList();
            return StatusCode(200, items);
        }

        /// <summary>
        /// 获取故障列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPut("{id}")]
        [ProducesResponseType(200)]
        [Log("人工修改货位", Data = [ "id", "loaded"])]
        public async Task<IActionResult> UpdateCellStatus(
            [FromRoute] string id,
            [FromMember] bool loaded
         )
        {

            await deviceCommandService.ManualUpdateCellStatus(id, loaded);
            return StatusCode(200);
        }






        [HttpPost("barcode")]
        [ProducesResponseType(201)]
        [ProducesResponseType(422)]
        public async Task<IActionResult> GetCellBarcode(
        [FromMember] string id
          )
        {
           var item = await deviceQueryService.GetCellBarcodeList(id);
            return StatusCode(200,item);
        }




    }
}
