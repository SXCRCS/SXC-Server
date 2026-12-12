using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// Kevin 获取T_DEVICE_TASK 表中四向车的任务插入到 rms_tasks
    /// </summary>
    public sealed class AutoGetManageTaskCommandHandler(
        ILogger<AutoGetManageTaskCommandHandler> logger,     // 日志
         IInstructionRepository instructionRepository,   // 指令仓库
         IInterfaceService interfaceService,
         IRMSTaskRepository rMSTaskRepository
    ) : CommandHandler<AutoGetManageTaskCommand>
    {

        /// <summary>
        /// 处理程序   
        /// 获取T_BASE_TASK表中的任务 
        /// 状态是sent的 四向车任务 
        /// 插入成功后  更新T_DEVICE_TASK  状态变成running
        /// </summary>

        public override async Task Handle(AutoGetManageTaskCommand command, CancellationToken cancellationToken)
        {
            await SimulationIntake.Gate.WaitAsync(cancellationToken);
            try { await HandleCore(command, cancellationToken); }
            finally { SimulationIntake.Gate.Release(); }
        }

        private async Task HandleCore(AutoGetManageTaskCommand command, CancellationToken cancellationToken)
        {

            if (Private("Queue") is not Queue<JObject> queue)
            {
                // 获取指令信息
                var instructionFourWay = await instructionRepository.GetFourVehicleInstruction();
                var tasks = instructionFourWay.Where(t => t.Value<string>("TASK_STATUS") == nameof(InstructionState.Sent)).OrderBy(t => t.Value<int>("TASK_ID"));
                //t.Value<int?>("Previous") == null
                if (tasks.Any())
                {
                    // 1. 创建任务队列并通过反射设置到私有字段
                    //转换成 先进先出的任务序列
                    Private("Queue", queue = new(tasks));
                    // 2. 克隆当前命令实例（浅拷贝）Kean.Domain.Device.Commands.AutoGetManageTaskCommand
                    //生成一个新实例 避免修改原实例的状态
                    var next = typeof(AutoGetManageTaskCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    // 3. 将队列的首个任务设置为新命令的参数
                    //利用反射获取新命令的Parameter 属性 把队列的首个任务赋值给属性 queue.First()
                    typeof(AutoGetManageTaskCommand).GetProperty(nameof(command.Parameter)).SetValue(next, queue.First());
                    // 4. 输出新命令实例，触发后续处理
                    Output(nameof(command.Next), next);
                }

            }
            else
            {
                var timestamp = DateTime.Now;
                // 移除并返回队列头部的元素。
                var task = queue.Dequeue();
                if (queue.Count > 0)
                {
                    var next = typeof(AutoGetManageTaskCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoGetManageTaskCommand).GetProperty(nameof(command.Parameter)).SetValue(next, queue.First());
                    Output(nameof(command.Next), next);
                }

                //把当前取出的任务按照条件插入到 WCSTask 的任务表中
                #region   基本的获取方法   获取当前新任务 插入到rms_tasks  方便现场调试的


                /// Task_no      TASK_NUMBER  int
                /// Relative_task_no    -1
                /// start_device 起点设备   TASK_START_DEVICE  string
                /// start_cell 起点货位号   TASK_START   string
                /// end_device 终点设备     TASK_END_DEVICE  string
                /// end_cell 终点货位号     TASK_END   string
                /// Current_Cell  -
                /// Rms_Id      TASK_PARAMS  需要判断 有没有值  有值转换
                /// Rms_no      TASK_PARAMS  需要判断 有没有值  有值转换
                /// pallet_barcode    TASK_BARCODE  string 
                /// status     0
                /// origin_pallet_barcode  ""
                /// deal_flag  ""  
                /// task_level    TASK_LEVEL   int
                /// remark    ""
                /// task_kind    需要从IO_Control 中 通过接口取
                /// br_back    0 
                /// start_time ""
                /// end_time   ""
                /// create_time   当前时间
                /// update_time   "" 
                /// Start_Z   TASK_START 截取前2位 层-排-列
                /// End_Z     TASK_END 截取前2位  
                /// Error_SplitStatus   0
                /// 


                //小任务号
                var Task_no = task.Value<int>("TASK_NUMBER");
               
                var start_device =Convert.ToInt32( task.Value<string>("TASK_START_DEVICE"));
                var start_cell = task.Value<string>("TASK_START_COORD");
                var start_celltemp = start_cell;
                var end_device =  Convert.ToInt32(task.Value<string>("TASK_END_DEVICE"));
                var end_cell = task.Value<string>("TASK_END_COORD");
                var Current_Cell = "-";
                var Rms_Id = 0;
                var Rms_no = 0;
                var tempVehicleNo = task.Value<string>("TASK_PARAMS");
                // TASK_PARAMS 只有是纯数字时才当指定车号；"2层出库任务"这类任务说明文字不是车号，按未指定车处理
                if (!string.IsNullOrEmpty(tempVehicleNo) && tempVehicleNo != "-" && tempVehicleNo.Length > 2
                    && int.TryParse(tempVehicleNo.Trim(), out var specifiedVehicle))
                {
                    Rms_Id = specifiedVehicle;
                    Rms_no = specifiedVehicle;
                }

                var pallet_barcode = task.Value<string>("TASK_BARCODE");
             
                var status = 0;
              
                //换层任务指定车  直接去起点   起点和终点都填终点 任务状态是直接去起点
                if (Rms_Id != 0)
                {
                    status = 1;
                    start_device = end_device;
                    start_cell = end_cell;
                }


                var task_level = task.Value<int>("TASK_LEVEL");

                //WMS的大任务号
                var controlID = task.Value<int>("TASK_GROUP");

                var Relative_task_no = controlID;

                //通过接口取出IO_CONTROL表信息
                var IOControlMessage = await interfaceService.SyncOutput("WMS", "Get", null, null, controlID) as JObject;
                //取值为空 设置为3  管理把这任务删了这种
                var task_kind = IOControlMessage?.Value<int>("Type") ?? 100;





                //换层任务  选完车的
                if (Rms_Id != 0 && task_kind >= 5 )
                {
                    status = 1;

                    //ChangeLayerTask  ChangeLayerTask


                }


                var br_back = 0;

                var create_time = DateTime.Now;
              
                var Start_Z = Convert.ToInt32(start_cell.Substring(0, 2));
                var End_Z = Convert.ToInt32(end_cell.Substring(0, 2));
                var Error_SplitStatus = 0;

                var taskId = task.Value<int>("TASK_ID");
                var taskOrder = task.Value<int>("TASK_ORDER");

                #endregion


                #region 运行版本的 加了判断是不是空  正式
                // 基础任务信息
                //var task_no = task.TryGetValue("TASK_NUMBER", out var taskNoValue) && taskNoValue != null
                //    ? Convert.ToInt32(taskNoValue)
                //    : 0;

                //var relative_task_no = -1; // 默认值已设为-1，无需额外处理

                //// 起始和结束位置信息
                //var start_device = task.TryGetValue("TASK_START_DEVICE", out var startDeviceValue) && startDeviceValue != null
                //    ? Convert.ToInt32(startDeviceValue)
                //    : 0;

                //var start_cell = task.TryGetValue("TASK_START", out var startCellValue)
                //    ? startCellValue?.ToString() ?? "-"
                //    : "-";

                //var end_device = task.TryGetValue("TASK_END_DEVICE", out var endDeviceValue) && endDeviceValue != null
                //    ? Convert.ToInt32(endDeviceValue)
                //    : 0;

                //var end_cell = task.TryGetValue("TASK_END", out var endCellValue)
                //    ? endCellValue?.ToString() ?? "-"
                //    : "-";

                //var current_cell = "-"; // 默认值已设为"-"，无需额外处理

                //// RMS信息
                //var rms_id = 0;
                //var rms_no = 0;
                //var tempVehicleNo = task.TryGetValue("TASK_PARAMS", out var vehicleNoValue)
                //    ? vehicleNoValue?.ToString()
                //    : null;

                //if (!string.IsNullOrEmpty(tempVehicleNo) && int.TryParse(tempVehicleNo, out var parsedRmsId))
                //{
                //    rms_id = parsedRmsId;
                //    rms_no = parsedRmsId;
                //}

                //// 托盘信息
                //var pallet_barcode = task.TryGetValue("pallet_barcode", out var barcodeValue)
                //    ? barcodeValue?.ToString() ?? string.Empty
                //    : string.Empty;

                //// 任务状态和级别
                //var status = 0; // 默认值已设为0，无需额外处理

                //var task_level = task.TryGetValue("TASK_LEVEL", out var taskLevelValue) && taskLevelValue != null
                //    ? Convert.ToInt32(taskLevelValue)
                //    : 0;

                //// WMS控制ID
                //var controlID = task.TryGetValue("TASK_GROUP", out var controlIdValue) && controlIdValue != null
                //    ? Convert.ToInt32(controlIdValue)
                //    : 0;

                //// 通过接口获取IO控制信息
                //JObject ioControlMessage = null;
                //if (controlID > 0)
                //{
                //    try
                //    {
                //        var result = await interfaceService.SyncOutput("WMS", "Get", null, null, controlID);
                //        ioControlMessage = result as JObject;
                //    }
                //    catch (Exception ex)
                //    {
                //        logger?.LogError(ex, "获取IO控制信息失败，ControlID: {ControlID}", controlID);
                //        // 考虑设置默认值或采取其他恢复措施
                //    }
                //}

                //// 任务类型和其他信息
                //var task_kind = ioControlMessage?.Value<int>("Type") ?? 0;
                //var br_back = 0; // 默认值已设为0，无需额外处理
                //var create_time = DateTime.Now; // 当前时间，无需额外处理

                //// 位置Z坐标提取（增加字符串长度检查）
                //var start_z = !string.IsNullOrEmpty(start_cell) && start_cell.Length >= 2 && int.TryParse(start_cell.Substring(0, 2), out var parsedStartZ)
                //    ? parsedStartZ
                //    : 0;

                //var end_z = !string.IsNullOrEmpty(end_cell) && end_cell.Length >= 2 && int.TryParse(end_cell.Substring(0, 2), out var parsedEndZ)
                //    ? parsedEndZ
                //    : 0;

                //var error_split_status = 0; // 默认值已设为0，无需额外处理


                #endregion



                #region  牧原二期换层终点变更  换层车到达位置 固定程序写死 
                //add for KUn 3.0 
                if ((task_kind == 5|| task_kind == 100) && end_cell?.Length > 3 && end_cell.Substring(3) == "04-18")
                {
                    string suffix = "06-18";
                    if (start_celltemp?.Length > 3)
                    {
                        //"01-06" => "03-04",
                        string pos = start_celltemp.Substring(3);
                        suffix = pos switch
                        {
                            
                            "02-04" => "06-01",
                            "02-27" => "06-30",
                            "30-15" => "27-16",
                            "30-04" => "27-01",
                            _ => "06-18"
                        };
                    }

                    end_cell = $"{end_cell.Substring(0, 3)}{suffix}";
                    start_cell = end_cell;
                }
                //if (task_kind == 5 && end_cell?.Length > 3 && end_cell.Substring(3) == "04-18")
                //{
                //    end_cell = $"{end_cell.Substring(0, 3)}{(start_celltemp?.Length > 3 && start_celltemp.Substring(3) == "01-06" ? "03-04" : "03-19")}";
                //    start_cell = end_cell;
                //}
                #endregion


                #region  执行Insert数据库的操作 WCS_Task 表


                //转换时间  
                string customFormat = create_time.ToString("yyyy-MM-dd HH:mm:ss"); // 24小时制
                                                                                  // 输出：2025-07-22 00:00:00

                string amPmFormat = create_time.ToString("yyyy/MM/dd hh:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                DateTimeOffset dateTimeOffset = DateTimeOffset.Parse(amPmFormat);
                DateTime dateTime = dateTimeOffset.DateTime;

                //换层 避让 充电任务  起点要跟终点一样
                if (task_kind>=5)
                {
                    start_device = end_device;
                }
                //要Insert的内容
                var rmsTask = new RMSTasks
                {
                    Task_no = Task_no,
                    Relative_task_no=Relative_task_no,
                    Start_Device=start_device,
                    Start_cell = start_cell,
                    End_Device = end_device,
                    End_Cell =  end_cell ,
                    Current_Cell= Current_Cell ,
                    Rms_Id= Rms_Id,
                    Rms_no =  Rms_no,
                    pallet_barcode =  pallet_barcode,
                    status = status,
                    task_level = task_level,
                    task_kind =task_kind,
                    br_back = br_back,
                    create_time = dateTime,
                    Start_Z = Start_Z,
                    End_Z = End_Z,
                    Error_SplitStatus = Error_SplitStatus
                };


                //向数据库中插入数据
                var re = await ObtainDoubleForkTask(rmsTask);
                //获取成功变成running 
                if (re)
                {
                    await instructionRepository.UpdateState(taskId, InstructionState.Running);
                    logger.LogInformation(1,"AutoGetManageTaskCommand" + "获取任务,任务号:" + Task_no.ToString() + "**** 条码：" + pallet_barcode.ToString() + "**** 下发时间:" + dateTime.ToString());
                    //  同时 给下个任务变ready
                    //var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), controlID));
                    //if (group.Any(i => i.Index > taskOrder))
                    //{
                    //    // 后续指令就绪
                    //    var next = group.First(i => i.Index == taskOrder + 1);
                    //    await instructionRepository.UpdateState(next.Id, InstructionState.Ready);
                    //}


                }
                #endregion

                //获取任务记录日志
               // logger.LogInformation("AutoGetManageTaskCommand" + "获取任务,任务号:" + TaskNo.ToString() + "**** 条码：" + barcode.ToString() + "**** WMS下发时间:" + dateTime.ToString());

            }
        }

        
        public async Task<bool> ObtainDoubleForkTask(RMSTasks rMSTasks)
        {

            var result = await rMSTaskRepository.RMSInsertDeviceTask(rMSTasks);
            logger.LogInformation(1,"AutoGetManageTaskCommand" + "获取任务,任务号:" + rMSTasks.Task_no.ToString() + "**** 条码：" + rMSTasks.pallet_barcode.ToString() + "**** RmsTask创建时间:" +DateTime.Now.ToString());
            return result;

        }



    }
}
