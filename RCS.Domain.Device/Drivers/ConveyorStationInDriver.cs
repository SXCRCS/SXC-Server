using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 入库站台输送线驱动  层间线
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
    /// 
    public class ConveyorStationInDriver(IServiceProvider serviceProvider) : ConveyorAbstractDriver
    {

        /*
         * 重写 Kean.Domain.Device.Drivers.ConveyorAbstractDriver.GenerateInstructions 方法
         */
        public override async Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
            // 巷道内堆垛机指令
            var laneway = Factory.CreateDriverInstance(forward.Value.Driver, serviceProvider);
            // shk：四向车在接驳口的取货格（pickCoordinate，没配用 coordinate）
            return await laneway.GenerateInstructions(new(StationCoordinate.Pick(device.Value), forward.Value), new(forward.Key, forward.Value));
        }

    }
}
