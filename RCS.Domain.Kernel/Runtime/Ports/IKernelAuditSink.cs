namespace Kean.Domain.Kernel.Runtime;

/// <summary>内核审计与告警外发端口</summary>
public interface IKernelAuditSink
{
    void WriteAudit(KernelAuditEvent e);
    void WriteAlarm(Alarm alarm);
}
