using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 指令服务
    /// </summary>
    [ApiController, Route("api/instructions")]
    public class InstructionsController(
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
            [FromQuery] int? number,
            [FromQuery] int? task,
            [FromQuery] string originalDevice,
            [FromQuery] string state,
            [FromQuery] string barcode,
            [FromQuery] DateTime? generatedTimeFrom,
            [FromQuery] DateTime? generatedTimeTo,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetInstructionList(number, task, originalDevice, state, barcode, generatedTimeFrom, generatedTimeTo, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetInstructionCount(number, task, originalDevice, state, barcode, generatedTimeFrom, generatedTimeTo);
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
        [Log("人工发送指令", Data = ["device", "type", "id", "forward", "original", "destination", "parameters", "barcode"])]
        public async Task<IActionResult> ManualCreate(
            [FromMember] string device,
            [FromMember] string type,
            [FromMember] int? id,
            [FromMember] string forward,
            [FromMember] string original,
            [FromMember] string destination,
            [FromMember] string parameters,
            [FromMember] string barcode)
        {
            var (failure, message) = await deviceCommandService.ManualInstruction(device, type, id, forward, original, destination, parameters, barcode);
            if (failure == null)
            {
                return StatusCode(201, new { message });
            }
            else
            {
                return StatusCode(422, failure);
            }
        }

        /// <summary>
        /// 手动删除
        /// </summary>
        /// <response code="204">成功</response>
        /// <response code="422">请求内容错误</response>
        [HttpDelete("{id}")]
        [ProducesResponseType(204)]
        [ProducesResponseType(422)]
        [Log("人工删除指令", Data = ["forward"])]
        public async Task<IActionResult> ManualDelete(
            [FromRoute] int id,
            [FromQuery] bool forward)
        {
            var failure = forward ?
                await deviceCommandService.CompleteInstruction(id) :
                await deviceCommandService.DeleteInstruction(id);
            if (failure == null)
            {
                return StatusCode(204);
            }
            else
            {
                return StatusCode(422, failure);
            }
        }
    }
}
