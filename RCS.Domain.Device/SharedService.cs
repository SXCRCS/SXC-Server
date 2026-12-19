using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device
{
    /// <summary>
    /// 共享服务
    /// </summary>
    public class SharedService(
        ICommandBus commandBus,                         // 命令总线
        IServiceProvider serviceProvider,               // 服务供应商
        IInstructionRepository instructionRepository,    // 指令仓库
        IWarehouseRepository warehouseRepository,       // 库房仓库
        ICellCommonRepository cellRepository,           // 货位仓库
        IInterfaceService interfaceService,             // 接口域共享服务
        INotification notification
    ) : IDeviceService
    {
        private readonly RouteContext<RouteStrategy_Dijkstra> _routeContext = new(serviceProvider); // 路径策略

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.RouteWeight 方法
         */
        public async Task<int?> RouteWeight(string original, string destination)
        {
            var routes = await _routeContext.FindRoutes(original, destination);
            return routes.Any() ? routes.Sum(r => r.Weight) : null;
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.CheckTransport 方法
         */
        public async Task<string> CheckTransport(string original, string destination)
        {
            var devices = new List<string>();
            foreach (var node in new[] { original, destination })
            {
                var device = await warehouseRepository.GetDeviceCode(node);
                // 编码和设备号不同的是货位（货位对应巷道），相同的是站台
                if (device.Key != device.Value && await cellRepository.GetCellFromZXY(node) is not { cell_type: 1 })
                {
                    return $"货位 {node} 不存在";
                }
                devices.Add(device.Value);
            }
            return devices[0] == devices[1] || (await _routeContext.FindRoutes(devices[0], devices[1])).Any()
                ? null
                : $"{original} 到 {destination} 没有可用路径";
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.CancelTask 方法
         */
        public async Task<bool> CancelTask(int task)
        {
            var instruction = (await instructionRepository.GetInstructions(("Task", task))).FirstOrDefault();
            if (instruction != null)
            {
                await commandBus.Execute(new ManualDeleteCommand { Id = -instruction.Id });
            }
            else
            {
                await interfaceService.SyncOutput("WMS", "DeleteIO", null, null, task);
            }
            return notification.FirstOrDefault() == null;
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.AllowDelete 方法
         */
        public async Task<bool> AllowDelete(int task)
        {
            var group = await instructionRepository.GetInstructions(("Task", task));
            return !group.Any(i => i.State != InstructionState.Completed);
        }




        /*
         * 实现 Kean.Domain.Shared.IDeviceService.GetInstructions 方法
         */
        public async Task<IEnumerable<JObject>> GetInstructions(int taskNumber)
        {
            if (taskNumber == 0)
            {
                return new List<JObject>();
            }
            var curGroup = await instructionRepository.GetInstructions(("Number", taskNumber));
            return curGroup.Select(
                c => new JObject
                {
                    ["Id"] = c.Id,
                    ["Task"] = c.Task,
                    ["Barcode"] = c.Barcode,
                    ["Index"] = c.Index,
                    ["Type"] = c.Type.ToString(),
                    ["Original"] = c.Original,
                    ["OriginalDevice"] = c.OriginalDevice,
                    ["OriginalCoordinate"] = c.OriginalCoordinate,
                    ["Destination"] = c.Destination,
                    ["DestinationDevice"] = c.DestinationDevice,
                    ["DestinationCoordinate"] = c.DestinationCoordinate,
                    ["Timestamp"] = c.Timestamp,
                    ["State"] = c.State.ToString()
                }
                );
        }



        /*
         * 实现 Kean.Domain.Shared.IDeviceService.updateDeviceTaskDestiation 方法
         * 定义更新 Update KUn 3.0
         */
        public async Task<bool> updateDeviceTaskDestiation(int task, string strEnd)
        {
            bool res = true;
            var group = await instructionRepository.GetInstructions(("Task", task));
            if (group.Any(i => i.State == InstructionState.ReadyAm))
            {
                // 后续指令就绪
                var next = group.First(i => i.Type == InstructionType.LanewayVirtual && i.State == InstructionState.ReadyAm);
                if (next !=null)
                {
                    //更新终点位置   TASK_END TASK_END_COORD AutoUpdateInterfaceCommand
                    var command = new AutoUpdateInterfaceCommand();
                    await commandBus.Execute(new AutoUpdateInterfaceCommand
                    {
                        ID = next.Id,
                        strEnd = strEnd,
                        GroupId = next.Task,
                        send = InstructionState.Sent
                    });

                    if (notification.FirstOrDefault() != null)
                    {
                        return false;
                    }

                    
                }
               
                //res = await instructionRepository.UpdateStateAndEnd(next.Id, InstructionState.Sent, strEnd);
            }
            return res;
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.ChangePriority 方法
         */
        public async Task ChangePriority(int task, int value)
        {
            await commandBus.Execute(new ManualPrioritizeCommand
            {
                Task = task,
                Priority = value
            });
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.ManualInstruction 方法
         */
        public async Task ManualInstruction(string device, string type, string forward, string original, string destination, string parameters, string barcode)
        {
            await commandBus.Execute(new ManualSendCommand
            {
                Id = 0,
                Device = device,
                Type = Enum.Parse<InstructionType>(type),
                Forward = forward,
                OriginalCoordinate = original,
                DestinationCoordinate = destination,
                Parameters = parameters,
                Barcode = barcode
            });
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.CustomizeInstruction 方法
         */
        public async Task CustomizeInstruction(string device, string parameters)
        {
            await commandBus.Execute(new ManualSendCommand
            {
                Device = device,
                Parameters = parameters
            });
        }

        /*
         * 实现 Kean.Domain.Shared.IDeviceService.GetSplitBit 方法
         */
        public async Task< bool> GetSplitBit(int device, int value)
        {

            var command1 = new AutoAGVInterfaceCommand();
            await commandBus.Execute(new AutoAGVInterfaceCommand
            {
                device = device,
                value = value

            });

            //return command1.res;
            if (notification.FirstOrDefault() != null)
            {
                return true;
            }

            return false;

        }



        public async Task< bool> writeValue(int device, int value)
        {

            var command = new AutoZZAGVCommand { Device = device, PLCValue = value };
            await commandBus.Execute(command);
            return command.Res;
        }








    }
}
