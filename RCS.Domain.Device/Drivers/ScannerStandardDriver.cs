namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准扫码器驱动
    /// </summary>
    /// {
    ///     "connection": "SiemensPlcConnection",   连接
    ///     "server": "PLC",                        OPC Server
    ///     "readTag": "PLC.16001.input",           读标签
    ///     "writeTag": "PLC.16001.output",         写标签
    ///     "conveyor": "12001",                    输送线
    ///     "trigger": 1,                           触发器
    ///     "warehouse": 1                          库房号
    /// }
    public class ScannerStandardDriver : ScannerAbstractDriver
    {

    }
}
