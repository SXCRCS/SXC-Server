using AutoMapper;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 发送指令命令处理程序
    /// Update KUn 3.0 
    /// 发送拆分任务
    /// </summary>
    public sealed class AutoSendCommandHandler(
        ILogger<AutoSendCommandHandler> logger,         // 日志
        IServiceProvider serviceProvider,               // 服务供应商
        ICommandBus commandBus,                         // 命令总线
        IEventBus eventBus,                             // 事件总线
        INotification notification,                     // 总线通知
        IMapper mapper,                                 // 模型映射
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository    // 指令仓库
    ) : CommandHandler<AutoSendCommand>
    {
        private const int NUMBER_MIN = 1001;  // 最小指令号
        private const int NUMBER_MAX = 30000; // 最大指令号

        private static Dictionary<int, int> _oppositeRoute; // 反向路径

        // shk：每条指令上一次的发送检测失败原因；原因没变就不再重复通知、不重复写库（每轮发送都会检测一次）
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _checkFailures = new();

        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoSendCommand command, CancellationToken cancellationToken)
        {
            // 初始化
            if (Private("Queue") is not Queue<Instruction> queue)
            {
                var instructions = (await instructionRepository.GetInstructions()).OrderByDescending(i => i.Priority);
                var readyInstructions = instructions.Where(i => i.State == InstructionState.Ready);
                if (readyInstructions.Any())
                {


                    //排序指令
                    var numbers = new HashSet<int>(instructions.Where(i => i.Number >= NUMBER_MIN).Select(i => i.Number));
                    // 初始化一个名为"Queue"的私有队列，队列元素来自对readyInstructions的筛选和处理
                    Private("Queue", queue = new(readyInstructions.Where(i =>
                    {
                        // 判断已分配的编号数量是否小于可分配的最大数量
                        // NUMBER_MAX：编号最大值；NUMBER_MIN：编号最小值
                        // (NUMBER_MAX - NUMBER_MIN + 1) 是可分配的编号总数（如MIN=1、MAX=5，则总数为5）
                        if (numbers.Count < NUMBER_MAX - NUMBER_MIN + 1)
                        {
                            // 1. 为当前指令i计算初始编号
                            // 用指令ID对编号总数取模，再加上最小值，确保初始编号在[MIN, MAX]范围内
                            i.Number = i.Id % (NUMBER_MAX - NUMBER_MIN + 1) + NUMBER_MIN;
                            // 2. 确保编号唯一：如果初始编号已被使用（存在于numbers集合中）
                            while (numbers.Contains(i.Number))
                            {
                                // 则自增编号，达到最大值回到 NUMBER_MIN
                                // shk：原来回到 1，而查重集合只收 >= NUMBER_MIN 的号，回绕后 1、2… 不查重，可能两条指令同号
                                i.Number = i.Number >= NUMBER_MAX ? NUMBER_MIN : i.Number + 1;
                            }
                            // 3. 将分配的唯一编号加入已使用集合，标记为已占用
                            numbers.Add(i.Number);
                            return true;
                        }
                        else
                        {
                            return false;
                        }
                    })));


                    //浅拷贝下一个指令
                    var next = typeof(AutoSendCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoSendCommand).GetProperty(nameof(command.Parameter)).SetValue(next, JObject.FromObject(queue.First()));
                    Output(nameof(command.Next), next);

                    // 初始化缓存
                    //1.正向路线 ID→反向路线 ID
                    // 2.(("A","B"),1)、(("B","A"),2)、(("C","D"),3)。
                    if (_oppositeRoute == null)
                    {
                        _oppositeRoute = new Dictionary<int, int>();
                        var routes = (await deviceRepository.GetRoutes())
                            .Where(r =>
                            {
                                r.Start = r.Start.TrimEnd('*');
                                r.End = r.End.TrimEnd('*');
                                return r.Start != r.End;
                            })
                            .ToDictionary(r => (r.Start, r.End), r => r.Id);// 转换为字典：键是(起点,终点)，值是路线ID
                        //item.Key是(Start, End) item.Value是原路线的 ID
                        foreach (var item in routes)
                        {
                            //(item.Key.End, item.Key.Start)
                            if (routes.TryGetValue((item.Key.End, item.Key.Start), out var i))
                            {
                                _oppositeRoute.Add(item.Value, i);
                            }
                        }
                    }




                }

            }
            // 迭代
            else
            {
                var instruction = queue.Dequeue();
                //queue  浅拷贝  next
                if (queue.Count > 0)
                {
                    var next = typeof(AutoSendCommand).GetMethod(nameof(MemberwiseClone), BindingFlags.Instance | BindingFlags.NonPublic).Invoke(command, null);
                    typeof(AutoSendCommand).GetProperty(nameof(command.Parameter)).SetValue(next, JObject.FromObject(queue.First()));
                    Output(nameof(command.Next), next);
                }


                // 设备状态  

                //1.启用 标识 DEVICE_FLAG
                //当前设备禁用了 就不能执行了
                var device = await deviceRepository.GetDevice(instruction.OriginalDevice);
                if (!device.Enabled)
                {
                    await commandBus.Notify("Device", ErrorEnum.设备未启用, device.Id, cancellationToken: cancellationToken);
                    await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.设备未启用), cancellationToken);
                    return;
                }

                //2.设备锁
                //DEVICE_LOCK
                if (device.Locked.Any() && !device.Locked.Contains(instruction.Id))
                {
                    await commandBus.Notify("Device", ErrorEnum.设备已预约, device.Id, cancellationToken: cancellationToken);
                    await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.设备已预约), cancellationToken);
                    return;
                }



                ///3.提升机任务发送时候 判断有没有 提升机的   ElevatorPickup  和 ElevatorSend  除了自己的任务存在   是当前车号    TASK_GROUP不是自己的  
                ///4.任务号小的先发  并且  有状态不是ready 和 create的存咋当前 ElevatorPickup 不能发送
                if (instruction.Type == InstructionType.ElevatorPickup)
                {
                    var changeLayerTask = await instructionRepository.GetInstructionElevatorTask(device.Id, instruction.Task);
                    if (changeLayerTask.Any())
                    {
                        await commandBus.Notify("Device", ErrorEnum.设备不空闲, device.Id, cancellationToken: cancellationToken);
                        await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.设备不空闲), cancellationToken);
                        return;
                    }
                }

                //创建驱动
                //测试玩的
                //var a = Domain.Device.Drivers.Factory.LoadDriverType("ConveyorStandardDriver");
                //var driver = Factory.CreateDriverInstance(a, serviceProvider);
                var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                var connection = default(IDeviceConnection);
                if (device.Parameter.TryGetValue("connection", out var c))
                {
                    //主动读下当前设备
                    connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                    var response = await connection.Read(device.Id).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);
                    if (response is Exception ex)
                    {
                        await commandBus.Notify(nameof(Exception), ErrorEnum.数据读取失败, ex.InnerException, cancellationToken: cancellationToken);
                        await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.数据读取失败), cancellationToken);
                        return;
                    }

                    //主动读的结果做判断
                    var data = response == null ? null : await driver.DecodeInput(device, response as byte[]);
                    if (data == null || data.Value<string>("state") != nameof(DeviceState.Idle))
                    {
                        await commandBus.Notify("Device", ErrorEnum.设备不空闲, device.Id, cancellationToken: cancellationToken);
                        await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.设备不空闲), cancellationToken);
                        return;
                    }



                    //取Base表的开关
                    //var startSensor = device.Parameter["instrSensor"]?.Value<byte?>(((int)instruction.Type % 10).ToString());
                    //var b = (int)instruction.Type % 10;
                    //var a =  device.Parameter["instructionSensor"]?.Value<byte?>(b.ToString());
                    //var startSensor = device.Parameter["instructionSensor"]?.Value<byte?>(((int)instruction.Type % 10).ToString());
                    //if (startSensor.HasValue)
                    //{
                    //    var sensor = data["raw"].Value<byte>("sensor");
                    //    if (sensor != startSensor)
                    //    {
                    //        await commandBus.Notify("Sensor", ErrorEnum.设备状态不合法, sensor, cancellationToken: cancellationToken);
                    //        await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.设备状态不合法), cancellationToken);
                    //        return;
                    //    }
                    //}

                    var sensorToken = device.Parameter["instructionSensor"]?[((int)instruction.Type % 10).ToString()];
                    if (sensorToken != null)
                    {
                        List<byte> allowedSensors = sensorToken.Type == JTokenType.Array
                            ? sensorToken.ToObject<List<byte>>()      // 数组：[0,2]
                            : new List<byte> { sensorToken.ToObject<byte>() }; // 单个值：3

                        // 实际传感器值
                        var sensor = data["raw"].Value<byte>("sensor");


                        int faultCode1 = Convert.ToInt32(sensor);
                        int[] bits1 = new int[8];


                        // 从0开始循环，正确获取每一位
                        for (int i = 0; i < 8; i++)
                        {
                            int mask = 1 << i;  // 使用i作为位移量，从0开始
                            bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                        }
                        if (!allowedSensors.Contains(sensor))
                        {
                            int faultCode11 = Convert.ToInt32(allowedSensors.FirstOrDefault());
                            int[] bits11 = new int[8];


                            // 从0开始循环，正确获取每一位
                            for (int k = 0; k < 8; k++)
                            {
                                int mask = 1 << k;  // 使用i作为位移量，从0开始
                                bits11[k] = (faultCode11 & mask) != 0 ? 1 : 0;
                            }
                            if (bits11[0] != bits1[0])
                            {
                                await commandBus.Notify("Sensor", ErrorEnum.有货光电未遮挡, sensor, cancellationToken);
                                await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.有货光电未遮挡), cancellationToken);
                                return;
                            }
                            if (bits11[1] != bits1[1])
                            {
                                await commandBus.Notify("Sensor", ErrorEnum.允许取货, sensor, cancellationToken);
                                await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.允许取货), cancellationToken);
                                return;
                            }
                            if (bits11[3] != bits1[3])
                            {
                                await commandBus.Notify("Sensor", ErrorEnum.允许放货, sensor, cancellationToken);
                                await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.允许放货), cancellationToken);
                                return;
                            }
                            if (bits11[4] != bits1[4])
                            {
                                //string a = $"{instruction.Type}4";
                                await commandBus.Notify("Sensor", ErrorEnum.提升机未上报入车完成, sensor, cancellationToken);
                                await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.提升机未上报入车完成), cancellationToken);
                                return;
                            }
                        }



                        if (!allowedSensors.Contains(sensor))
                        {
                            await commandBus.Notify("Sensor", ErrorEnum.设备状态不合法, sensor, cancellationToken);
                            await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.设备状态不合法), cancellationToken);
                            return;
                        }
                    }


                }


                // 驱动条件
                //确定发送的指令组 这个是预留给堆垛机用的
                //1.instruction.Task的值决定group
                //2.instruction.Task > 0  当当前指令属于某个任务组时，发送该任务组的所有相关指令，按索引顺序排列
                //3.instruction.Task <= 0 group仅包含当前指令（[instruction]是数组语法，创建只含一个元素的数组）。
                var group = instruction.Task > 0 ? (await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task))).OrderBy(i => i.Index).ToArray() : [instruction];

                // shk：发送检测。路由边配了 ROUTE_CHECK 用配的，没配用统一规则（输送：自己有货空闲、下一节没货；
                // 穿梭车取货：起点有货空闲、终点没货空闲无逻辑有货；送货：终点空闲没货）。见 Checks/SendCheckRules、Checks/SendCheck。
                var checkExpression = await Checks.SendCheckRules.Build(instruction, group, deviceRepository.GetRoute, deviceRepository.GetDevice);
                if (checkExpression.Length > 0)
                {
                    var failed = await new Checks.SendCheck(serviceProvider).Evaluate(checkExpression);
                    if (failed.Count > 0)
                    {
                        var reason = $"发送检测不满足：{string.Join("；", failed)}";
                        if (!_checkFailures.TryGetValue(instruction.Id, out var last) || last != reason)
                        {
                            if (_checkFailures.Count > 1000)
                            {
                                // 已删除指令的残留记录，攒多了清一次
                                _checkFailures.Clear();
                            }
                            _checkFailures[instruction.Id] = reason;
                            await commandBus.Notify("Device", reason, device.Id, cancellationToken: cancellationToken);
                            await eventBus.Publish("Device.Unsent", (instruction.Id, reason), cancellationToken);
                        }
                        return;
                    }
                }
                _checkFailures.TryRemove(instruction.Id, out _);
                //1. invalid   - 指令索引排序
                //2. interrupt - group（发送整个指令组）
                (var interrupt, var invalid) = await driver.SendingInstruction([.. group], instruction.Index)
                    .ContinueWith(task =>
                    {
                        task.Exception?.Handle(ex => ex is SendingInstructionException);
                        return (!task.IsCompletedSuccessfully || !task.Result, task.Exception?.InnerException.Message);
                    }, cancellationToken);


                //放总线里
                if (interrupt)
                {
                    if (invalid != null)
                    {
                        await commandBus.Notify("Device", invalid, device.Id,cancellationToken: cancellationToken);
                        await eventBus.Publish("Device.Unsent", (instruction.Id, invalid), cancellationToken);
                    }
                    return;
                }


                // 对向冲突
                //方法 作用
                //Skip(n) 跳过前 n 个
                //Take(n) 取前 n 个
                //SkipWhile(条件)  连续跳过满足条件的，直到不满足
                //TakeWhile(条件)  连续取满足条件的，直到不满足
                //Where(条件)  所有满足条件的都留下
                //DistinctBy(字段) 按字段去重
                //Reverse()   反转顺序
                //new Stack 是泛型堆栈 不能存字符串  
                //操作 代码  作用
                //入栈  Push(int item)  把整数添加到栈顶
                //出栈  Pop()   移除并返回栈顶元素（栈空会报错）
                //查看栈顶 Peek()  返回栈顶元素，但不移除
                //判断空 Count / Any()   检查栈里有没有元素
                //清空  Clear() 删除栈中所有元素
                if (instruction.Route > 0 && _oppositeRoute.Count > 0)
                {
                    var oppositeRoutes = new Stack<int>(group
                        .DistinctBy(i => i.Route)//去重
                        .SkipWhile(i => i.Index <= instruction.Index) //跳过前面符合条件的
                        .TakeWhile(i => _oppositeRoute.ContainsKey(i.Route))//取出后面符合条件的
                        .Select(i => _oppositeRoute[i.Route])
                        .Reverse());
                    var routeIndex = 1;
                    if (_oppositeRoute.TryGetValue(instruction.Route, out var r0))
                    {
                        routeIndex = 0;
                        oppositeRoutes.Push(r0);
                    }
                    var ignoreTasks = new HashSet<int>();
                    while (oppositeRoutes.Count > 0)
                    {
                        var currentRoute = oppositeRoutes.Peek();
                        foreach (var item in await instructionRepository.GetInstructions((nameof(Instruction.Route), currentRoute)))
                        {
                            if (!ignoreTasks.Contains(item.Task))
                            {
                                if (item.Task > 0)
                                {
                                    ignoreTasks.Add(item.Task);
                                }
                                var taskRoutes = (item.Task > 0 ? (await instructionRepository.GetInstructions((nameof(Instruction.Task), item.Task))).OrderByDescending(i => i.Index).ToArray() : [item])
                                    .GroupBy(i => i.Route)
                                    .Select((g, i) => (Index: i, Route: g.Key, Conflict: g.Any(i => i.State == InstructionState.Sent || i.State == InstructionState.Running || i.State == InstructionState.Error)));
                                if (routeIndex > 1 && taskRoutes.First().Route != currentRoute)
                                {
                                    continue;
                                }
                                var tempQueue = new Queue<int>(oppositeRoutes);
                                var continousRoutes = taskRoutes.SkipWhile(t => t.Route != currentRoute).TakeWhile(t => tempQueue.TryDequeue(out var r) && r == t.Route).ToArray();
                                if (continousRoutes.Any(t => t.Conflict) || taskRoutes.FirstOrDefault(t => t.Index == continousRoutes.Last().Index + 1).Conflict)
                                {
                                    await commandBus.Notify(nameof(Instruction.Task), ErrorEnum.对向指令冲突, item.Task, cancellationToken: cancellationToken);
                                    await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.对向指令冲突), cancellationToken);
                                    return;
                                }
                            }
                        }
                        oppositeRoutes.Pop();
                        routeIndex++;
                    }
                }



                // 切点事件
                await commandBus.Trigger(mapper.Map<AutoSendExecutingEvent>(instruction), cancellationToken);


                //1.总线 没异常进
                if (notification.Count == 0)
                {
                    //Update KUn 3.0  
                    //四向车任务变成发送
                    //增加逻辑入库任务  当前序号不是0的 不发送，通过接口触发 并且起点是不包括-
                    if (connection == null &&  !Regex.IsMatch(instruction.Original, @"^\d+$")&& instruction.Type== InstructionType.LanewayVirtual)
                    {
                        await instructionRepository.SendInstruction(instruction.Id, instruction.Number);
                        //await instructionRepository.SendInstructionAM(instruction.Id, instruction.Number);
                    }

                    if (connection == null && Regex.IsMatch(instruction.Original, @"^\d+$") && instruction.Type == InstructionType.LanewayVirtual)
                    {
                        await instructionRepository.SendInstructionAM(instruction.Id, instruction.Number);
                    }
                    //if (connection != null)
                    //{

                    //    //// 更新发送状态  发送状态 修改状态更新 任务sent
                    //    ////Update KUn 3.0
                    //    await instructionRepository.SendInstruction(instruction.Id, instruction.Number);
                       
                    //}
                    logger.LogInformation(1, $"发送的任务号是{instruction.Number}****设备号是****{instruction.Id}");
                    if (connection != null)
                    {
                        // 预约锁
                        if (!device.Locked.Contains(instruction.Id))
                        {
                            //Update KUn 3.0
                            //var locked = new List<int>() { instruction.Id };
                            //foreach (var item in group.Where(i => i.Index > instruction.Index))
                            //{
                            //    if (item.OriginalDevice != instruction.OriginalDevice)
                            //    {
                            //        break;
                            //    }
                            //    locked.Add(item.Id);
                            //}
                            //await deviceRepository.LockDevice(device.Id, [.. locked.Except(device.Locked)]);


                            await deviceRepository.LockDevice(device.Id, [.. group
                            .SkipWhile(i => i.Index < instruction.Index)
                            .TakeWhile(i => i.OriginalDevice == instruction.OriginalDevice)
                            .Select(i => i.Id)
                            .Except(device.Locked)]);


                        }

                        //// 更新发送状态  发送状态 修改状态更新 任务sent
                        ////Update KUn 3.0
                        await instructionRepository.SendInstruction(instruction.Id, instruction.Number);

                        // 发送指令
                        var exception = await connection.Write(device.Id, await driver.EncodeOutput(device, instruction, InstructionHeader.Instruct))
                            .ContinueWith(t => t.Exception, cancellationToken);
                        logger.LogInformation(1, $"发送的任务号是{instruction.Number}****设备号是****{instruction.Id}");
                        if (exception != null)
                        {
                            await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException, cancellationToken: cancellationToken);
                            await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.数据写入失败), cancellationToken);
                            return;
                        }
                    }


                    //Update KUn 4.0 CTTL对接安迈  检测发送状态
                    //if (instruction.State != InstructionState.Sent && instruction.Index !=0)
                    //{
                    //    await commandBus.Notify("Sensor", ErrorEnum.等待安迈分配货位中, instruction.State, cancellationToken);
                    //    await eventBus.Publish("Device.Unsent", (instruction.Id, ErrorEnum.等待安迈分配货位中), cancellationToken);
                    //    return;
                    //}


                    // 成功事件
                    await commandBus.Trigger(mapper.Map<AutoSendSuccessEvent>(instruction), cancellationToken);
                }


                // 日志
                if (notification.Count == 0 && connection != null)
                {
                    logger.LogInformation(DomainParameter.LogEventId,
                        "向下位机发送指令 #{Id}：指令号【{Number}】，设备【{Device}】，命令【{Type}】，目标设备【{Forward}】，起点坐标【{Coordinate0}】，终点坐标【{Coordinate1}】，条码【{Barcode}】。",
                        instruction.Id,
                        instruction.Number,
                        instruction.OriginalDevice,
                        (int)instruction.Type % 10,
                        instruction.DestinationDevice,
                        instruction.OriginalCoordinate,
                        instruction.DestinationCoordinate,
                        instruction.Barcode);
                }
            }
        }
    }
}
