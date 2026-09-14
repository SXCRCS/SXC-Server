namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 指令头（标志）
    /// </summary>
    public enum InstructionHeader
    {
        /// <summary>
        /// 清空
        /// </summary>
        Clear = 0,

        /// <summary>
        /// 下达
        /// </summary>
        Instruct = 1,

        /// <summary>
        /// 确认
        /// </summary>
        Acknowledge = 2,

        /// <summary>
        /// 复位
        /// </summary>
        Reset = 4,

        /// <summary>
        /// 标志 5
        /// </summary>
        Flag5 = 5,

        /// <summary>
        /// 标志 6  
        /// </summary>
         Flag6= 6,
 
        /// <summary>
        /// 已取消
        /// </summary>
        AGV3=3,

        /// <summary>
        /// 5发送失败 转成12
        /// </summary>
        AGV12=12,
        /// <summary>
        /// 运行中 跟siasun重复 11
        /// </summary>
        AGV11= 11,
        AGV7= 7,
        AGV8= 8,
        AGV9= 9,
        /// <summary>
        /// 等待确认
        /// </summary>
        AGV10=10,
        /// <summary>
        /// 开始取货
        /// </summary>
        AGV20=20,
        /// <summary>
        /// 取货完成
        /// </summary>
        AGV21=21,
        /// <summary>
        /// 开始放货
        /// </summary>
        AGV22=22,
        /// <summary>
        /// 放货完成
        /// </summary>
        AGV23=23,
        /// <summary>
        /// 已取到货
        /// </summary>
        AGV24=24,

        /// <summary>
        /// 已经离开
        /// </summary>
        AGV56=56



    }
}
