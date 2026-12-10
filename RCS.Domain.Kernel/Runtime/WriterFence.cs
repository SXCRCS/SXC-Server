using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 场地写权与操作身份（v0.4 §1.3 / §3.7；迁移方案 §2.1 阶段0 写组接口）：
/// 本实例持有的写权令牌（Recover 时取得；0 = 存储不支持写权 / 尚未取得）、操作序号（只在循环线程上读写）、
/// 写权被新实例接管后的 fail-closed 标志。
/// 2026-12-09 DDD 重构自 SiteRuntime.Host 抽出，逻辑不变。
/// </summary>
internal sealed class WriterFence
{
    private long _token;
    private long _opSeq;
    private volatile bool _fenced;

    /// <summary>当前持有的写权令牌（诊断 / 宿主日志用）</summary>
    public long Token => Interlocked.Read(ref _token);

    /// <summary>写权已被新实例接管：之后拒绝全部写入（含 Recover）与许可</summary>
    public bool IsFenced => _fenced;

    /// <summary>取得写权：记下令牌并把操作序号清零（之后每个写组的操作号都由"令牌 + 序号"确定，换实例必然换令牌）</summary>
    public void Acquire(long fencingToken)
    {
        Interlocked.Exchange(ref _token, fencingToken);
        _opSeq = 0;
    }

    /// <summary>
    /// 生成一次安全写操作的身份：操作号 = 写权令牌（前 8 字节）+ 本实例操作序号（后 8 字节）组成的 Guid。
    /// 不用 Guid.NewGuid，保持内核"同一串输入重放得到同一串输出"；存储据操作号写 kernel_operation 回执、对同号重试做幂等
    /// </summary>
    public KernelOperation NewOperation(string kind, int rmsId, string? requestId, DateTime utcNow)
    {
        Span<byte> b = stackalloc byte[16];
        BitConverter.TryWriteBytes(b[..8], Interlocked.Read(ref _token));
        BitConverter.TryWriteBytes(b[8..], ++_opSeq);
        return new KernelOperation(new Guid(b), kind, rmsId, requestId, utcNow);
    }

    /// <summary>进入 fail-closed；只有第一次返回 true（调用方据此只告警一次）</summary>
    public bool TryEnterFenced()
    {
        if (_fenced) return false;
        _fenced = true;
        return true;
    }
}
