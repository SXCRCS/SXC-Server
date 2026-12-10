using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 内核日志：告警与结构化审计事件的内存环形缓冲（各最近 1000 条）+ 审计单调序号，并按产生顺序交给有序外发通道。
/// 只在循环线程上调用（单写者）。最底层组件：只依赖时钟、拍号与 HostOutbox，不回调任何领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 1 步）自 SiteRuntime.Raise 与 SiteRuntime.Occupancy.Audit 抽出，逻辑不变。
/// </summary>
internal sealed class KernelJournal
{
    private readonly IClock _clock;
    private readonly Func<int> _now;
    private readonly HostOutbox _host;
    private readonly List<Alarm> _alarms = new();
    // yzc: 【章节8.4-Shk-执行期占用】审计事件环形缓冲（最近 1000 条）与单调序号
    private readonly List<KernelAuditEvent> _audit = new();
    private long _auditSeq;

    public KernelJournal(IClock clock, Func<int> now, HostOutbox host)
    {
        _clock = clock;
        _now = now;
        _host = host;
    }

    /// <summary>当前告警缓冲（快照构造时 ToList 拷贝）</summary>
    public IReadOnlyList<Alarm> Alarms => _alarms;

    /// <summary>当前审计事件缓冲（快照构造时 ToList 拷贝）</summary>
    public IReadOnlyList<KernelAuditEvent> AuditEvents => _audit;

    public void Raise(AlarmLevel level, AlarmKind kind, int? rmsId, string msg) {
        var a = new Alarm(_clock.UtcNow, level, kind, rmsId, msg);
        _alarms.Add(a);
        if (_alarms.Count > 1000) _alarms.RemoveRange(0, _alarms.Count - 1000);
        _host.EmitAlarm(a);   // shk：同时交给审计外发通道（接了 IKernelAuditSink 才有效），内存缓冲被覆盖也不丢【迁移方案§5-C-14】
    }

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】追加一条审计事件（门锁内调用）</summary>
    public void Audit(Func<long, int, DateTime, KernelAuditEvent> make) {
        var e = make(++_auditSeq, _now(), _clock.UtcNow);
        _audit.Add(e);
        if (_audit.Count > 1000) _audit.RemoveRange(0, _audit.Count - 1000);
        _host.EmitAudit(e);   // shk：同时交给审计外发通道（接了 IKernelAuditSink 才有效），按产生顺序落库，环形缓冲覆盖也不丢【迁移方案§5-C-14】
    }

    /// <summary>场地重置：清告警缓冲（审计序号不清零，与原 ResetAll 一致）</summary>
    public void ClearAlarms() => _alarms.Clear();

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】审计事件随场地重置清空（序号不清零）</summary>
    public void ClearAudit() => _audit.Clear();
}
