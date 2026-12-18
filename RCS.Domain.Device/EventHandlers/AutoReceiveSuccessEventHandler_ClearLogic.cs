using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 站台逻辑有货的置位与清除（逻辑有货存在 WCS_CELL：cell_code_wms = 设备号 的格子，is_delete = 1 表示有）
    /// shk 2026-12-16 改：
    ///   置位：穿梭车送货完成 → 放货站台标逻辑有货。
    ///   清除：收到"下一节"设备的运行就清除上一节——
    ///     某设备带着一条任务指令的指令号上报运行，而它不是这条指令的执行设备（货已经被下一节接走）→ 清执行设备；
    ///     穿梭车开始执行取货 → 清取货站台。
    ///   清除按设备号清掉该设备所有格子（原来只清查到的第一个格子）。
    /// </summary>
    [EventHandlerIndex(11)]
    public sealed class AutoReceiveSuccessEventHandler_ClearLogic(
        IInstructionRepository instructionRepository,   // 指令仓库
        ICellCommonRepository cellCommonRepository,
        ILogger<AutoReceiveSuccessEventHandler_ClearLogic> logger
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            // 运行：刚进入运行、或运行中换了指令号时处理一次（原来每次上报都执行一次 SQL）；完成：只在状态变化时处理一次
            var runningChanged = @event.State == DeviceState.Running
                && (@event.Device.State != DeviceState.Running || @event.Device.Instruction != @event.Instruction);
            if (!(runningChanged || (@event.State == DeviceState.Finished && @event.Device.State != DeviceState.Finished)))
            {
                return;
            }
            if (!(@event.Instruction > 0))
            {
                if (@event.State == DeviceState.Running && @event.Device.State != DeviceState.Running)
                {
                    logger.LogInformation(1, "清除逻辑有货：设备【{Device}】运行但没上报指令号（电气提升机不上报任务号），无法判断上一节。", @event.Device.Id);
                }
                return;
            }
            var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
            if (instruction == null || instruction.Task <= 0 || Lifts.LiftChangeRows.Is(instruction))   // shk：换层指令组的行旧接收路径不碰
            {
                return;
            }
            if (@event.State == DeviceState.Finished)
            {
                // 穿梭车放货成功 → 放货站台逻辑有货
                if (instruction.Type == InstructionType.RgvSend && instruction.OriginalDevice == @event.Device.Id
                    && await cellCommonRepository.UpdateCellClearLogic(instruction.DestinationDevice, true))
                {
                    logger.LogInformation(1, "标记逻辑有货：穿梭车【{Device}】送货到【{Target}】完成，条码【{Barcode}】。",
                        @event.Device.Id, instruction.DestinationDevice, instruction.Barcode);
                }
                return;
            }
            // 运行：找"货离开的那一节"
            string from = null;
            if (instruction.Type == InstructionType.RgvPickup)
            {
                from = instruction.DestinationDevice;
            }
            else if (instruction.OriginalDevice != @event.Device.Id)
            {
                from = instruction.OriginalDevice;
            }
            if (from != null && await cellCommonRepository.UpdateCellClearLogic(from, false))
            {
                logger.LogInformation(1, "清除逻辑有货：下一节【{Device}】运行，清除【{From}】，条码【{Barcode}】。",
                    @event.Device.Id, from, instruction.Barcode);
            }
        }
    }
}
