using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Application.Query.Interfaces;
using Kean.Domain;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers
{
    /// <summary>
    /// 调度内核运维与查询接口（严格经应用层命令服务 / 查询服务调用，不直接依赖 Domain.Kernel 内部对象）
    /// </summary>
    [ApiController, Route("api/kernel")]
    public class KernelController(
        IKernelService kernelCommandService,
        IKernelQueryService kernelQueryService,
        IKernelDeviceTaskQuery deviceTaskQuery,
        Application.Query.Interfaces.IIdentityService identityQueryService
    ) : ControllerBase
    {
        public sealed class ManualRequest
        {
            public string Action { get; set; }
            public int? Vehicle { get; set; }
            public string Cell { get; set; }
            public string JobId { get; set; }
            public int? BackMm { get; set; }
            public bool Immediate { get; set; }
            /// <summary>人工确认货在不在车上（ResendJob 必填）</summary>
            public bool? Loaded { get; set; }
            /// <summary>UnbindJob 用：true = 解绑后单子重新派车，false = 单子留着等人完成或取消</summary>
            public bool Redispatch { get; set; }
            /// <summary>目标层号（MoveToLayer 必填）</summary>
            public int? Layer { get; set; }
            public string Reason { get; set; }
        }

        [HttpGet("status")]
        public async Task<IActionResult> GetStatus() => Ok(await kernelCommandService.Status());

        [HttpGet("floor-traffic"), Produces("application/json")]
        public async Task<IActionResult> GetFloorTraffic([FromQuery] int layer)
        {
            if (layer <= 0) return BadRequest(new { message = "layer 必须为正整数" });

            var traffic = await kernelCommandService.FloorTraffic(layer);
            return traffic is null ? StatusCode(503, new { message = "内核未运行" }) : Ok(traffic);
        }

        [HttpPost("start"), Menu(Menus.Dispatch), Log("启动调度内核")]
        public async Task<IActionResult> Start(CancellationToken ct)
        {
            var (started, reason, failure) = await kernelCommandService.Start(ct);
            return failure == null ? StatusCode(200, new { started, reason }) : FailureResult(failure);
        }

        [HttpPost("stop"), Menu(Menus.Dispatch), Log("停止调度内核")]
        public async Task<IActionResult> Stop(CancellationToken ct)
        {
            var (stopped, failure) = await kernelCommandService.Stop(ct);
            return failure == null ? StatusCode(200, new { stopped }) : FailureResult(failure);
        }

        [HttpPost("manual"), Menu(Menus.Dispatch, Menus.Monitor)]
        public async Task<IActionResult> Manual([FromBody] ManualRequest req, [FromMiddleware] int session)
        {
            if (req == null) return BadRequest(new { done = false, message = "请求体不能为空" });
            // 操作人取当前登录账号，不采信客户端自报，保证人工操作留痕可追溯到人
            var user = await identityQueryService.GetUser(session);
            var (done, message, operationId, failure) = await kernelCommandService.Manual(
                req.Action, req.Vehicle, req.Cell, req.JobId, req.BackMm, req.Immediate, req.Reason, user.Account, req.Loaded, req.Redispatch, req.Layer);
            return failure == null ? StatusCode(200, new { done, message, operationId }) : FailureResult(failure);
        }

        private IActionResult FailureResult(Failure failure) => failure.ErrorCode switch
        {
            nameof(ErrorCode.Conflict) => StatusCode(409, failure),
            nameof(ErrorCode.Gone) => StatusCode(410, failure),
            nameof(ErrorCode.Precondition) => StatusCode(428, failure),
            nameof(ErrorCode.Unknown) => StatusCode(400, failure),
            _ => StatusCode(422, failure)
        };

        [HttpGet("site-runtime")]
        public async Task<IActionResult> GetSiteRuntime([FromQuery] string siteId = null)
        {
            var site = await kernelQueryService.GetSiteRuntime(siteId);
            if (site != null)
            {
                // 库里的 run_state 只在内核启动取写权时写一次，运行状态以内核内存里的为准；内核停着时，暂停派车看库里的（启动后会保持）
                var kernel = await kernelCommandService.Status();
                site.RunState = kernel.Running ? kernel.RunState : "Stopped";
                if (kernel.Running) site.Paused = kernel.DispatchPaused;
                site.Unreported = kernel.Unreported;
            }
            return Ok(site);
        }

        [HttpGet("vehicles")]
        public async Task<IActionResult> GetVehicles([FromQuery] string siteId = null, [FromQuery] int? rmsId = null)
        {
            var vehicles = (await kernelQueryService.GetVehicles(siteId, rmsId)).ToList();
            // 车上的提示只在内核内存里，不落库
            var live = (await kernelCommandService.Status()).Vehicles.ToDictionary(v => v.RmsId);
            foreach (var v in vehicles) v.Wait = live.GetValueOrDefault(v.RmsId)?.Wait;
            return Ok(vehicles);
        }

        [HttpGet("route")]
        public async Task<IActionResult> GetCurrentRoute([FromQuery] string siteId = null, [FromQuery] int? rmsId = null) =>
            rmsId is null
                ? BadRequest(new { message = "rmsId 不能为空" })
                : Ok(await kernelQueryService.GetCurrentRoute(siteId, rmsId.Value));

        [HttpGet("jobs")]
        public async Task<IActionResult> GetJobs([FromQuery] string siteId = null, [FromQuery] bool activeOnly = true, [FromQuery] int? limit = 200) =>
            Ok(await kernelQueryService.GetJobs(siteId, activeOnly, limit));

        [HttpGet("device-tasks")]
        public async Task<IActionResult> GetDeviceTasks([FromQuery] string siteId = null, [FromQuery] string jobId = null, [FromQuery] string routeId = null,
            [FromQuery] int? rmsId = null, [FromQuery] bool? history = null, [FromQuery] int limit = 50) =>
            limit is < 1 or > 200
                ? BadRequest(new { message = "limit 须在 1~200 之间" })
                : Ok(await deviceTaskQuery.GetAsync(siteId, jobId, routeId, rmsId, history, limit));

        [HttpGet("alarms")]
        public async Task<IActionResult> GetAlarms([FromQuery] string siteId = null, [FromQuery] int? rmsId = null, [FromQuery] int? limit = 100) =>
            Ok(await kernelQueryService.GetAlarms(siteId, rmsId, limit));

        [HttpGet("user-ops")]
        public async Task<IActionResult> GetUserOps([FromQuery] string siteId = null, [FromQuery] int? limit = 100) =>
            Ok(await kernelQueryService.GetUserOps(siteId, limit));

        /// <summary>业务操作日志页：人工操作记录按条件分页查询，时间须带时区</summary>
        [HttpGet("user-ops/history"), Menu(Menus.UserOps)]
        public async Task<IActionResult> GetUserOpHistory([FromQuery] string opType, [FromQuery] string state, [FromQuery] string operatorId,
            [FromQuery] string keyword, [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int offset = 0, [FromQuery] int limit = 20)
        {
            if (offset < 0 || limit is < 1 or > 20000) return BadRequest(new { message = "offset 不能小于 0，limit 须在 1~20000 之间" });
            var (items, total) = await kernelQueryService.GetUserOpHistory(opType, state, operatorId, keyword, from?.UtcDateTime, to?.UtcDateTime, offset, limit);
            return Ok(new { items, total });
        }

        /// <summary>避让热点页：from ~ to（含当天，本地日期）按路段汇总退让次数、耽误时间和系统建议</summary>
        [HttpGet("evasion-stats"), Menu(Menus.Evasion)]
        public async Task<IActionResult> GetEvasionStats([FromQuery] DateTime from, [FromQuery] DateTime to, [FromQuery] string siteId = null)
        {
            if (from == default || to < from || (to - from).TotalDays > 366) return BadRequest(new { message = "日期不对：结束日期不能早于开始日期，最多查一年" });
            return Ok(await kernelQueryService.GetEvasionStats(siteId, from.Date, to.Date));
        }
    }
}
