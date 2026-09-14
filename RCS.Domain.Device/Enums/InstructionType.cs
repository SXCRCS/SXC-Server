namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 指令类型
    /// </summary>
    public enum InstructionType
    {
        /// <summary>
        /// 自定义
        /// </summary>
        Customize = 0,

        /// <summary>
        /// （输送线）正转
        /// </summary>
        ConveyorForward = 1201,

        /// <summary>
        /// （输送线）反转
        /// </summary>
        ConveyorReverse = 1202,

        /// <summary>
        /// （输送线）送出
        /// </summary>
        ConveyorSend = 1206,

        /// <summary>
        /// （提升机）取货
        /// </summary>
        ElevatorPickup = 1502,

        /// <summary>
        /// （提升机）送货
        /// </summary>
        ElevatorSend = 1503,

        /// <summary>
        /// 提升机换层
        /// </summary>
        ElevatorChangeLayer = 1505,
        /// <summary>
        /// （巷道）虚拟
        /// </summary>
        LanewayVirtual = 1800,
    }
}
