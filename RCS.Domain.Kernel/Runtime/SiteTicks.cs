using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 拍号换算：拍号只在内存，由 IClock 与拍号原点换算，不落库；拍号原点每次启动（及 ResetAll）重置，库里只存 UTC。
/// 只在循环线程上改原点；无领域依赖。
/// </summary>
internal sealed class SiteTicks
{
    private readonly IClock _clock;
    private readonly SiteMap _map;
    private DateTime _origin;

    public SiteTicks(IClock clock, SiteMap map)
    {
        _clock = clock;
        _map = map;
        _origin = clock.UtcNow;
    }

    // 拍号只在内存：由 IClock 换算，不落库
    public int Now => (int)Math.Floor((_clock.UtcNow - _origin).TotalMilliseconds / _map.TickMs);

    /// <summary>拍号换算回 UTC（拍起点）：最后确认时刻等只在内存记拍号的量落库时用（拍号原点跨重启会变，库里只存 UTC）</summary>
    public DateTime TickToUtc(int tick) => _origin.AddMilliseconds(tick * _map.TickMs);

    /// <summary>UTC → 拍号：作业库启动加载时把库里的 UTC 计时换回本次进程的拍号（拍号原点每次启动重置）</summary>
    public int TickOfUtc(DateTime utc) => (int)Math.Floor((utc - _origin).TotalMilliseconds / _map.TickMs);

    /// <summary>ResetAll：拍号原点重置为当前时刻</summary>
    public void ResetOrigin() => _origin = _clock.UtcNow;
}
