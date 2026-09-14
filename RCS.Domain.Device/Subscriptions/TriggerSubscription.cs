using Kean.Domain.Device.Models;
using Kean.Domain.Shared;
using Kean.Infrastructure.Utilities;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Subscriptions
{
    /// <summary>
    /// 设备申请订阅
    /// </summary>
    [Subscription("Device.Trigger")]
    public sealed class TriggerSubscription(
        IInterfaceService interfaceService  // 接口代理
    ) : ISubscription
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public async Task Handle(object payload, CancellationToken cancellationToken)
        {
            var trigger = payload as Trigger;
            await interfaceService.SyncOutput(
                scope: "WMS", 
                function: "Apply", 
                unique: null,
                message: JsonHelper.Serialize(trigger),
                data: trigger);
        }
    }
}
