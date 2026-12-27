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
            // shk：用 JObject 生成，原因里带引号、反斜杠时 JSON 也不会坏
            // 只给还没发出去的记原因：这里是排队处理的，处理到时可能已经发出去、被取消了
            await instructionRepository.UpdateState(id, InstructionState.Ready, [InstructionState.Ready],
                new Newtonsoft.Json.Linq.JObject { ["error"] = error }.ToString(Newtonsoft.Json.Formatting.None));
        }
    }
}
