namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 行走请求历史（列与 move_request 一致）：跟着作业一起迁入；没有作业号的请求（人工移车、避让）按自己的结束时间迁入。
    /// </summary>
    public class move_request_his : move_request
    {
    }
}
