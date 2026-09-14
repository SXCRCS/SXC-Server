using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static Kean.Domain.Device.Commands.AutoGenerateCommand;
using static Kean.Domain.Device.Commands.AutoGenerateFourCommand;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 将大任务按照DJ算法拆分  部分 自动生成任务
    /// </summary>
    public sealed class AutoGenerateFourCommandHandler(
        ILogger<AutoGenerateFourCommandHandler> logger,     // 日志
        IServiceProvider serviceProvider,               // 服务供应商
        ICommandBus commandBus,                         // 命令总线
        INotification notification,                     // 总线通知
        IWarehouseRepository warehouseRepository,       // 库房仓库
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,   // 指令仓库
        IWcsDevieRepository wcsDevieRepository



    ) : CommandHandler<AutoGenerateFourCommand>
    {
        private readonly RouteContext<RouteStrategy_Dijkstra> _routeContext = new(serviceProvider); // 路径策略

        /// <summary>
        /// 处理程序  
        /// 先取出WCS_Task的大任务
        /// 拆分时候 出库任务类型做判断  其他任务类型上来就拆分     
        /// 出库类型 和 移库 类型找出  最小任务号的任务  按找最小任务同一通道的拆分
        /// 拆分任务方法 完成 测试完成Kevin
        /// </summary>
        public override async Task Handle(AutoGenerateFourCommand command, CancellationToken cancellationToken)
        {
            //// 初始化
            //if (Private("Queue") is not Queue<JObject> queue)
            //{
            //    //设计思路WMS 是优先同通道先都出来  所以WCS 就直接按找当前层任务号排序就行， WMS下任务时候会按车数多的层先下任务号小

            //    //出库 和 移库 拆分数量 限制一次 6 个 安当前层   增加个优先级概念   预留思想优先级高的先拆分


            //    //1.取出WCS_Task 表中没拆分的任务按照任务号排序  把优先级加进去 ，优先级是WMS 按订单来的
            //    //拆分状态是0的取出所有的  按照任务优先级降序  和 任务号升序
            //   // var AllWCSTask = await wCSTaskRepository.GetWCSTaskJO();

            //    //因为管理是10个10个下的  所以按顺序拆分就行
            //    var tasks = AllWCSTask .Where(t => t.Value<int>("split_ok") == 0).OrderByDescending(t => t.Value<int>("task_level")).ThenBy(t => t.Value<int>("tasks_no"));
            //    if (tasks.Any())
            //    {
            //        Private("Queue", queue = new(tasks));
            //        var next = typeof(AutoGenerateCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
            //        typeof(AutoGenerateCommand).GetProperty(nameof(command.Parameter)).SetValue(next, queue.First());
            //        Output(nameof(command.Next), next);
            //    }
            //}
            //// 迭代
            //else
            //{
            //    var timestamp = DateTime.Now;
            //    var task = queue.Dequeue();
            //    if (queue.Count > 0)
            //    {
            //        var next = typeof(AutoGenerateCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
            //        typeof(AutoGenerateCommand).GetProperty(nameof(command.Parameter)).SetValue(next, queue.First());
            //        Output(nameof(command.Next), next);
            //    }


            //    //开始取出任务进行拆分动作   拆分用DiJKstra   取出起点终点   准备好 路径表

            //    //取出任务号 
            //    var id = task.Value<int>("tasks_no");
            //    //取出条码
            //    var barcode = task.Value<string>("pallet_barcode");
            //    //任务类型
            //    var taskType = task.Value<int>("task_kind");
            //    //大任务起点
            //    var original = await warehouseRepository.GetDeviceCode(task.Value<string>("Original"));
            //    //大任务终点
            //    var destination = await warehouseRepository.GetDeviceCode(task.Value<string>("Destination"));

            //    //关联任务ID
            //    var relControlID = task.Value<int>("relative_task_no");

            //    //起始货位组
            //    var startgroup = task.Value<string>("start_group");



            //    var priority = task.Value<int?>("Priority") ?? 0;



            //    //作为参数赋值
            //    CreateMessage data = new CreateMessage()
            //    {
            //        TaskNo= id,
            //        PalletBarcode= barcode,
            //        TaskKind= taskType,
            //        Original= original,
            //        Destination= destination,
            //        relControlID = relControlID,
            //        startGroup = startgroup,
            //        priority = priority
            //    };





            //    // 生成路径
            //    var routes = original.Value == destination.Value ?
            //        [new() { Start = original.Value, End = destination.Value }] :
            //        await _routeContext.FindRoutes(original.Value, destination.Value);
            //    if (!routes.Any())
            //    {
            //        await commandBus.Notify("Task", ErrorEnum.没有可用路径, id,
            //            cancellationToken: cancellationToken);
            //        return;
            //    }



            //    // 拆分指令
            //    var instructions = new List<Instruction>();
            //    foreach (var item in routes)
            //    {
            //      //var t=  item.Start;
            //      //var t2=  item.End;
                  
            //        var device = await wcsDevieRepository.GetDevice(item.Start);
            //        //如果是入库 四向车的 驱动需要取后面的
            //        if (taskType == 1 && item.End.Length == 4)
            //        {
            //            device = await wcsDevieRepository.GetDevice(item.End);
            //        }
            //        var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                   

            //        var curdestination = await warehouseRepository.GetDeviceCode(item.End);

            //        var curoriginal = await warehouseRepository.GetDeviceCode(item.Start);

            //        //出库 和移库特殊
            //        if (item.Start.ToString().Length==4 && (taskType ==2 || taskType == 3))
            //        {
            //            curoriginal = original;
            //        }

            //        //var x = (await driver.GenerateInstructions(new(curoriginal.Key, device), new(curdestination.Key, await wcsDevieRepository.GetDevice(item.End)), data))
            //        //      .Select(i =>
            //        //      {
            //        //          i.Route = item.Id;
            //        //          return i;
            //        //      });
            //        instructions.AddRange((await driver.GenerateInstructions(new(curoriginal.Key, device), new(curdestination.Key, await wcsDevieRepository.GetDevice(item.End)), data))
            //            .Select(i =>
            //            {
            //                i.Route = item.Id;
            //                return i;
            //            }));
            //        if (item.Id > 0)
            //        {
            //            //加权
            //            await deviceRepository.LoadRoute(item.Id, 1);
            //        }
            //    }
            //    if (instructions.Count == 0)
            //    {
            //        await commandBus.Notify("Task", ErrorEnum.未生成任何指令, id,
            //            cancellationToken: cancellationToken);
            //        return;
            //    }
            //    // 持久指令
            //    //
            //    for (var i = 0; i < instructions.Count; i++)
            //    {
            //        instructions[i].Task = id;
            //        instructions[i].Barcode = barcode;
            //        instructions[i].Priority = priority;
            //        instructions[i].Index = i;
            //        instructions[i].Original = original.Key;
            //        instructions[i].Destination = destination.Key;
            //        instructions[i].State = i == 0 ? InstructionState.Ready : InstructionState.Created;
            //        instructions[i].Timestamp = timestamp;
            //        //自增主键
            //        instructions[i].Id = await instructionRepository.CreateInstruction(instructions[i]);
            //    }
            //    //更新大任务表拆分状态字段
            //    await  wCSTaskRepository.updatesplit_ok(id,1);
            //    // 任务状态
            //    //await taskService.Execute(id);
            //    // 触发事件
            //    //await commandBus.Trigger(new AutoGenerateSuccessEvent
            //    //{
            //    //    Task = id,
            //    //    Barcode = barcode,
            //    //    Original = original,
            //    //    Destination = destination,
            //    //    Instructions = instructions,
            //    //    Timestamp = timestamp
            //    //}, cancellationToken);
            //    // 日志
            //    if (notification.Count == 0)
            //    {
            //        foreach (var item in instructions)
            //        {
            //            logger.LogInformation(DomainParameter.LogEventId,
            //                "生成指令 #{Id}：序号【{Index}】，设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Coordinate0}】，终点坐标【{Coordinate1}】，任务信息【{Barcode} 从 {Original} 到 {Destination}】。",
            //                item.Id,
            //                item.Index + 1,
            //                item.OriginalDevice,
            //                (int)item.Type % 10,
            //                item.DestinationDevice,
            //                item.OriginalCoordinate,
            //                item.DestinationCoordinate,
            //                barcode,
            //                original.Key,
            //                destination.Key);
            //        }
            //    }
            //}
        }
    }
}
