using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准提升机驱动
    /// </summary>
    /// {
    ///     "connection": "SiemensPlcConnection",   连接
    ///     "server": "PLC",                        OPC Server
    ///     "readTag": "PLC.15001.input",           读标签
    ///     "writeTag": "PLC.15001.output",         写标签
    ///     "coord{n}":"01-01-01",                  n层巷道坐标
    ///     "conveyor{n}":"12001",                  n层输送机
    ///     "loadSensor": 1,                        载货时的开关状态
    ///     "instrSensor": {                        指令发送时要求的开关状态（可选）
    ///         "2": 0,
    ///         "3": 1,
    ///     }
    /// }
    public class ElevatorStandardDriver(IServiceProvider serviceProvider) : ElevatorAbstractDriver
    {
        /*
         * 重写 Kean.Domain.Device.Drivers.LanewayAbstractDriver.GenerateInstructions 方法
         */
        public override async Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            var instructions = new List<Instruction>();
            if (forward.Value.Type == DeviceType.Laneway)
            {
                var layer = forward.Value.Parameter.Value<int>("layer");
                instructions.AddRange(await base.GenerateInstructions(new(device.Value.Id, device.Value), new($"00-00-{layer:00}", device.Value)));
                // 追加巷道指令
                var laneway = Factory.CreateDriverInstance(forward.Value.Driver, serviceProvider);
                instructions.AddRange(await laneway.GenerateInstructions(new(device.Value.Parameter.Value<string>($"coord{layer}"), forward.Value), forward));
                return [.. instructions];
            }
            else
            {
                return await base.GenerateInstructions(device, forward);
            }
        }
    }
}
