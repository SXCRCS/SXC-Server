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
    [ApiController, Route("api/controlhis")]
    public class RmsIOControlHisController(
        Application.Query.Interfaces.IDeviceService deviceQueryService,    // 设备查询服务
        Application.Command.Interfaces.IInterfaceService interfaceService
    ) : ControllerBase
    {
        /// <summary>
        /// Update KUn 3.0
        /// 异常完成前端界面
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetcontrolhisList(
            [FromQuery] int? controlID,
            [FromQuery] string barcode,
            [FromQuery] int? type,
            [FromQuery] string startCode,
            [FromQuery] string endCode,
            [FromQuery] int? status,
            [FromQuery] string error,
            [FromQuery] DateTime? beginTimeFrom,
            [FromQuery] DateTime? beginTimeTo,
            [FromQuery] DateTime? endTimeFrom,
            [FromQuery] DateTime? endTimeTo,
            [FromQuery] string remark,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetControlHisList(controlID, barcode, type, startCode, endCode, status, error, beginTimeFrom, beginTimeTo, endTimeFrom, endTimeTo, remark, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetControlHisCount(controlID, barcode, type, startCode, endCode, status, error, beginTimeFrom, beginTimeTo, endTimeFrom, endTimeTo, remark, sort, offset, limit);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }



        /// <summary>
        /// 条码校验异常电视显示，增加标识Interface2  这个值不等于2的电视不显示
        /// Update KUn 3.0  新增  
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPut("{controlID}")]
        [ProducesResponseType(200)]
        [Log("人工标注条码校验失败盘去向", Data = ["controlID", "remark"])]
        public async Task<IActionResult> UpdateErrorComplete(
            [FromRoute] int controlID,
            [FromMember] string remark
         )
        {
            var res =await interfaceService.Output("WMS", "cheackBarcodeRemark", controlID.ToString(), null, remark, false);
            if (Convert.ToInt32(res.Response)!=0)
            {
                return StatusCode(200);
            }
            else
            {
                return StatusCode(422);
            }
            
        }





    }
}
