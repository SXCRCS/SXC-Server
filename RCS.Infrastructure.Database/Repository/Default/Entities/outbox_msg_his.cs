namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 作业状态消息历史（列与 outbox_msg 一致）：已处理完的消息由 DeviceTaskArchiveJob 定时迁入，outbox_msg 只留没处理的。
    /// </summary>
    public class outbox_msg_his : outbox_msg
    {
    }
}
