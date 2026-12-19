using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>内核审计与告警外发端口</summary>
public interface IKernelAuditSink
{
    Task WriteAuditAsync(KernelAuditEvent e);
    Task WriteAlarmAsync(Alarm alarm);
    /// <summary>告警复位：给还没复位的告警写复位时间。rmsId 为空 = 场地告警；kind 为空 = 该车全部</summary>
    Task ClearAlarmsAsync(int? rmsId, AlarmKind? kind, DateTime utc);
    /// <summary>全局格 → 格码（告警记位置用，会话组装时给）</summary>
    Func<int, string?>? CodeOf { set; }
}
