#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Domain.Kernel;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers;

// 只读组合入口。菜单权由 MenuFilter 按 [Menu] 校验，这里校验本站归属；各功能的查询服务按 action 注入。
[ApiController, Route("api"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WebReadController(IWebReadSite scope, KernelOptions options,
    IConfiguration settings, ILogger<WebReadController> logger) : ControllerBase
{
    private const int MaxControls = 100;

    [HttpGet("control/daily"), Menu(Menus.Monitor)]
    public Task<IActionResult> Daily([FromServices] IDailyTaskQuery query, [FromQuery] string? date = null) =>
        Read(false, async (site, stop) =>
        {
            var day = Day(date);
            return Ok(await query.GetAsync(site, Zone(), day, DateTimeOffset.UtcNow, stop));
        }, "date");

    [HttpGet("kernel/alarm-records"), Menu(Menus.Alarms)]
    public Task<IActionResult> Records([FromServices] IAlarmRecordsQuery query, [FromQuery] string source) =>
        Read(source is "history" or "current", async (site, stop) =>
        {
            if (source is not ("kernel" or "history" or "current")) return InvalidParameters();
            return Ok(await query.GetAsync(site, source, stop));
        }, "source");

    [HttpGet("kernel/alarm-analysis"), Menu(Menus.Alarms)]
    public Task<IActionResult> Analysis([FromServices] IAlarmAnalysisQuery query, [FromQuery] string source,
        [FromQuery] string period, [FromQuery] string? date = null) =>
        Read(source == "history", async (site, stop) =>
        {
            if (source is not ("kernel" or "history") || period is not ("day" or "week" or "month" or "year"))
                return InvalidParameters();
            var clock = new AlarmSiteClock(site, Zone().Id, settings["AlarmAnalysis:HistorySiteId"],
                settings["AlarmAnalysis:HistoryDatabase"]);
            return Ok(await query.GetAsync(clock, source, period, Day(date), DateTimeOffset.UtcNow, stop));
        }, "source", "period", "date");

    [HttpGet("kernel/flows"), Menu(Menus.Dispatch)]
    public Task<IActionResult> KernelFlows([FromServices] IKernelFlowQuery query, [FromQuery] int limit = 50) =>
        Read(false, async (site, stop) =>
        {
            if (limit is < 1 or > 100) return InvalidParameters();
            return Ok(await query.GetAsync(site, limit, stop));
        }, "limit");

    [HttpGet("kernel/flows/business"), Menu(Menus.Orders)]
    // limit：最近窗口（监控页需关注面板）；controlIds：业务单据页当前页的单号，翻到任意历史页都能对上。二者只能传一个。
    public Task<IActionResult> Business([FromServices] IBusinessFlowQuery query, [FromQuery] int? limit = null,
        [FromQuery] string? controlIds = null) =>
        Read(false, async (site, stop) =>
        {
            if (controlIds != null)
                return limit == null && ControlIds(controlIds) is { } ids
                    ? Ok(await query.GetSelectedAsync(site, Zone(), ids, stop))
                    : InvalidParameters();
            if (limit is not (>= 1 and <= 100)) return InvalidParameters();
            return Ok(await query.GetRecentAsync(site, Zone(), limit.Value, stop));
        }, "limit", "controlIds");

    private async Task<IActionResult> Read(bool deviceArchive,
        Func<string, CancellationToken, Task<IActionResult>> load, params string[] keys)
    {
        if (Request.ContentLength > 0 || HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true ||
            Request.Query.Any(p => !keys.Contains(p.Key, StringComparer.Ordinal) ||
                p.Value.Count != 1 || string.IsNullOrWhiteSpace(p.Value[0])))
            return InvalidParameters();

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timer.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var site = settings["Kernel:SiteId"];
            if (site == null || site != options.SiteId ||
                !Regex.IsMatch(site, @"\A[A-Za-z0-9_.:\-]{1,32}\z", RegexOptions.CultureInvariant))
                return StatusCode(503, new { message = "未配置有效站点，无法确定查询范围。" });
            var archiveName = deviceArchive ? settings["AlarmAnalysis:HistoryDatabase"] : null;
            if (deviceArchive && (site != settings["AlarmAnalysis:HistorySiteId"] ||
                string.IsNullOrWhiteSpace(archiveName) || archiveName.Length > 128))
                throw new AlarmHistoryNotScopedException();
            await scope.VerifyAsync(site, archiveName, timer.Token).WaitAsync(timer.Token);
            return await load(site, timer.Token).WaitAsync(timer.Token);
        }
        catch (InvalidAlarmPeriodException) { return InvalidParameters(); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == "date") { return InvalidParameters(); }
        catch (AlarmHistoryNotScopedException)
        {
            return UnprocessableEntity(new { code = "HISTORY_NOT_SCOPED", message = "设备数据未确认独立归属本站，无法查询。" });
        }
        catch (TimeZoneNotFoundException)
        {
            return StatusCode(503, new { message = "请配置有效的仓库时区 RCS_TASK_TIME_ZONE。" });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            logger.LogWarning("只读查询未完成 {Path} {ExceptionType}", Request.Path, e.GetType().Name);
            return StatusCode(503, new { message = "站点、内核快照或数据源不可用，未返回过期数据。" });
        }
    }

    private TimeZoneInfo Zone()
    {
        var id = settings["RCS_TASK_TIME_ZONE"];
        return string.IsNullOrWhiteSpace(id) ? throw new TimeZoneNotFoundException() : TimeZoneInfo.FindSystemTimeZoneById(id);
    }

    private static int[]? ControlIds(string? value)
    {
        var parts = value?.Split(',') ?? [];
        var ids = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out ids[i]) || ids[i] <= 0) return null;
        ids = ids.Distinct().ToArray();
        return ids.Length is > 0 and <= MaxControls ? ids : null;
    }

    private static DateOnly? Day(string? value)
    {
        if (value == null) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            return day;
        throw new ArgumentOutOfRangeException("date");
    }

    private BadRequestObjectResult InvalidParameters() =>
        BadRequest(new { message = "查询参数无效，请核对报警来源、统计周期、日期或记录数。" });
}
