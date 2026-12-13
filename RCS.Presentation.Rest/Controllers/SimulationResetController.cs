#nullable enable

using Kean.Application.Command.Implements;
using Kean.Domain.Kernel.Repositories;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Presentation.Rest.Controllers;

[ApiController, Route("api/kernel")]
public sealed class SimulationResetController(
    SimulationResetService reset,
    IConfiguration configuration,
    IHostEnvironment environment,
    IDataProtectionProvider dataProtectionProvider,
    ILogger<SimulationResetController> logger) : ControllerBase
{
    public sealed record ResetRequest(string Mode, string Confirmation);

    private const string AuthCookieName = "sswcs_reset_auth";
    private static readonly TimeSpan AuthLifetime = TimeSpan.FromMinutes(30);

    [HttpGet("reset-ui"), Anonymous]
    public IActionResult ResetPage()
    {
        if (!SimulationEnabled()) return NotFound();
        if (!IsLoopback()) return StatusCode(403);
        return IsAuthenticated()
            ? HtmlContent(ResetHtml)
            : HtmlContent(BuildLoginHtml());
    }

    [HttpPost("reset-login"), Anonymous]
    public IActionResult Login([FromForm] string? username, [FromForm] string? password)
    {
        if (!SimulationEnabled()) return NotFound();
        if (!IsLoopback()) return StatusCode(403);
        if (!CredentialsValid(username, password))
            return HtmlContent(BuildLoginHtml("账号或密码错误。"), 401);

        var expires = DateTimeOffset.UtcNow.Add(AuthLifetime);
        var payload = $"{ExpectedUsername}|{expires.ToUnixTimeSeconds()}";
        Response.Cookies.Append(AuthCookieName, Protector.Protect(payload), new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            Expires = expires,
            MaxAge = AuthLifetime,
            Path = "/api/kernel",
            SameSite = SameSiteMode.Strict,
            Secure = Request.IsHttps
        });
        return Redirect("/api/kernel/reset-ui");
    }

    [HttpPost("reset-logout"), Anonymous]
    public IActionResult Logout()
    {
        if (!SimulationEnabled()) return NotFound();
        if (!IsLoopback()) return StatusCode(403);
        Response.Cookies.Delete(AuthCookieName, new CookieOptions
        {
            Path = "/api/kernel",
            SameSite = SameSiteMode.Strict,
            Secure = Request.IsHttps
        });
        return Redirect("/api/kernel/reset-ui");
    }

    [HttpPost("reset")]
    [Anonymous]
    public async Task<IActionResult> Reset([FromBody] ResetRequest request, CancellationToken ct)
    {
        if (!SimulationEnabled()) return NotFound();
        if (!IsLoopback()) return StatusCode(403);
        if (!IsAuthenticated()) return Unauthorized(new { message = "登录已失效，请刷新页面重新登录。" });
        if (request?.Mode is not ("kernel" or "full") ||
            request.Confirmation != (request.Mode == "full" ? "完整重置" : "重置内核"))
            return BadRequest(new { message = "重置模式或确认文字不匹配。" });
        try
        {
            var result = await reset.RunAsync(request.Mode == "full", ct);
            return StatusCode(result.Started ? 200 : 503, new
            {
                committed = result.Committed, started = result.Started, backup = result.Backup, message = result.Message
            });
        }
        catch (ResetRejectedException ex) { return Conflict(new { message = ex.Message }); }
        catch (Exception ex)
        {
            logger.LogError(ex, "模拟重置异常");
            return StatusCode(500, new { message = "重置异常，请核对服务日志及备份记录后再操作。" });
        }
    }

    private bool SimulationEnabled()
    {
        var settings = configuration.GetSection("Kernel:Simulation");
        return environment.IsDevelopment()
            && settings.GetValue<bool>("Enabled")
            && settings.GetValue<bool>("AllowReset")
            && settings.GetValue<bool>("BackupBeforeReset")
            && CredentialsConfigured;
    }

    private bool CredentialsConfigured =>
        !string.IsNullOrWhiteSpace(ExpectedUsername) && !string.IsNullOrEmpty(ExpectedPassword);

    private string ExpectedUsername =>
        configuration["Kernel:Simulation:ResetAuth:Username"]?.Trim() ?? "";

    private string ExpectedPassword =>
        configuration["Kernel:Simulation:ResetAuth:Password"] ?? "";

    private IDataProtector Protector =>
        dataProtectionProvider.CreateProtector("Kean.Presentation.Rest.SimulationReset.Auth.v1");

    private bool IsLoopback() =>
        HttpContext.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

    private bool CredentialsValid(string? username, string? password)
    {
        if (!CredentialsConfigured) return false;
        return FixedTimeEquals(username?.Trim() ?? "", ExpectedUsername)
            && FixedTimeEquals(password ?? "", ExpectedPassword);
    }

    private bool IsAuthenticated()
    {
        var cookie = Request.Cookies[AuthCookieName];
        if (string.IsNullOrWhiteSpace(cookie) || !CredentialsConfigured) return false;
        try
        {
            var parts = Protector.Unprotect(cookie).Split('|', 2);
            return parts.Length == 2
                && FixedTimeEquals(parts[0], ExpectedUsername)
                && long.TryParse(parts[1], out var expires)
                && expires > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool FixedTimeEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(left)),
            SHA256.HashData(Encoding.UTF8.GetBytes(right)));

    private IActionResult HtmlContent(string html, int statusCode = 200)
    {
        Response.Headers.CacheControl = "no-store";
        return new ContentResult
        {
            Content = html,
            ContentType = "text/html; charset=utf-8",
            StatusCode = statusCode
        };
    }

    private static string BuildLoginHtml(string? error = null) => LoginHtml
        .Replace("{{ERROR_STYLE}}", error == null ? "display:none" : "display:block")
        .Replace("{{ERROR}}", WebUtility.HtmlEncode(error ?? ""));

    private const string LoginHtml = """
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>登录模拟环境重置</title>
  <style>
    :root { color-scheme: light; font-family: system-ui, sans-serif; color: #203046; background: #eef3f8; }
    * { box-sizing: border-box; }
    body { margin: 0; min-height: 100vh; display: grid; place-items: center; }
    main { width: min(440px, calc(100% - 32px)); padding: 32px; border-radius: 16px; background: white; box-shadow: 0 12px 40px #233a5220; }
    h1 { margin: 0 0 10px; font-size: 24px; }
    p { margin: 0 0 24px; line-height: 1.7; color: #52677c; }
    label { display: grid; gap: 8px; margin-top: 16px; font-weight: 600; }
    input { width: 100%; padding: 12px 14px; border: 1px solid #bdcad8; border-radius: 8px; font: inherit; outline: none; }
    input:focus { border-color: #315f8c; box-shadow: 0 0 0 3px #315f8c1f; }
    .error { margin-top: 16px; padding: 11px 13px; border-radius: 8px; color: #8d221e; background: #fff0ef; }
    .actions { display: flex; gap: 12px; align-items: center; margin-top: 24px; }
    button, a { padding: 11px 18px; border-radius: 8px; font: inherit; text-decoration: none; cursor: pointer; }
    button { border: 0; color: white; background: #315f8c; }
    a { color: #315f8c; border: 1px solid #bdcad8; }
  </style>
</head>
<body>
<main>
  <h1>模拟环境重置</h1>
  <p>请输入本地重置账号。登录有效期为 30 分钟，仅允许本机访问。</p>
  <form method="post" action="/api/kernel/reset-login">
    <label>账号<input name="username" autocomplete="username" autofocus required></label>
    <label>密码<input name="password" type="password" autocomplete="current-password" required></label>
    <div class="error" role="alert" style="{{ERROR_STYLE}}">{{ERROR}}</div>
    <div class="actions">
      <button type="submit">登录</button>
      <a href="/api/index.html">返回 Swagger</a>
    </div>
  </form>
</main>
</body>
</html>
""";

    private const string ResetHtml = """
<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>模拟环境重置</title>
  <style>
    :root { color-scheme: light; font-family: system-ui, sans-serif; color: #203046; background: #eef3f8; }
    body { margin: 0; min-height: 100vh; display: grid; place-items: center; }
    main { width: min(620px, calc(100% - 32px)); padding: 32px; border-radius: 16px; background: white; box-shadow: 0 12px 40px #233a5220; }
    h1 { margin: 0 0 12px; font-size: 24px; }
    p { line-height: 1.7; color: #52677c; }
    .actions { display: flex; gap: 12px; align-items: center; margin-top: 24px; }
    button, a { padding: 11px 18px; border-radius: 8px; font: inherit; text-decoration: none; cursor: pointer; }
    button { border: 0; color: white; background: #a52a25; }
    button:disabled { cursor: wait; opacity: .55; }
    button.secondary { color: #315f8c; background: #eef3f8; border: 1px solid #bdcad8; }
    a { color: #315f8c; border: 1px solid #bdcad8; }
    form { margin: 0; }
    output { display: block; min-height: 48px; margin-top: 22px; padding: 14px; border-radius: 8px; background: #f4f7fa; line-height: 1.6; white-space: pre-wrap; }
  </style>
</head>
<body>
<main>
  <h1>模拟环境一键重置</h1>
  <p>点击后直接停止内核、备份数据、清理内核运行记录并重新启动。未派发的 RMS 任务会保留，地图、设备配置、WCS 任务和历史审计不会删除。</p>
  <p><strong>执行前请确认模拟车辆已停稳且空载。</strong></p>
  <div class="actions">
    <button id="reset">一键重置内核</button>
    <form method="post" action="/api/kernel/reset-logout">
      <button class="secondary" type="submit">退出登录</button>
    </form>
    <a href="/api/index.html">返回 Swagger</a>
  </div>
  <output id="result" aria-live="polite">等待操作。</output>
</main>
<script>
  const button = document.getElementById('reset');
  const result = document.getElementById('result');
  button.addEventListener('click', async () => {
    button.disabled = true;
    result.textContent = '正在备份和重置，请勿重复操作…';
    try {
      const response = await fetch('/api/kernel/reset', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ mode: 'kernel', confirmation: '重置内核' })
      });
      const data = await response.json().catch(() => ({}));
      const backup = data.backup ? '\n备份架构：' + data.backup : '';
      result.textContent = (data.message || '请求失败，请查看服务日志。') + backup;
      if (response.status === 401) {
        setTimeout(() => location.href = '/api/kernel/reset-ui', 1000);
        return;
      }
      if (response.status === 400 || response.status === 409) button.disabled = false;
    } catch {
      result.textContent = '连接中断，结果未知。请核对服务日志和数据库备份，勿重复点击。';
    }
  });
</script>
</body>
</html>
""";
}
