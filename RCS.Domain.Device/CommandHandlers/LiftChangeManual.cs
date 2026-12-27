using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Lifts;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// shk：任务中心对换层指令组的"完成 / 删除"（2026-12-18 换层重构，用户确认）：结束换层统一用"完成指令组"或"删除指令组"
    /// shk：（对"车出提升机"点"完成指令"也一样），都转内核结束换层：车好好的但没停稳 / 在轿厢里由内核拒绝；不写出车完成 6，提升机由 PLC 自己处理（用户 2026-12-26 定），
    /// shk：该车路线按失败结束（车交人工），这里再删整组行。不调 WMS 完成 / 取消（换层组不是 WMS 任务）。
    /// </summary>
    internal static class LiftChangeManual
    {
        /// <param name="wholeGroup">完成指令组 / 删除指令组</param>
        /// <param name="complete">完成（否则删除）</param>
        public static async Task EndAsync(Instruction instruction, bool wholeGroup, bool complete, IKernelManualPort kernel,
            IInstructionRepository instructions, ICommandBus bus, ILogger logger, string property, CancellationToken cancellationToken)
        {
            string action = complete ? "完成" : "删除";
            string attempted = $"{action}换层指令 #{instruction.Id}";
            async Task Reject(string why) =>
                await bus.Notify(property, ErrorEnum.内核人工命令未执行, $"{attempted}：{why}", cancellationToken: cancellationToken);

            if (!wholeGroup && !(complete && instruction.Type == InstructionType.ElevatorCarExit))
            {
                await Reject("换层指令只能整组完成 / 删除（或对“车出提升机”点完成指令），用来结束换层");
                return;
            }
            if (!LiftChangeRows.TryParse(instruction, out var rmsId, out var liftId))
            {
                await Reject("这组换层指令缺少车号或提升机编号");
                return;
            }
            var (done, message) = await kernel.EndLiftChange(rmsId, liftId);
            if (!done)
            {
                await Reject(message);
                return;
            }
            var group = await instructions.GetInstructions((nameof(Instruction.Task), instruction.Task));
            await instructions.DeleteInstruction([.. group.Select(i => i.Id)]);
            logger.LogInformation(DomainParameter.LogEventId, "人工{Action}换层指令组 {Group}（车 {Rms}，提升机 {Device}）：{Message}；已删除整组。",
                action, instruction.Task, rmsId, instruction.OriginalDevice, message);
        }
    }
}
