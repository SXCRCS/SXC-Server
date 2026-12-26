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
    /// 生成指令命令处理程序  版本：2026-12-22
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
        ICellCommonRepository cellCommonRepository
    ) : CommandHandler<AutoGenerateCommand>
    {
        private readonly RouteContext<RouteStrategy_Dijkstra> _routeContext = new(serviceProvider); // 路径策略

        /// <summary>
        /// 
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
        /// 版本更新：2026-12-22  新的内核版本  
        /// 更新内容: 1.去掉处理程序 开关升级的 先与运算 后异或运算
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


                #region KingKUn 1.1.0.0  2026-12-22   内核独立接管换层提升机换层任务
                //通过接口取出IO_CONTROL表信息（任务类型）
                //var IOControlMessage = await interfaceService.SyncOutput("WMS", "Get", null, null, id) as JObject;
                ////取值为空 设置为3  管理把这任务删了这种
                //var task_kind = IOControlMessage?.Value<int>("Type") ?? 100;

                //// shk 2026-12-18：旧 WMS 换层任务（IO_CONTROL Type = 5）不再接收：换层由内核产生（跨层作业、层均衡、跨层充电、手动换层），
                //// shk：提升机只由内核提升机端口控制，旧路径建了换层任务也走不通
                //if (task_kind == 5)
                //{
                //    logger.LogWarning(DomainParameter.LogEventId, "WMS 任务 {Id} 是旧换层任务（Type = 5），不再接收，换层由内核执行。", id);
                //    return;
                //}

                ////Update KUn 4.0 防止下错任务
                //if (task_kind == 2 && destination.Value.ToString().Length>6)
                //{
                //    return;
                //}
                #endregion


                // 已占用负载的路由边（生成失败时退回）
                var loadedRoutes = new List<int>();

                // 生成不了：原因写进 IO_CONTROL.ERROR_TEXT，任务留在 0，条件补齐后自动再生成。
                // 这里不能发总线通知：有通知整个命令会回滚，原因也就写不进去
                async Task FailAsync(string reason)
                {
                    foreach (var loaded in loadedRoutes)
                    {
                        await deviceRepository.LoadRoute(loaded, -1);
                    }
                    if (task?.Value<string>("Error") == reason) return;   // 每几秒重试一次，原因没变就不重复写
                    await interfaceService.SyncOutput("WMS", "Fail", id.ToString(), null, reason);
                    logger.LogWarning(DomainParameter.LogEventId, "WMS 任务 {Id} 没有生成指令：{Reason}", id, reason);
                }

                #region   生成路径

                // 生成路径
                var routes = original.Value == destination.Value ?
                    [new() { Start = original.Value, End = destination.Value }] :
                    await _routeContext.FindRoutes(original.Value, destination.Value);

                if (!routes.Any())
                {
                    await FailAsync($"{original.Key} 到 {destination.Key} 没有可用路径");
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

                foreach (var item in routes)
                {
                    var device = await deviceRepository.GetDevice(item.Start.TrimEnd('*'));
                    var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);

                    // shk：本条边用哪套动作配方。
                    // 1) 边上配了 ROUTE_ACTION（item.Action）→ 用配的，后面按配方拆，不走驱动。
                    // 2) 没配，但上一条边已经按配方让这台穿梭车取了货、还没送货，且本条边从这台车出发
                    //    → 自动补 "S3"（起点设备送货，命令字 3）。例：12011→11001 配了 E2，下一条 11001→12008 没配，
                    //    这里补 S3，只生成 11001 送货 @12008；若不补、改走穿梭车驱动，驱动会再生成一次取货。
                    // 3) 其余 → action 为 null，后面按驱动默认拆。
                    // 上一条边只配了运动 7 或 0、没有取货时，pickupWithoutSend 仍为空，不会补 S3。
                    var action = !string.IsNullOrWhiteSpace(item.Action) ? item.Action
                        : device.Type == DeviceType.Rgv && pickupWithoutSend == device.Id ? "S3" : null;

                    if (action != null)
                    {
                        // 按配方拆本条边：要终点设备，用来判断谁执行、指令目标是谁（写法见 Checks/RouteAction）
                        var end = await deviceRepository.GetDevice(item.End.TrimEnd('*'));
                        string actionError = null;
                        var built = end == null
                            ? null
                            : Checks.RouteAction.Build(item, device, end, action, out actionError);
                        // 终点不存在，或配方写错（动作码、S/E 前缀不对）→ 整单不拆，原因写回任务，已占用的路由负载退回
                        if (built == null)
                        {
                            var reason = end == null
                                ? $"路由边 {item.Start}→{item.End} 的终点设备 {item.End} 不存在"
                                : $"路由边 {item.Start}→{item.End} 的动作配方 {action} 有误：{actionError}";
                            await FailAsync(reason);
                            return;
                        }
                        instructions.AddRange(built);
                        // 跟踪「已取货、待送货」：本边生成了穿梭车取货 → 记下这台车；同一台车随后生成了送货 → 清掉。
                        // 下一条边若从这台车出发且没配 ROUTE_ACTION，上面就会自动补 S3。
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
                        // 本边占用负载 +1；整单生成失败时 FailAsync 按 loadedRoutes 退回
                        if (item.Id > 0)
                        {
                            await deviceRepository.LoadRoute(item.Id, 1);
                            loadedRoutes.Add(item.Id);
                        }
                        // 记下本边起点，下一条边（尤其穿梭车）要知道货从哪台设备来
                        backward = device;
                        backwardRoute = item;
                        continue;   // 已按配方生成，跳过下面的驱动拆分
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
                }

                if (instructions.Count == 0)
                {
                    await FailAsync($"{original.Key} 到 {destination.Key} 未生成任何指令");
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
