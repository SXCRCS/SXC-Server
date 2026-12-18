using System;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准提升机驱动（托盘库车换层，报文见 ElevatorAbstractDriver）
    /// </summary>
    /// {
    ///     "connection": "SiemensPlcConnection",   连接
    ///     "server": "S7 connection_1",            OPC Server
    ///     "readTag": "DB2.xxx,b,16",              读标签（DB2 16 字节）
    ///     "writeTag": "DB1.xxx,b,16",             写标签（DB1 16 字节）
    ///     "conveyor{n}": "12024",                 n 层层间线设备号（取车 / 送车的目标输送机号）
    ///     "coord{n}": "01-02-01",                 n 层提升机格坐标
    /// }
    public class ElevatorStandardDriver(IServiceProvider serviceProvider) : ElevatorAbstractDriver
    {
    }
}
