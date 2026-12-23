namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 内核审计历史（列与 kernel_audit 一致）：由 DeviceTaskArchiveJob 定时迁入，kernel_audit 只留刚写的。
    /// </summary>
    public class kernel_audit_his : kernel_audit
    {
    }
}
