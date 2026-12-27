using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 完成指令组命令处理程序
    /// Update KUn 3.0
    /// T_DEVICE_TASK 任务完成
    /// </summary>
    public sealed class AutoCompleteCommandHandler(
        IInstructionRepository instructionRepository,   // 指令仓库
        IInterfaceService interfaceService,              // 接口域共享服务
        ILogger<AutoCompleteCommandHandler> logger
      
    ) : CommandHandler<AutoCompleteCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoCompleteCommand command, CancellationToken cancellationToken)
        {
            // 初始化    让四向车任务的前一段任务完成先不清除  人能看到从哪来的
            //实例化后就不一样了
            if (Private("Queue") is not Queue<IGrouping<int, Models.Instruction>> queue)
            {

                var Kun = await instructionRepository.GetInstructions();

                // shk：换层指令组（2026-12-18 换层重构）由内核收尾后自己删，不在这里报 WMS 完成
                var instructions = Kun.Where(i => !Lifts.LiftChangeRows.Is(i) && (i.Task > 0 || i.State == InstructionState.Completed))
                    .GroupBy(i => i.Task)
                    .Where(i => i.All(i => i.State == InstructionState.Completed));

                //修改
                // 保留原始分组类型，同时获取组内已完成的指令
                // var instructions = Kun.Where(i => (i.Task > 0 || i.State == InstructionState.Completed)&& i.State == InstructionState.Completed).GroupBy(i => i.Task).Where(g => g.Any());
                if (instructions.Any())
                {
                    Private("Queue", queue = new(instructions));
                    var next = typeof(AutoCompleteCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoCompleteCommand).GetProperty(nameof(command.Parameter)).SetValue(next, new JObject { ["Task"] = queue.First().Key, ["Instructions"] = JArray.FromObject(queue.First()) });
                    Output(nameof(command.Next), next);
                }

            }
            // 迭代
            else
            {
                //出队
                var instructions = queue.Dequeue();
                //还得判断下四向车任务还有没有
               // var Kun = await instructionRepository.GetInstructions();
                if (queue.Count > 0)
                {
                    var next = typeof(AutoCompleteCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoCompleteCommand).GetProperty(nameof(command.Parameter)).SetValue(next, new JObject { ["Task"] = queue.First().Key, ["Instructions"] = JArray.FromObject(queue.First()) });
                    Output(nameof(command.Next), next);
                }


                // 先删指令再改控制单：和人工完成、取消的先后一致，免得互相等锁
                await instructionRepository.DeleteInstruction([.. instructions.Select(i => i.Id)]);

                if (instructions.Key > 0)
                {
                    //接口2部分  安迈任务完成接口
                    await interfaceService.SyncOutput("WMS", "Complete", instructions.Key.ToString(), null, null);

                    logger.LogInformation(2,$"新松任务完成*****{instructions.Key.ToString()}");


                }
            }

        }
    }
}
