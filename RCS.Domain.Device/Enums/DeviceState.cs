namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 设备状态
    /// </summary>
    public enum DeviceState
    {
        /// <summary>
        /// 离线
        /// </summary>
        Offline = -1,

        /// <summary>
        /// 空闲
        /// </summary>
        Idle = 0,

        /// <summary>
        /// 运行
        /// </summary>
        Running = 1,

        /// <summary>
        /// 完成
        /// </summary>
        Finished = 2,

        /// <summary>
        /// 充电状态
        /// </summary>
        Charging = 9,

        /// <summary>
        /// 手动模式
        /// </summary>
        Hand = 10,

        /// <summary>
        /// 故障
        /// </summary>
        Error = 30
    }
}
