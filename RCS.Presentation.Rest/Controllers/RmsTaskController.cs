using Kean.Application.Command.ViewModels;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;
using static Google.Protobuf.WellKnownTypes.Field.Types;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 指令服务
    /// </summary>
    [ApiController, Route("api/rmstask")]
    public class RmsTaskController(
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
            [FromQuery] int? taskKind,
            [FromQuery] int? startDevice,
            [FromQuery] string startCell,
            [FromQuery] int? endDevice,
            [FromQuery] string endCell,
            [FromQuery] int? rmsNo,
            [FromQuery] int? state,
            [FromQuery] string palletBarcode,
            [FromQuery] string origin_pallet_barcode,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetRMSTaskList(taskNo, relativeTaskNo, taskKind, startDevice,  startCell, endDevice, endCell, rmsNo,  state,
             palletBarcode, origin_pallet_barcode, sort,offset,limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetRmsTaskCount(taskNo, relativeTaskNo, taskKind, startDevice, startCell, endDevice, endCell, rmsNo, state,
                                                                     palletBarcode, origin_pallet_barcode, sort, offset, limit);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }



        /// <summary>
        /// 手动下达
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost]
        [ProducesResponseType(201)]
        [ProducesResponseType(422)]
        [Log("人工发送指令", Data = ["device", "type", "id", "forward", "OriginalCoordinate", "DestinationCoordinate", "status", "taskKind", "parameters", "barcode"])]
        public async Task<IActionResult> ManualCreate(
            [FromMember] long id,
            [FromMember] string device,
            [FromMember] string type,
            [FromMember] string forward,
            [FromMember] string OriginalCoordinate,
            [FromMember] string DestinationCoordinate,
            [FromMember] int status,
            [FromMember] int taskKind,
            [FromMember] string barcode,
            [FromMember] string parameters)
        {
            
            // int id, string device, string type, string forward, string OriginalCoordinate, string DestinationCoordinate, int status,
            //int taskKind, string barcode, string parameters
            var failure = await deviceCommandService.ManualRmsTask(id,device,type,forward,OriginalCoordinate, DestinationCoordinate,status,taskKind,barcode, parameters);
            if (failure == null)
            {
                return StatusCode(201);
            }
            else
            {
                return StatusCode(422, failure);
            }
        }

        /// <summary>
        /// Rms大任务删除
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost("{id}")]
        [ProducesResponseType(201)]
        [ProducesResponseType(422)]
        [Log("人工删除四向车任务", Data = ["device", "id"])]

        public async Task<IActionResult> ManualDelete(
            [FromRoute] long id,
            [FromMember] int? device
           )
        {

            await deviceCommandService.ManualRmsTaskDelete(id, device);
            return StatusCode(200);

        }


        /// <summary>
        ///修改步骤
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost("status")]
        [ProducesResponseType(201)]
        [ProducesResponseType(422)]
        [Log("人工修改四向车任务步骤", Data = ["id", "device", "status","taskKind"])]
        public async Task<IActionResult> ManualStep(
            [FromMember] long id,
            [FromMember] int device,
            [FromMember] int status,
            [FromMember] int taskKind
           )
        {
            Failure failure;
             failure = await deviceCommandService.ManualRmsTaskStep(id, device,status, taskKind);
            if (failure==null)
            {
                return StatusCode(200);
            }
            else
            {
                return StatusCode(422, failure);
            }
           

        }

        ///// <summary>
        ///// 手动删除
        ///// </summary>
        ///// <response code="204">成功</response>
        ///// <response code="422">请求内容错误</response>
        //[HttpDelete("{id}")]
        //[ProducesResponseType(204)]
        //[ProducesResponseType(422)]
        //[Log("人工删除指令", Data = ["forward"])]
        //public async Task<IActionResult> ManualDelete(
        //    [FromRoute] int id,
        //    [FromQuery] bool forward)
        //{
        //    var failure = forward ?
        //        await deviceCommandService.CompleteInstruction(id) :
        //        await deviceCommandService.DeleteInstruction(id);
        //    if (failure == null)
        //    {
        //        return StatusCode(204);
        //    }
        //    else
        //    {
        //        return StatusCode(422, failure);
        //    }
        //}
    }
}
