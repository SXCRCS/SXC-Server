using Kean.Application.Command.Implements;
using Kean.Domain.Kernel.Repositories;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers;

[ApiController, Route("api/kernel")]
public sealed class SimulationResetController(SimulationResetService reset, ILogger<SimulationResetController> logger) : ControllerBase
{
    public sealed record ResetRequest(string Mode, string Confirmation);

    [HttpPost("reset")]
    public async Task<IActionResult> Reset([FromBody] ResetRequest request, CancellationToken ct)
    {
        if (!HttpContext.RequestServices.SimulationEnabled()) return NotFound();
        if (HttpContext.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)
            || HttpContext.Items["session"] is not int userId)
            return StatusCode(403);
        if (request?.Mode is not ("kernel" or "full") ||
            request.Confirmation != (request.Mode == "full" ? "完整重置" : "重置内核"))
            return BadRequest(new { message = "重置模式或确认文字不匹配。" });
        try
        {
            var result = await reset.RunAsync(userId, request.Mode == "full", ct);
            return StatusCode(result.Started ? 200 : 503, new
            {
                committed = result.Committed, started = result.Started, backup = result.Backup, message = result.Message
            });
        }
        catch (UnauthorizedAccessException) { return StatusCode(403); }
        catch (ResetRejectedException ex) { return Conflict(new { message = ex.Message }); }
        catch (Exception ex)
        {
            logger.LogError(ex, "模拟重置异常，用户 {UserId}", userId);
            return StatusCode(500, new { message = "重置异常，请核对服务日志及备份记录后再操作。" });
        }
    }
}
