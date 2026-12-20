using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Asn1.Crmf;
using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，更新指令状态
    /// 老咕噜棒子  大大的黑
    /// </summary>
    public sealed class AutoReceiveSuccessEventHandler_InstructionRuning(
        IInstructionRepository instructionRepository,   // 指令仓库
        ILogger<AutoReceiveSuccessEventHandler_Instruction> logger
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// Update KUn 4.0 当前任务执行时候更新当前位置；设备报故障时也更新（没报过运行就故障的情况），已完成的指令不因故障改位置
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Instruction > 0 && @event.State is DeviceState.Running or DeviceState.Error)
            {
                var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
                // shk：换层指令组的行（提升机任务号 1~1000）只归提升机服务 / 内核管，旧接收路径不碰（2026-12-18 换层重构）
                if (instruction != null && !Lifts.LiftChangeRows.Is(instruction))
                {
                    switch (@event.State)
                    {
                        case DeviceState.Running:
                        case DeviceState.Error when instruction.State != InstructionState.Completed:
                            if (instruction.Task > 0 && instruction.currentLocation != @event.Device.Id)
                            {
                               await instructionRepository.UpdateCurrentLocation(@event.Instruction.Value, @event.Device.Id);
                               logger.LogInformation(1,$"输送机当前运行位置*****{@event.Device.Id}****taskNumber****{@event.Instruction.Value}");
                            }
                            break;
                    }
                }
            }
        }
    }
}
