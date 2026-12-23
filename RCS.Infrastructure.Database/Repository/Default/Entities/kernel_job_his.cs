namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 内核作业历史（列与 kernel_job 一致）：已完成、已作废的作业由 DeviceTaskArchiveJob 定时迁入，kernel_job 只留没结束的。
    /// 任务号会循环使用，同一个 job_id 可以有多行，按 claim_version、created_at_utc 区分。
    /// </summary>
    public class kernel_job_his : kernel_job
    {
    }
}
