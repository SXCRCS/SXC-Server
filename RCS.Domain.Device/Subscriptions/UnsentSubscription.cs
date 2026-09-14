using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Subscriptions
{
    /// <summary>
    /// 未发送订阅
    /// </summary>
    [Subscription("Device.Unsent")]
    public sealed class UnsentSubscription(
        IInstructionRepository instructionRepository    // 指令仓库
    ) : ISubscription
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public async Task Handle(object payload, CancellationToken cancellationToken)
        {
            (int id, string error) = ((int, string))payload;
            await instructionRepository.UpdateState(id, InstructionState.Ready, $"{{\"error\":\"{error}\"}}");
        }
    }
}
