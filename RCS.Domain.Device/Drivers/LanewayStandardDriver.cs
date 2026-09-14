using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准巷道驱动
    /// </summary>
    /// {
    ///     "layer": 1  层
    /// }
    public class LanewayStandardDriver(IServiceProvider serviceProvider) : LanewayAbstractDriver
    {
        /*
         * 重写 Kean.Domain.Device.Drivers.LanewayAbstractDriver.GenerateInstructions 方法
         */
        public override async Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            if (forward.Value.Type == DeviceType.Elevator)
            {
                var layer = device.Value.Parameter.Value<int>("layer");
                // 提升机指令
                var elevator = Factory.CreateDriverInstance(forward.Value.Driver, serviceProvider);
                return
                [
                    ..await elevator.GenerateInstructions(new($"00-00-{device.Value.Parameter.Value<int>("layer"):00}", forward.Value), new(forward.Value.Id, forward.Value)),
                    ..await base.GenerateInstructions(device, new(forward.Value.Parameter.Value<string>($"coord{layer}"), device.Value))
                ];
            }
            else
            {
                return await base.GenerateInstructions(device, forward);
            }
        }
    }
}
