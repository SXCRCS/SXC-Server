namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准输送线驱动
    /// </summary>
    /// {
    ///     "connection": "SiemensPlcConnection",   连接
    ///     "server": "PLC",                        OPC Server
    ///     "readTag": "PLC.12001.input",           读标签
    ///     "writeTag": "PLC.12001.output",         写标签
    ///     "loadSensor": 1,                        载货时的开关状态
    ///     "instrSensor": {                        指令发送时要求的开关状态（可选）
    ///         "6": 1
    ///     }
    /// }
    public class ConveyorStandardDriver : ConveyorAbstractDriver
    {

    }
}
