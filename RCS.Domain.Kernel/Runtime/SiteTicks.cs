using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 拍号换算（方案 §7.1，T1）：拍号只在内存，由 IClock 与拍号原点换算，不落库；拍号原点每次启动（及 ResetAll）重置，库里只存 UTC。
/// 只在循环线程上改原点；无领域依赖。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 2 步）自 SiteRuntime.Now / _origin 与 SiteRuntime.Recovery 的 TickToUtc / TickOfUtc 抽出，逻辑不变。
/// </summary>
internal sealed class SiteTicks
{
    private readonly IClock _clock;
    private readonly SiteMap _map;   // 拍长 TickMs 每次现读（与原实现一致）
    private DateTime _origin;

    public SiteTicks(IClock clock, SiteMap map)
    {
        _clock = clock;
        _map = map;
        _origin = clock.UtcNow;
    }

    // yzc: 拍号只在内存：由 IClock 换算，不落库（方案 §7.1，T1）
    public int Now => (int)Math.Floor((_clock.UtcNow - _origin).TotalMilliseconds / _map.TickMs);

    /// <summary>shk：拍号换算回 UTC（拍起点）：最后确认时刻等只在内存记拍号的量落库时用（拍号原点跨重启会变，库里只存 UTC）【迁移方案§2.3.8】</summary>
    public DateTime TickToUtc(int tick) => _origin.AddMilliseconds(tick * _map.TickMs);

    /// <summary>shk：UTC → 拍号：作业库启动加载时把库里的 UTC 计时换回本次进程的拍号（拍号原点每次启动重置）【迁移方案§2.3.12 E-2】</summary>
    public int TickOfUtc(DateTime utc) => (int)Math.Floor((utc - _origin).TotalMilliseconds / _map.TickMs);

    /// <summary>ResetAll：拍号原点重置为当前时刻</summary>
    public void ResetOrigin() => _origin = _clock.UtcNow;
}
