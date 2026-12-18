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
            await instructionRepository.UpdateState(id, InstructionState.Ready,
                new Newtonsoft.Json.Linq.JObject { ["error"] = error }.ToString(Newtonsoft.Json.Formatting.None));
        }
    }
}
