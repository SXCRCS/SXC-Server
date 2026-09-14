using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理关联提升机
    /// 层间线逻辑有货的清除
    /// </summary>
    [EventHandlerIndex(11)]
    public sealed class AutoReceiveSuccessEventHandler_ClearLogic(
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository ,   // 指令仓库
        ICellCommonRepository cellCommonRepository,
        ILogger<AutoReceiveSuccessEventHandler_ClearLogic> logger
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// Update  KUn 3.0 
        /// 清除出库层间线的逻辑有货
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.State == DeviceState.Running && @event.Device.Id.ToString() !=null)//&& @event.Instruction.HasValue 
            {
                if (@event.Instruction.Value != 0) 
                {
                    var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
                    //var instruction = await instructionRepository.GetInstructionByDeviceID(@event.Device.Id.ToString());
                    if (instruction?.Task > 0 && instruction.Type == InstructionType.ConveyorSend && instruction.OriginalDevice != @event.Device.Id.ToString())//&& @event.Loaded ==0
                    {
                        //var logicStock = await cellCommonRepository.SelectCellByCellWMS(@event.Device.Id.ToString());
                        var logicStock = await cellCommonRepository.SelectCellByCellWMS(instruction.OriginalDevice.ToString());
                        //if (logicStock !=null && logicStock.cell_code !=null)
                        if (!string.IsNullOrEmpty(logicStock?.cell_code))
                        {
                            logger.LogInformation(1, "清除逻辑有货，使用下一节设备的运行，对应条码：" + instruction.Barcode + "****对应设备：" + instruction.OriginalDevice.ToString());
                            await cellCommonRepository.UpdateCellIsDelete(logicStock.cell_code, false);
                        }
                    }
                }
                else
                {
                    logger.LogInformation(1, "清除逻辑有货，使用下一节设备的运行，对应设备号：" + @event.Device.Id.ToString() + "***电气提升机不上报任务号");
                }
                        
                  
            }
        }
    }
}
