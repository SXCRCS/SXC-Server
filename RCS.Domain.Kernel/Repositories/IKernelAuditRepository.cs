namespace Kean.Domain.Kernel.Repositories;

/// <summary>内核审计、告警与旧系统日志持久化仓储接口（对应 kernel_audit / vehicle_alarm / T_SYS_LOG）</summary>
public interface IKernelAuditRepository
{
    Task<long> GetFencingTokenAsync(string siteId);
    Task<bool> AuditExistsForUpdateAsync(string siteId, Guid operationId, string kind);
    Task InsertAuditAsync(KernelAuditRowModel model);
    Task InsertAlarmAsync(VehicleAlarmRowModel model);
    Task InsertSysLogAsync(KernelSysLogRowModel model);
}
