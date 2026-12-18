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
        /// （穿梭车）取货：到目标输送机取货（命令字 2）
        /// </summary>
        RgvPickup = 1102,

        /// <summary>
        /// （穿梭车）送货：到目标输送机送货（命令字 3）
        /// </summary>
        RgvSend = 1103,

        /// <summary>
        /// （穿梭车）运动：空车运动到目标输送机位置（命令字 7）
        /// </summary>
        RgvMove = 1107,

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
        /// （提升机换层）车进提升机：车从层间线驶入轿厢（换层指令组第 2 步，不下发给提升机）
        /// </summary>
        ElevatorCarEnter = 1506,
        /// <summary>
        /// （提升机换层）车出提升机：车驶出轿厢、离开层间线后写出车完成 6（换层指令组第 4 步）
        /// </summary>
        ElevatorCarExit = 1507,
        /// <summary>
        /// （巷道）虚拟
        /// </summary>
        LanewayVirtual = 1800,
    }
}
