using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Asn1.Crmf;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 生成指令命令处理程序
    /// 获取拆分IO_Control
    /// </summary>
    public sealed class AutoGenerateCommandHandler(
        ILogger<AutoGenerateCommandHandler> logger,     // 日志
        IServiceProvider serviceProvider,               // 服务供应商   
        ICommandBus commandBus,                         // 命令总线
        INotification notification,                     // 总线通知 scoped 作用域的  不同请求完全独立
        IWarehouseRepository warehouseRepository,       // 库房仓库
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository,   // 指令仓库
        IRMSTaskRepository rMSTaskRepository,            //四向车大任务
        IInterfaceService interfaceService ,             // 接口域共享服务
        IRmsChangeLayerRepository rmsChangeLayer,
        ICellCommonRepository cellCommonRepository
    ) : CommandHandler<AutoGenerateCommand>
    {
        private readonly RouteContext<RouteStrategy_Dijkstra> _routeContext = new(serviceProvider); // 路径策略

        /// <summary>
        /// 处理程序 开关升级的 先与运算 后异或运算
        /// 获取拆分任务
        /// T_DEVICE_TASK
        /// Update KUn 3.0  20260427 完成100%
        /// DDD + Clean Architecture（整洁架构）
        /// 4大核心层
        /// 1. Domain 领域层（核心，最内层）
        /// RCS.Domain.Seedwork（基础领域骨架）
        /// RCS.Domain.Shared（共享常量 / 值对象）
        /// RCS.Domain.Basic / App / Device / Identity / Message / Interface
        /// 业务核心规则、领域实体、值对象、领域事件
        /// 不依赖任何其他层，是整个系统的 “心脏”
        /// 2. Application 应用层（业务编排）
        /// RCS.Application.Command（命令处理，CQRS 写操作）
        /// RCS.Application.Query（查询处理，CQRS 读操作）
        /// RCS.Application.Utilities（应用层工具）
        /// 接收请求，编排领域层逻辑
        /// 不写具体业务规则，只做流程编排（比如你之前用的 MediatR 就放在这一层）
        /// 3. Infrastructure 基础设施层（技术实现）
        /// RCS.Infrastructure.Database（数据库实现）
        /// RCS.Infrastructure.Repository（仓储实现）
        /// RCS.Infrastructure.Network / Soap / SignalR / NoSql / Hangfire / Connection / Utilities / Interface
        /// 实现领域层 / 应用层定义的接口（比如 IRepository）
        /// 封装数据库、网络、缓存、消息队列、定时任务等第三方技术细节、
        /// 4. Presentation 表现层（入口）
        /// </summary>
        public override async Task Handle(AutoGenerateCommand command, CancellationToken cancellationToken)
        {
            // 初始化
            if (Private("Queue") is not Queue<JObject> queue)
            {

                //string s = "12213";
                //var logicStock = await cellCommonRepository.SelectCellByCellWMS(s);
                //if (logicStock.cell_code == "01-02-28")
                //{
                //    string kk = "";
                //}

                //initialize  WMS Task Interface
                var tasks = await interfaceService.SyncOutput("WMS", "Load", null, null, null) as IEnumerable<JObject>;
                if (tasks?.Any()==true)
                {
                    Private("Queue", queue = new(tasks));
                    var next = typeof(AutoGenerateCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoGenerateCommand).GetProperty(nameof(command.Parameter)).SetValue(next, queue.First());
                    Output(nameof(command.Next), next);
                }
            }
            // 迭代
            else
            {
                if (queue.Count == 0)
                {
                    return;
                }


                var timestamp = DateTime.Now;
                var task = queue.Dequeue();


                if (queue.Count > 0)
                {
                    var next = typeof(AutoGenerateCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoGenerateCommand).GetProperty(nameof(command.Parameter)).SetValue(next, queue.First());
                    Output(nameof(command.Next), next);
                }
              

                var id = task.Value<int>("Id");
                var barcode = task.Value<string>("Barcode");
                var original = await warehouseRepository.GetDeviceCode(task.Value<string>("Original"));
                var destination = await warehouseRepository.GetDeviceCode(task.Value<string>("Destination"));
                var remark = task.Value<string>("Remark");
                var priority = int.TryParse(task.Value<string>("Priority"), out var p) ? p : 0;
                //换层任务一次只让走一个 通过接口取出IO_CONTROL表信息
                var IOControlMessage = await interfaceService.SyncOutput("WMS", "Get", null, null, id) as JObject;

                //取值为空 设置为3  管理把这任务删了这种
                var task_kind = IOControlMessage?.Value<int>("Type") ?? 100;

                if (task_kind == 5)
                {
                    //判断当前5任务类型有没有不等于0的 并且小于900的   有就不获取  
                    var ChangelayerTask = await interfaceService.SyncOutput("WMS", "ChangeLayerTask", null, null, id) as JObject;
                    if (ChangelayerTask != null && Convert.ToInt32(ChangelayerTask) != 0)
                    {
                        return;
                    }
                    //add for KUn 3.0 增加判断是否存在当前车的任务
                    var curVehicleTask = await rMSTaskRepository.GetCurrentVehicleTask(Convert.ToInt32(remark));
                    if (curVehicleTask.Any())
                    {
                        return;
                    }
                }

                //Update KUn 4.0 防止下错任务
                if (task_kind == 2 && destination.Value.ToString().Length>6)
                {
                    return;
                }



                #region   生成路径

                // 生成路径
                var routes = original.Value == destination.Value ?
                    [new() { Start = original.Value, End = destination.Value }] :
                    await _routeContext.FindRoutes(original.Value, destination.Value);

                if (!routes.Any())
                {
                    await commandBus.Notify("Task", ErrorEnum.没有可用路径, id,
                        cancellationToken: cancellationToken);
                    return;
                }


                #endregion

                // 拆分指令
                var instructions = new List<Instruction>();
                // shk：路径上的上一台设备（穿梭车取货要知道货从哪台输送机来）
                Models.Device backward = null;
                Route backwardRoute = null;
                // shk：按动作配方（ROUTE_ACTION）生成了取货、还没生成送货的穿梭车（下一条边从它出发且没配方时自动补 S3）
                string pickupWithoutSend = null;
                // shk：本次已占用负载的路由边（配方出错提前返回时退回）
                var loadedRoutes = new List<int>();

                foreach (var item in routes)
                {
                    //* 老咕噜棒子  类似
                    var device = await deviceRepository.GetDevice(item.Start.TrimEnd('*'));
                    var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);

                    // shk：动作配方。边上配了 ROUTE_ACTION 就按配方生成，不走驱动；
                    // 上一条边按配方给这台穿梭车生成了取货、还没送货，而这条边从这台车出发又没配，就只补一条送货，避免驱动再生成一次取货。
                    // （上一边只配了运动 7 或 0 时不补）
                    var action = !string.IsNullOrWhiteSpace(item.Action) ? item.Action
                        : device.Type == DeviceType.Rgv && pickupWithoutSend == device.Id ? "S3" : null;
                    if (action != null)
                    {
                        var end = await deviceRepository.GetDevice(item.End.TrimEnd('*'));
                        string actionError = null;
                        var built = end == null
                            ? null
                            : Checks.RouteAction.Build(item, device, end, action, out actionError);
                        if (built == null)
                        {
                            var reason = end == null
                                ? $"路由边 {item.Start}→{item.End} 的终点设备 {item.End} 不存在"
                                : $"路由边 {item.Start}→{item.End} 的动作配方 {action} 有误：{actionError}";
                            // 前面已经占用的路由负载退回去，否则任务没生成、负载却一直挂着
                            foreach (var loaded in loadedRoutes)
                            {
                                await deviceRepository.LoadRoute(loaded, -1);
                            }
                            await commandBus.Notify("Task", reason, id, cancellationToken: cancellationToken);
                            return;
                        }
                        instructions.AddRange(built);
                        // 记下"已取货、待送货"的穿梭车：取货置位，同一台车送货清掉
                        foreach (var b in built)
                        {
                            if (b.Type == InstructionType.RgvPickup)
                            {
                                pickupWithoutSend = b.OriginalDevice;
                            }
                            else if (b.Type == InstructionType.RgvSend && b.OriginalDevice == pickupWithoutSend)
                            {
                                pickupWithoutSend = null;
                            }
                        }
                        if (item.Id > 0)
                        {
                            await deviceRepository.LoadRoute(item.Id, 1);
                            loadedRoutes.Add(item.Id);
                        }
                        backward = device;
                        backwardRoute = item;
                        continue;
                    }
                    pickupWithoutSend = null;

                    if (driver is IBackwardAwareDriver backwardAware)
                    {
                        instructions.AddRange((await backwardAware.GenerateInstructions(new(original.Key, device), new(destination.Key, await deviceRepository.GetDevice(item.End.TrimEnd('*'))), backward))
                            .Select(i =>
                            {
                                // 目标是上一站的指令（穿梭车取货）属于上一条边（如 12020→11001），发送检测按那条边的 ROUTE_CHECK 查
                                i.Route = backward != null && backwardRoute != null && i.DestinationDevice == backward.Id ? backwardRoute.Id : item.Id;
                                return i;
                            }));
                        if (item.Id > 0)
                        {
                            await deviceRepository.LoadRoute(item.Id, 1);
                            loadedRoutes.Add(item.Id);
                        }
                        backward = device;
                        backwardRoute = item;
                        continue;
                    }
                    backward = device;
                    backwardRoute = item;

                    //var b = await driver.GenerateInstructions(new(original.Key, device), new(destination.Key, await deviceRepository.GetDevice(item.End.TrimEnd('*'))));
                    //var c = (await driver.GenerateInstructions(new(original.Key, device), new(destination.Key, await deviceRepository.GetDevice(item.End.TrimEnd('*'))))).Select(i =>
                    //{
                    //    i.Route = item.Id;
                    //    return i;
                    //});
                    //var a = await deviceRepository.GetDevice(item.End.TrimEnd('*'));
                    //T_DEVICE_TASK  => i.Route      T_DEVICE_ROUTE = >item.Id

                    instructions.AddRange((await driver.GenerateInstructions(new(original.Key, device), new(destination.Key, await deviceRepository.GetDevice(item.End.TrimEnd('*')))))
                        .Select(i =>
                        {
                            i.Route = item.Id;
                            return i;
                        }));

                    if (item.Id > 0)
                    {
                        await deviceRepository.LoadRoute(item.Id, 1);
                        loadedRoutes.Add(item.Id);
                    }
                    //Update KUn 3.0  增加提升机锁
                    if (instructions.Any() && task_kind == 5 && instructions.First().Type == InstructionType.ElevatorPickup)
                    {
                        //判断当前提升机是否有换层锁，有的话 当前提升机需要等锁清了才行
                        var lockedLift = await rmsChangeLayer.selectSingleChangerLayerLockedLift(int.Parse(remark));
                        if (lockedLift is  { } && instructions.Count <3)
                        {
                            //当前任务不能获取拆分
                            return;
                        }
                        //更新T_FORCECHANGELAYER    remark 是车 ChangeLayerLocked =》 0，1  LockedLift 写提升机
                        await rmsChangeLayer.UpdateVehicleLocked(Convert.ToInt32(remark), 1, Convert.ToInt32(instructions.First().OriginalDevice));

                    }
                }

                if (instructions.Count == 0)
                {
                    await commandBus.Notify("Task", ErrorEnum.未生成任何指令, id,
                        cancellationToken: cancellationToken);
                    return;
                }

                // 持久指令

                for (var i = 0; i < instructions.Count; i++)
                {
                    //10.TASK_GROUP  IO_Control 那来的
                    instructions[i].Task = id;
                    //2.TASK_BARCODE
                    instructions[i].Barcode = barcode;
                    //3.TASK_LEVEL
                    instructions[i].Priority = priority;
                    //4.TASK_ORDER
                    instructions[i].Index = i;
                    //5.TASK_START
                    instructions[i].Original = original.Key;
                    //6.TASK_END
                    instructions[i].Destination = destination.Key;
                    //7.TASK_PARAMS
                    instructions[i].Parameters = remark;
                    //8.TASK_STATUS
                    instructions[i].State = i == 0 ? InstructionState.Ready : InstructionState.Created;
                    //9.TASK_TIME
                    instructions[i].Timestamp = timestamp;
                    //1.TASK_ID
                    instructions[i].Id = await instructionRepository.CreateInstruction(instructions[i]);
                }


                // 任务状态获取7
                await interfaceService.SyncOutput("WMS", "Accept", id.ToString(), null, null);


                // 触发事件
                await commandBus.Trigger(new AutoGenerateSuccessEvent
                {
                    Task = id,
                    Barcode = barcode,
                    Original = original,
                    Destination = destination,
                    Instructions = instructions,
                    Timestamp = timestamp
                }, cancellationToken);


                // 日志
                if (notification.Count == 0)
                {
                    foreach (var item in instructions)
                    {
                        logger.LogInformation(DomainParameter.LogEventId,
                            "生成指令 #{Id}：序号【{Index}】，设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Coordinate0}】，终点坐标【{Coordinate1}】，任务信息【{Barcode} 从 {Original} 到 {Destination}】。",
                            item.Id,
                            item.Index + 1,
                            item.OriginalDevice,
                            (int)item.Type % 10,
                            item.DestinationDevice,
                            item.OriginalCoordinate,
                            item.DestinationCoordinate,
                            barcode,
                            original.Key,
                            destination.Key);
                    }
                }
            }
        }
    }
}
