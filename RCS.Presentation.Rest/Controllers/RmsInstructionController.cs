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
    [ApiController, Route("api/rmsinstructions")]
    public class RmsInstructionController(
        Application.Command.Interfaces.IDeviceService deviceCommandService, // 设备命令服务
        Application.Query.Interfaces.IDeviceService deviceQueryService      // 设备查询服务
    ) : ControllerBase
    {
        /// <summary>
        /// 获取指令列表 
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetList(
            [FromQuery] long? taskNo,
            [FromQuery] long? relativeTaskNo,
            [FromQuery] int? rmsNo,
            [FromQuery] string startCell,
            [FromQuery] string endCell,
            [FromQuery] string palletBarcode,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetRMSinstrList(taskNo, relativeTaskNo, rmsNo, startCell, endCell, palletBarcode, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetRmsInstrCount(taskNo, relativeTaskNo, rmsNo, startCell, endCell, palletBarcode);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }



        /// <summary>
        /// 获取小任务号
        /// Update  KUn 6.0  侧编栏
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("instructions")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetInstructionTask(
            [FromQuery] int number
           )
        {
            var itemsRMS = await deviceQueryService.GetRMSinstrSendTaskNo(number);
            if (itemsRMS.Any())
            {
                var numberTask = itemsRMS.FirstOrDefault()?.Task_no;
                if (numberTask != null)
                {
                  var items =  await deviceQueryService.GetInstructionList(Convert.ToInt32(numberTask), null, null, null, null, null, null, null, null, null, false);
                    return StatusCode(200, new { items });
                }
             
            }
            return StatusCode(200, new { items=new Instruction[0] });
        }






    }
}
