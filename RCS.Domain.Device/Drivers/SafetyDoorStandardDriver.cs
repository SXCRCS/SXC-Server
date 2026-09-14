namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 安全门驱动
    /// </summary>
    /// {
    ///     "connection": "SiemensPlcConnection",   连接
    ///     "server": "PLC",                        OPC Server
    ///     "readTag": "PLC.16001.input",           读标签
    ///     "writeTag": "PLC.16001.output",         写标签
    ///     "warehouse": 1                          库房号
    /// }
    public class SafetyDoorStandardDriver : SafetyDoorAbstractDriver
    {

    }
}
