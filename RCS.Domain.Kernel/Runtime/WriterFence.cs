namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 场地写权：
/// 本实例持有的写权令牌（Recover 时取得；0 = 存储不支持写权 / 尚未取得）、
/// 写权被新实例接管后的 fail-closed 标志。
/// </summary>
internal sealed class WriterFence
{
    private long _token;
    private volatile bool _fenced;

    /// <summary>当前持有的写权令牌（诊断 / 宿主日志用）</summary>
    public long Token => Interlocked.Read(ref _token);

    /// <summary>写权已被新实例接管：之后拒绝全部写入（含 Recover）与许可</summary>
    public bool IsFenced => _fenced;

    /// <summary>取得写权：记下令牌</summary>
    public void Acquire(long fencingToken) => Interlocked.Exchange(ref _token, fencingToken);

    /// <summary>进入 fail-closed；只有第一次返回 true（调用方据此只告警一次）</summary>
    public bool TryEnterFenced()
    {
        if (_fenced) return false;
        _fenced = true;
        return true;
    }
}
