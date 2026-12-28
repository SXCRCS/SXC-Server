using Kean.Application.Command.ViewModels;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 设备服务
    /// </summary>
    [ApiController, Route("api/devices")]
    public class DevicesController(
        Application.Command.Interfaces.IDeviceService deviceCommandService, // 设备命令服务
        Application.Query.Interfaces.IDeviceService deviceQueryService,     // 设备查询服务
        Application.Query.Interfaces.IIdentityService identityQueryService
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
            var items = await deviceQueryService.GetDeviceList(id, type, state, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetDeviceCount(id, type, state);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }

        /// <summary>
        /// 扫码器最近一次申请的条码和时间（PLC 的条码应答后就清了，所以从申请历史里取）
        /// </summary>
        /// <response code="200">成功</response>
        [HttpPost("scanner-barcode")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetScannerBarcode([FromMember] string id)
        {
            var last = await deviceQueryService.GetScannerLastApply(id);
            return StatusCode(200, new { barcode = last?.barcode ?? string.Empty, time = last?.createTime ?? string.Empty });
        }

        /// <summary>
        /// 站台现在是不是逻辑有货；设备不是站台时 hasGoods 为 null
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("{id}/logic-goods")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetLogicGoods([FromRoute] string id)
        {
            return StatusCode(200, new { hasGoods = await deviceQueryService.GetLogicGoods(id) });
        }

        /// <summary>
        /// 创建命令 Update KUn 2.0 复位 按钮这些
        /// </summary>
        /// <response code="201">成功</response>
        /// <response code="405">非法操作</response>
        /// <response code="422">请求内容错误</response>
        [HttpPost("{id}/command"), Menu(Menus.Monitor)]
        [ProducesResponseType(201)]
        [ProducesResponseType(405)]
        [ProducesResponseType(422)]
        [Log("人工设备操作", Data = ["command"])]
        public async Task<IActionResult> ManualCreate(
            [FromRoute] string id,
            [FromMember] string command,
            [FromMiddleware] int session)
        {
            Failure failure;
            switch (command)
            {
                case "enable":
                    failure = await deviceCommandService.EnableDevice(id, true, (await identityQueryService.GetUser(session))?.Account);
                    break;
                case "disable":
                    failure = await deviceCommandService.EnableDevice(id, false, (await identityQueryService.GetUser(session))?.Account);
                    break;
                case "acknowledge":
                    failure = await deviceCommandService.AcknowledgeDevice(id);
                    break;
                case "reset":
                    failure = await deviceCommandService.ResetDevice(id);
                    break;
                case "logic-on":
                    failure = await deviceCommandService.SetLogicGoods(id, true);
                    break;
                case "logic-off":
                    failure = await deviceCommandService.SetLogicGoods(id, false);
                    break;
                case "refresh":
                    failure = await deviceCommandService.RefreshDevice(id);
                    break;
                default:
                    return StatusCode(405);
            }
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
        /// 获取故障列表
        /// </summary>
        /// <response code="200">成功</response>
        [HttpGet("errors")]
        [ProducesResponseType(200)]
        public async Task<IActionResult> GetError(
            [FromQuery] string device,
            [FromQuery] int? code,
            [FromQuery] DateTime? startTimeFrom,
            [FromQuery] DateTime? startTimeTo,
            [FromQuery] DateTime? endTimeFrom,
            [FromQuery] DateTime? endTimeTo,
            [FromQuery] string sort,
            [FromQuery] int? offset,
            [FromQuery] int? limit)
        {
            var items = await deviceQueryService.GetErrorList(device, code, startTimeFrom, startTimeTo, endTimeFrom, endTimeTo, sort, offset, limit);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetErrorCount(device, code, startTimeFrom, startTimeTo, endTimeFrom, endTimeTo);
                return StatusCode(200, new { items, total });
            }
            else
            {
                return StatusCode(200, new { items, total = items.Count() });
            }
        }
    }
}
