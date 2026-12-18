using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// shk：穿梭车送货完成后的独立避让。
    /// 车送货完成、且这台车后面没有别的指令时，生成一条不属于任何任务的"运动"指令（TASK_GROUP = 0），
    /// 开到车参数 "park" 配的避让位（输送机号）。不挡主任务：有新任务指令要发时，还没发出的避让指令由穿梭车驱动作废。
    /// 没配 "park" 的车不避让。避让指令完成后按原框架（TASK_GROUP ≤ 0）直接删除。
    /// 排在指令状态处理（20）之后执行，此时送货指令已标记完成、后续指令已置为就绪。
    /// </summary>
    [EventHandlerIndex(25)]
    public sealed class AutoReceiveSuccessEventHandler_RgvPark(
        ILogger<AutoReceiveSuccessEventHandler_RgvPark> logger,
        IInstructionRepository instructionRepository    // 指令仓库
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Device.Type != DeviceType.Rgv
                || @event.State != DeviceState.Finished
                || @event.State == @event.Device.State
                || !(@event.Instruction > 0))
            {
                return;
            }
            var park = @event.Device.Parameter?.Value<string>("park");
            if (string.IsNullOrWhiteSpace(park))
            {
                return;
            }
            park = park.Trim();
            if (!uint.TryParse(park, out _))
            {
                // 协议目标是 4 字节设备号，非数字下发时会出错，这里直接不避让并提示改配置
                logger.LogWarning(DomainParameter.LogEventId, "穿梭车避让：设备【{Device}】参数 park【{Park}】不是设备号，不生成避让指令。", @event.Device.Id, park);
                return;
            }
            // 刚完成的是送货（避让指令自己完成时已被删掉，这里查不到）
            var finished = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
            if (finished == null || finished.Type != InstructionType.RgvSend || finished.OriginalDevice != @event.Device.Id)
            {
                return;
            }
            if (finished.DestinationDevice == park)
            {
                return;
            }
            // 这台车后面还有指令（未完成的任务指令、或已经有避让指令）就不避让
            var pending = (await instructionRepository.GetInstructions())
                .Where(i => i.OriginalDevice == @event.Device.Id && i.Id != finished.Id && i.State != InstructionState.Completed);
            if (pending.Any())
            {
                return;
            }
            var instruction = new Instruction
            {
                Task = 0,
                Barcode = string.Empty,
                Priority = -1,
                Index = 0,
                Type = InstructionType.RgvMove,
                Original = @event.Device.Id,
                OriginalDevice = @event.Device.Id,
                OriginalCoordinate = string.Empty,
                Destination = park,
                DestinationDevice = park,
                DestinationCoordinate = string.Empty,
                Parameters = RgvAbstractDriver.PARK_MARK,
                Route = 0,
                State = InstructionState.Ready,
                Timestamp = DateTime.Now
            };
            instruction.Id = await instructionRepository.CreateInstruction(instruction);
            logger.LogInformation(DomainParameter.LogEventId,
                "穿梭车避让：设备【{Device}】送货到【{Target}】完成且无后续指令，生成避让指令 #{Id} 运动到【{Park}】。",
                @event.Device.Id,
                finished.DestinationDevice,
                instruction.Id,
                park);
        }
    }
}
