namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 设备类型
    /// </summary>
    public enum DeviceType
    {
        /// <summary>
        /// 四向车（原 WCS_DEVICE 的车，如 1001）。由调度内核管理，IDeviceRepository 不返回，走 IWcsDevieRepository
        /// </summary>
        FourWayVehicle = 10,

        /// <summary>
        /// 轨道穿梭车（RGV，如 11001、31001）
        /// </summary>
        Rgv = 11,

        /// <summary>
        /// 输送机
        /// </summary>
        Conveyor = 12,

        /// <summary>
        /// 提升机
        /// </summary>
        Elevator = 15,

        /// <summary>
        /// 扫码器
        /// </summary>
        Scanner = 16,

        /// <summary>
        /// 巷道
        /// </summary>
        Laneway = 18,

        /// <summary>
        /// 安全门
        /// </summary>
        SafetyDoor = 19,
    }
}
