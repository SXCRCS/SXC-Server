using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，更新路径状态
    /// </summary>
    [EventHandlerIndex(10)]
    public sealed class AutoReceiveSuccessEventHandler_Route(
        IDeviceRepository deviceRepository,             // 设备仓库
        IInstructionRepository instructionRepository    // 指令仓库
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        private static readonly ConcurrentDictionary<int, string[]> _routeNodes = new(); // 路径节点缓存

        /// <summary>
        /// 处理程序
        /// Update KUn 2.0 更新路径状态  同时 调整权重
        /// 设备状态恢复启用   路径不健康更新
        /// 任务完成 -1 load
        /// main 表 的 DEVICE_ROUTES 字段  起点终点都要填 
        /// 元婴修士 ook 100%
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            //if (@event != null)
            //{
            //    if (@event.Device.Id == "15102")
            //    {
            //        string kk = "";
            //    }
            
            //}

            // 1.初始化缓存
            if (_routeNodes.IsEmpty)
            {
                var routeNodes = new Dictionary<int, List<string>>();
                //routeNodes = {
                //    "路线A": [1, 2],
                //    "路线B": [3]}
                //取出所有设备  为了取出所有的路径编号
                foreach (var device in await deviceRepository.GetDevices())
                {
                    // 取出所有路径表  反序列化 成 int 路径数组
                    foreach (var routeId in device.Routes)
                    {
                        if (!routeNodes.TryGetValue(routeId, out var nodes))
                        {
                            routeNodes.Add(routeId, nodes = []);
                        }
                        nodes.Add(device.Id);
                    }
                }

                foreach (var route in await deviceRepository.GetRoutes())
                {
                    _routeNodes.TryAdd(route.Id, routeNodes.TryGetValue(route.Id, out var nodes) ? [.. nodes.DistinctBy(n => n)] : []);
                }
            }


            // 更新状态  路径表中配置了当前路径  @event.Device.Routes.Any()  多此一举  防御性编程 
            //当前状态 和 数据库的状态 不一致 就进
            //1.先 更新路径状态
            if (@event.Device.Routes.Any() && @event.State != @event.Device.State)
            {
                //订阅上来的 状态 
                switch (@event.State)
                {

                    case DeviceState.Idle:
                    case DeviceState.Running:
                    case DeviceState.Finished:
                        // 当设备由不良状态转为当前状态时，可能改变路径健康状态
                        if (@event.Device.State == DeviceState.Error || @event.Device.State == DeviceState.Offline)
                        {
                            // 取出设备状态是 报警和离线的
                            var errorDevices = (await deviceRepository.GetDevices(DeviceState.Error, DeviceState.Offline))
                                .ToDictionary(d => d.Id, d => d);
                            foreach (var item in @event.Device.Routes)
                            {
                                var route = await deviceRepository.GetRoute(item);
                                if (!_routeNodes.ContainsKey(item))
                                {
                                    continue;
                                }
                                // 当路径所有设备节点均无故障时，路径变为健康状态
                                if (route?.Healthy == false && _routeNodes[item].All(n => !errorDevices.ContainsKey(n)))
                                {
                                    //路径不健康了 权重会变大
                                    await deviceRepository.UpdateRoute(item, true, @event.Device.Id, "recovered", null);
                                }
                            }
                        }
                        // 有指令完成时，可能解除所覆盖的路径负载
                        if (@event.State == DeviceState.Finished && @event.Instruction.HasValue)
                        {
                            var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
                            if (instruction?.Task > 0 && instruction.Route > 0)
                            {
                                // 当前指令组所有覆盖该路径的指令均完成时，降低路径负载
                                if (!(await instructionRepository.GetInstructions((nameof(Instruction.Task), instruction.Task)))
                                    .Any(i => i.Id != instruction.Id && i.Route == instruction.Route && i.State != InstructionState.Completed))
                                {
                                    await deviceRepository.LoadRoute(instruction.Route, -1);
                                }
                            }
                        }
                        break;
                    case DeviceState.Error:
                    case DeviceState.Offline:
                        // 当设备转为报警或离线状态时，关联路径将变为不健康状态
                        if (@event.Device.State != DeviceState.Error && @event.Device.State != DeviceState.Offline)
                        {
                            var healthState = @event.State == DeviceState.Error ? "fault" : "offline";
                            int? errCode = @event.State == DeviceState.Error && @event.Error is > 0 ? (int)@event.Error.Value : null;
                            foreach (var item in @event.Device.Routes)
                            {
                                await deviceRepository.UpdateRoute(item, false, @event.Device.Id, healthState, errCode);
                            }
                        }
                        break;
                }
            }
        }
    }
}
