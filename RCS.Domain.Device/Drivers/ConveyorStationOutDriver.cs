using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 出库站台输送线驱动
    /// </summary>
    /// {
    ///     "connection": "SiemensPlcConnection",   连接
    ///     "server": "PLC",                        OPC Server
    ///     "readTag": "PLC.12001.input",           读标签
    ///     "writeTag": "PLC.12001.output",         写标签
    ///     "coordinate":"01-01-01",                站台坐标
    ///     "end":true,                             是否尽头
    ///     "loadSensor": 1,                        载货时的开关状态
    ///     "instrSensor": {                        指令发送时要求的开关状态（可选）
    ///         "6": 1
    ///     }
    /// }
    public class ConveyorStationOutDriver : ConveyorAbstractDriver
    {
        /*
         * 重写 Kean.Domain.Device.Drivers.ConveyorAbstractDriver.GenerateInstructions 方法
         */
        public override Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            if (device.Value.Parameter.Value<bool?>("end") == true)
            {
                return Task.FromResult(new Instruction[]
                {
                    // 反转
                    new()
                    {
                        Type = InstructionType.ConveyorReverse,
                        OriginalDevice = device.Value.Id,
                        OriginalCoordinate = string.Empty,
                        DestinationDevice = forward.Value.Id,
                        DestinationCoordinate = string.Empty
                    }
                });
            }
            return base.GenerateInstructions(device, forward);
        }
    }
}
