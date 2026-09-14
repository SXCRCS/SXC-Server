using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 表示事件总线
    /// </summary>
    public interface IEventBus
    {
        /// <summary>
        /// 发布事件
        /// </summary>
        /// <param name="topic">主题</param>
        /// <param name="payload">负载</param>
        /// <param name="cancellationToken">取消标记</param>
        Task Publish(string topic, object payload, CancellationToken cancellationToken = default);
    }
}
