using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Kean.Application.Command.ViewModels;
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
        Application.Query.Interfaces.IDeviceService deviceQueryService,     // 设备查询服务
        Application.Query.Interfaces.IIdentityService identityQueryService, // 身份查询服务
        IServiceScopeFactory scopeFactory,                                  // 写操作日志用的独立作用域
        ILogger<InstructionsController> logger                              // 日志
    ) : ControllerBase
    {
        /// <summary>
        /// 获取指令列表
        /// </summary>
        /// <param name="excludeVirtual">true 不返回四向车虚段（LanewayVirtual）</param>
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
            [FromQuery] int? limit,
            [FromQuery] bool excludeVirtual = false)
        {
            var items = await deviceQueryService.GetInstructionList(number, task, originalDevice, state, barcode, generatedTimeFrom, generatedTimeTo, sort, offset, limit, excludeVirtual);
            if (offset.HasValue || limit.HasValue)
            {
                var total = await deviceQueryService.GetInstructionCount(number, task, originalDevice, state, barcode, generatedTimeFrom, generatedTimeTo, excludeVirtual);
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
        [HttpPost, Menu(Menus.Monitor, Menus.Instruction)]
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
            [FromMember] string barcode,
            [FromMiddleware] int session)
        {
            var (failure, message) = await deviceCommandService.ManualInstruction(device, type, id, forward, original, destination, parameters, barcode, (await identityQueryService.GetUser(session))?.Account);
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
        /// 人工完成 / 取消：id 大于 0 = 本段，小于 0 = 整单
        /// </summary>
        /// <response code="204">成功</response>
        /// <response code="422">请求内容错误</response>
        [HttpDelete("{id}"), Menu(Menus.Instruction, Menus.Dispatch)]
        [ProducesResponseType(204)]
        [ProducesResponseType(422)]
        public async Task<IActionResult> ManualDelete(
            [FromRoute] int id,
            [FromQuery] bool forward,
            [FromMiddleware] int session,
            [FromMiddleware] string ip)
        {
            var time = DateTime.Now;
            (Failure Failure, int Control, string Barcode, bool Whole) result;
            try
            {
                var account = (await identityQueryService.GetUser(session))?.Account;
                result = forward ?
                    await deviceCommandService.CompleteInstruction(id, account) :
                    await deviceCommandService.DeleteInstruction(id, account);
            }
            catch (Exception ex)
            {
                await WriteLog(time, id, forward, session, ip, (null, 0, null, id < 0), "异常：" + ex.GetBaseException().Message);
                throw;
            }
            var failure = result.Failure;
            await WriteLog(time, id, forward, session, ip, result, failure == null ? "成功" : $"被拒：{failure.ErrorMessage} {failure.AttemptedValue}");
            if (failure == null)
            {
                return StatusCode(204);
            }
            else
            {
                return StatusCode(422, failure);
            }
        }

        /// <summary>
        /// 写操作日志：执行完才写，带控制单号、条码和结果。
        /// 用独立作用域：被拒时本次请求的通知还在，同一作用域里写库会被回滚。写日志失败不影响操作结果
        /// </summary>
        private async Task WriteLog(DateTime time, int id, bool forward, int session, string ip,
            (Failure Failure, int Control, string Barcode, bool Whole) target, string result)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<Application.Command.Interfaces.IAppService>().WriteLog(
                    time,
                    (forward ? "人工完成" : "人工取消") + (target.Whole ? "整单" : "本段"),
                    session,
                    ip,
                    $"{Request.Method} '{Request.Path}'",
                    JsonConvert.SerializeObject(new { instruction = Math.Abs(id), control = target.Control, barcode = target.Barcode, result }));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "写人工完成 / 取消指令 {Id} 的操作日志失败：{Result}", id, result);
            }
        }
    }
}
