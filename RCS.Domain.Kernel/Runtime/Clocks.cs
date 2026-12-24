namespace Kean.Domain.Kernel.Runtime;

/// <summary>系统时钟（生产用）；仿真 / 回放注入可控时钟</summary>
public sealed class SystemClock : IClock {
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>
/// 单调时钟——构造时记一次系统 UTC 作基准，之后用 Stopwatch 的单调计时累加：UtcNow = 基准 + 已流逝时间。
/// 作用：系统时间被 NTP 回拨 / 手工改时间时，内核拍号（由 UtcNow 换算）不会倒退，软预约窗口、挂起超时、离线计时不会错乱；
/// 代价是长时间运行后与墙钟有微小漂移（只影响审计里显示的时刻，不影响调度判定）。生产宿主用它替代 SystemClock
/// </summary>
public sealed class MonotonicClock : IClock {
    private readonly DateTime _baseUtc;
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>baseUtc 为空时取当前系统 UTC 作基准（宿主一般不传）</summary>
    public MonotonicClock(DateTime? baseUtc = null) {
        _baseUtc = DateTime.SpecifyKind(baseUtc ?? DateTime.UtcNow, DateTimeKind.Utc);
    }

    public DateTime UtcNow => _baseUtc + _sw.Elapsed;
}

