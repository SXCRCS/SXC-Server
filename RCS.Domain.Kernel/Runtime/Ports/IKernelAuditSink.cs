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
}
