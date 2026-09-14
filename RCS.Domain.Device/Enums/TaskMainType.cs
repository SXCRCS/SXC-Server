namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 大任务类型
    /// </summary>
    public enum TaskMainType
    {

        /// <summary>
        ///1 入库
        /// </summary>
         In = 1,

        /// <summary>
        /// 2 出库
        /// </summary>
         Out = 2,

        /// <summary>
        /// 3移库
        /// </summary>
        MovingStock = 3,

        /// <summary>
        ///100 - 避让
        /// </summary>
        AvoidVehicles = 100,

        /// <summary>
        /// 99 -充电
        /// </summary>
        Charging = 99,

        /// <summary>
        /// 97 开始充电
        /// </summary>
        StartCharging = 97,

        /// <summary>
        /// 98-解除充电
        /// </summary>
        ChargingCompleted = 98,
    }
}
