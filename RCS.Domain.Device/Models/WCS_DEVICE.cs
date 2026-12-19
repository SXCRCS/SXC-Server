using Kean.Domain.Device.Enums;
using Newtonsoft.Json.Linq;
using System;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 四向车设备。2026-12-18 起取自 T_DEVICE_MAIN（DEVICE_TYPE = FourWayVehicle），原 WCS_DEVICE 表不再使用
    /// </summary>
    public class WCSDEVICE
    {
        /// <summary>
        /// 车号（T_DEVICE_MAIN.DEVICE_ID，如 1001）
        /// </summary>
        public int DeviceId { get; set; }

        /// <summary>
        /// 设备编码，与车号相同；车载设备号看参数 tcpNo
        /// </summary>
        public int DeviceNo { get; set; }

        /// <summary>
        /// 是否启用
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// 设备参数（connection、server、tcpNo、swapXY 等）
        /// </summary>
        public JObject Parameter { get; set; }

        /// <summary>
        /// 设备驱动程序
        /// </summary>
        public Type Driver { get; set; }

        /// <summary>
        /// 负载量
        /// </summary>
        public int Loaded { get; set; }

        /// <summary>
        /// 设备状态
        /// </summary>
        public DeviceState State { get; set; }

        /// <summary>
        /// 故障码
        /// </summary>
        public int Error { get; set; }

        /// <summary>
        /// 指令
        /// </summary>
        public int Instruction { get; set; }

        /// <summary>
        /// 实时数据
        /// </summary>
        public JObject Data { get; set; }

        /// <summary>
        /// 状态时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
