using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理故障历史
    /// </summary>
    [EventHandlerIndex(30)]
    public sealed class AutoReceiveSuccessEventHandler_Error(
        IDeviceRepository deviceRepository,          // 设备仓库
        IInstructionRepository instructionRepository // 指令仓库
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// 处理输送线设备故障
        /// Update KUn 3.0
        /// 元婴修士  100%
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Device.State == DeviceState.Error)
            {
                if (@event.State != DeviceState.Error || @event.Error != @event.Device.Error)
                {
                    if (@event.Device.Type != DeviceType.SafetyDoor)
                    {
                        // @event.Device 是故障期间的旧状态，上面的指令号就是报警时设备正在做的指令
                        var instruction = @event.Device.Instruction > 0
                            ? await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Device.Instruction))
                            : null;
                        await deviceRepository.ArchiveError(@event.Device.Id, @event.Device.Error, @event.Device.Timestamp, @event.Timestamp, instruction);
                    }
                   
                }
            }
        }
    }
}
