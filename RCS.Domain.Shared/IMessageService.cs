using System.Threading.Tasks;

namespace Kean.Domain.Shared
{
    /// <summary>
    /// 表示消息域共享服务
    /// </summary>
    public interface IMessageService
    {
        /// <summary>
        /// 发送消息
        /// </summary>
        /// <param name="subject">主题</param>
        /// <param name="content">内容</param>
        /// <param name="source">消息源</param>
        /// <param name="targets">目标</param>
        Task SendMessage(string subject, string content, int source, params int[] targets);
    }
}
