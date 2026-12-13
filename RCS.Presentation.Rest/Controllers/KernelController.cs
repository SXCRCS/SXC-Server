using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Application.Query.Interfaces;
using Kean.Domain;
using Microsoft.AspNetCore.Mvc;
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
        IKernelQueryService kernelQueryService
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
            public string Reason { get; set; }
            public string OperatorId { get; set; }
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

        [HttpPost("start")]
        public async Task<IActionResult> Start(CancellationToken ct)
        {
            var (started, reason, failure) = await kernelCommandService.Start(ct);
            return failure == null ? StatusCode(200, new { started, reason }) : FailureResult(failure);
        }

        [HttpPost("stop")]
        public async Task<IActionResult> Stop(CancellationToken ct)
        {
            var (stopped, failure) = await kernelCommandService.Stop(ct);
            return failure == null ? StatusCode(200, new { stopped }) : FailureResult(failure);
        }

        [HttpPost("manual")]
        public async Task<IActionResult> Manual([FromBody] ManualRequest req)
        {
            if (req == null) return BadRequest(new { done = false, message = "请求体不能为空" });
            var (done, message, operationId, failure) = await kernelCommandService.Manual(
                req.Action, req.Vehicle, req.Cell, req.JobId, req.BackMm, req.Immediate, req.Reason, req.OperatorId);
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
        public async Task<IActionResult> GetSiteRuntime([FromQuery] string siteId = null) =>
            Ok(await kernelQueryService.GetSiteRuntime(siteId));

        [HttpGet("vehicles")]
        public async Task<IActionResult> GetVehicles([FromQuery] string siteId = null, [FromQuery] int? rmsId = null) =>
            Ok(await kernelQueryService.GetVehicles(siteId, rmsId));

        [HttpGet("route")]
        public async Task<IActionResult> GetCurrentRoute([FromQuery] string siteId = null, [FromQuery] int? rmsId = null) =>
            rmsId is null
                ? BadRequest(new { message = "rmsId 不能为空" })
                : Ok(await kernelQueryService.GetCurrentRoute(siteId, rmsId.Value));

        [HttpGet("jobs")]
        public async Task<IActionResult> GetJobs([FromQuery] string siteId = null, [FromQuery] bool activeOnly = true, [FromQuery] int? limit = 200) =>
            Ok(await kernelQueryService.GetJobs(siteId, activeOnly, limit));

        [HttpGet("alarms")]
        public async Task<IActionResult> GetAlarms([FromQuery] string siteId = null, [FromQuery] int? rmsId = null, [FromQuery] int? limit = 100) =>
            Ok(await kernelQueryService.GetAlarms(siteId, rmsId, limit));

        [HttpGet("user-ops")]
        public async Task<IActionResult> GetUserOps([FromQuery] string siteId = null, [FromQuery] int? limit = 100) =>
            Ok(await kernelQueryService.GetUserOps(siteId, limit));
    }
}
