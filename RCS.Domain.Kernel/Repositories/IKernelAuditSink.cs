// shk：迁自 kernel-demo Scheduling.Contracts/Ports.cs（第 59-70 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Repositories，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Repositories;

/// <summary>
/// shk：内核审计 / 告警外发端口（内核 → 宿主）。内核原来只把审计事件与告警留在内存环形缓冲（各 1000 条），只能靠 Query 拉取，
/// shk：缓冲被覆盖就丢；接入本端口后，每条审计事件与告警按产生顺序推给宿主落库（kernel_audit / 告警表）。
/// shk：调用发生在独立的有序发布任务上（不在单写者循环线程上），实现可以做 I/O，但不得回调内核写入口；异常被隔离并记告警，不影响内核【迁移方案§1.2 / §5-C-14】
/// </summary>
public interface IKernelAuditSink {
    /// <summary>shk：一条结构化审计事件（Seq 单调递增，内核重启后从头计）</summary>
    void WriteAudit(KernelAuditEvent e);
    /// <summary>shk：一条告警（含级别、类别、车号、说明）</summary>
    void WriteAlarm(Alarm alarm);
}

