using Kean.Domain.Interface.Models;
using Kean.Domain.Interface.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.Subscriptions
{
    /// <summary>
    /// 日志订阅
    /// </summary>
    [Subscription("Interface.Log")]
    public sealed class LogSubscription(
        IInterfaceRepository interfaceRepository    // 接口仓库
    ) : ISubscription
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public async Task Handle(object payload, CancellationToken cancellationToken)
        {
            await interfaceRepository.WriteLog(payload as Protocol);
        }
    }
}
