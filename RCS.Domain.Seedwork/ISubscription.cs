using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 表示订阅
    /// </summary>
    public interface ISubscription
    {
        /// <summary>
		/// 处理程序
		/// </summary>
		/// <param name="payload">负载</param>
        /// <param name="cancellationToken">取消标记</param>
        Task Handle(object payload, CancellationToken cancellationToken);
    }
}
