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
    [EventHandlerIndex(20)]
    public sealed class AutoReceiveSuccessEventHandler_Instruction(
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,   // 指令仓库
        IInterfaceService interfaceService,              // 接口域共享服务
        ILogger<AutoReceiveSuccessEventHandler_Instruction> logger,
        CommonOption com
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// 1.收到运行状态给设备解锁用的  （任务发送的时候给设备加锁）
        /// 2.Update KUn 3.0 100%
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Instruction > 0 && @event.State != @event.Device.State)
            {
                var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
                // shk：换层指令组的行（提升机任务号 1~1000）只归提升机服务 / 内核管，旧接收路径不碰（2026-12-18 换层重构）
                if (instruction != null && !Lifts.LiftChangeRows.Is(instruction))
                {
                    switch (@event.State)
                    {
                        case DeviceState.Running:
                            //Bug  LJ3电气大神改不好，完成的任务号还能报运行 Update KUn 5.0
                            if (instruction.State != InstructionState.Completed)
                            {
                                //用了startTime 
                                //开始运行时候 更新START_TIME  设备号锁
                                //有可能是设备报警 之后又切到运行了  这时候需要清空报警
                                await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                                if (instruction.Feedback.HasValue)
                                {
                                    await instructionRepository.UpdateState(instruction.Id, InstructionState.Running);
                                }
                                else
                                {
                                    //更新运行 状态 和 2 个时间
                                    await instructionRepository.RunInstruction(instruction.Id);
                                    //第一条 给管理更新运行  Update KUn 3.0  接口1
                                    if (instruction.Task > 0 && instruction.Index == 0)
                                    {
                                        // 反馈任务状态
                                        await interfaceService.SyncOutput("WMS", "Execute", instruction.Task.ToString(), null, null);
                                    }
                                }
                            }
                            break;
                        case DeviceState.Finished:
                            // 有任务
                            if (instruction.Task > 0)
                            {
                                await instructionRepository.UpdateState(instruction.Id, InstructionState.Completed);
                                var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task));
                                if (group.Any(i => i.Index > instruction.Index))
                                {
                                    // 后续指令就绪
                                    var next = group.First(i => i.Index == instruction.Index + 1);
                                    if (next is not { })
                                    {
                                        break;
                                    }
                                    
                                    await instructionRepository.UpdateState(next.Id, InstructionState.Ready);
                                    //Update KUn 3.0  判断下一个任务起点是不是层间线
                                    if ( Regex.IsMatch(next.Original, @"^\d+$") && next.Type == InstructionType.LanewayVirtual)
                                    {
                                        var currentCell = com.GetCellFromZXY(next.OriginalCoordinate);
                                        //var currentCell = com.GetCellFromCellWms(next.OriginalCoordinate);
                                        if (currentCell is { })
                                        {
                                            //对应type =5 看下协议要哪些数据 写个插入IO_ControlApply
                                            //调用接口插入申请
                                            //安迈需要的信息WMS下发的任务号 taskId msgTime
                                            //取出管理任务的manageID  接口查 用TASK_GROUP
                                            var IOControlMessage = await interfaceService.SyncOutput("WMS", "Get", null, null, next.Task) as JObject;
                                            //var IOControlMessage = await interfaceService.SyncOutput("WMS", "Get", null, null, instruction.Task) as JObject;
                                            //取值为空 设置为3  管理把这任务删了这种
                                            var amMaiID = IOControlMessage?.Value<string>("WmsId");
                                            JObject jObj = new JObject
                                            {
                                                ["Type"] = 5,
                                                ["Warehouse"] = 1,
                                                ["Device"] = currentCell.cell_code_wms,
                                                ["barcode"] = next.Barcode,
                                                ["weight"] = amMaiID,
                                                ["size"] = next.Destination
                                            };
                                            logger.LogInformation(2,$"申请选点申请插入申请内容****{jObj.ToString()}****大任务号Task****{instruction.Task}****条码****{instruction.Barcode}");
                                            //string json = $"{{\"Type\":{5},\"Warehouse\":\"{1}\",\"Device\":\"{next.Original}\",\"Barcode\":\"{next.Barcode}\",\"Parameter\":\"{amMaiID}\",\"size\":\"{currentCell.cell_code}\"}}";
                                            var trigger =  new Trigger
                                            {
                                                Id = 5,
                                                Warehouse = 1,
                                                Device = currentCell.cell_code_wms,
                                                Parameter = jObj,
                                                Timestamp = DateTime.Now
                                            };
                                            await interfaceService.SyncOutput(
                                                scope: "WMS",
                                                function: "Apply",
                                                unique: null,
                                                message: JsonHelper.Serialize(trigger),
                                                data: trigger);



                                        }
                                    }
                                }
                            }
                            // 无任务
                            else
                            {
                                await instructionRepository.DeleteInstruction(instruction.Id);
                            }
                            await deviceRepository.UnlockDevice(instruction.OriginalDevice, instruction.Id);
                            logger.LogInformation( 1,"任务完成:AutoReceiveSuccessEventHandler_Instruction kk任务完成，任务号：{InstructionId}****条码:{Barcode}",instruction.Id.ToString(), instruction.Barcode);
                            logger.LogInformation( 2, "任务完成:AutoReceiveSuccessEventHandler_Instruction kk任务完成，任务号：{InstructionId}****条码:{Barcode}", instruction.Id.ToString(), instruction.Barcode);
                            break;
                        case DeviceState.Error:
                        case DeviceState.Offline:
                            //Update KUn 4.0 新增时序问题   电气会在上报完成的时候  上报当前任务异常  有可能咱们已经更新任务完成 并且写应答了，这个任务状态就不对了
                            if (instruction.State != InstructionState.Completed)
                            {
                                // 标记指令错误
                                //$"{{\"device\":\"{@event.Device.Id}\",\"error\":{(@event.Error > 0 ? @event.Error : -1)}}}"
                                //{"device":"设备ID","error":123}   用JSon 串格式输出
                                await instructionRepository.UpdateState(instruction.Id, InstructionState.Error, $"{{\"device\":\"{@event.Device.Id}\",\"error\":{(@event.Error > 0 ? @event.Error : -1)}}}");
                               
                            }
                            break;
                    }
                }
            }
        }
    }
}
