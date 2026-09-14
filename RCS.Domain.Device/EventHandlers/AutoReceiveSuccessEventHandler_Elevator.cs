using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理关联提升机
    /// </summary>
    [EventHandlerIndex(11)]
    public sealed class AutoReceiveSuccessEventHandler_Elevator(
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository    // 指令仓库
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// Update KUn 2.0 提升机完成时候 修改路径表的负载值
        /// 实现提升机不换层 当前的负载也是在时时根据提升机工作量在变化
        /// 所有得输送任务是完成状态的时候 当前提升机就减去负载
        /// 这个是在路径更新状态之后  更新完本身负载之后  任务状态还 没更新之前
        /// 元婴修士
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            bool sKUn = false;
            if (@event.State == DeviceState.Finished && @event.Instruction.HasValue&& sKUn)
            {
                //var elevatoradd = new List<string>();
                var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
                if (instruction?.Task > 0 && instruction.Route > 0)
                {
                    //例子 里面判断1个  和2个的
                    //{ DestinationDevice: "22103", DestinationDevice: "12024" } => "25101",
                    //{ DestinationDevice: "22104" } => "25101",

                    var elevator = instruction switch
                    {
                        { OriginalDevice: "12002" or "12005" or "12010" or "12013", DestinationDevice: "12024" } => "15001",
                        { OriginalDevice: "12002" or "12005" or "12010" or "12013", DestinationDevice: "12029" } => "15002",
                        { OriginalDevice: "12114" or "22101" or "32101" } => "15101",
                        { OriginalDevice: "12113" or "22101" or "32201" } => "15201",
                        _ => null
                    };




                    //1.先取出T_DEVICE_TASK 当前完成的一组大任务
                    //2.留下 这一组任务中的 不是当前任务号的 并且状态没完成的 并且路径是当前路径的  堆垛机这种  还有提升机这种 同一个路径拆2遍
                    //i.Route == instruction.Route && i.State != InstructionState.Completed  这2 条件肯定满足！！
                    //if (!(await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task)))
                    // .Any(i => i.Id != instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))

                    //提前释放负载   当前任务状态在当前方法后面执行的 顺序是 20
                    if (elevator != null)
                    {
                        if (!(await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task)))
                            .Any(i => i.Id == instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))
                        {
                            foreach (var item in await deviceRepository.GetRoutes(elevator))
                            {
                                await deviceRepository.LoadRoute(item.Id, -1);
                            }
                        }
                    }
                }

            }
        }
    }
}
