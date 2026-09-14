namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 指令状态
    /// 指令状态 从 上往下跳步骤
    /// </summary>
    public enum InstructionState
    {
        /// <summary>
        /// 创建
        /// </summary>
        Created = 0,

        /// <summary>
        /// 就绪
        /// </summary>
        Ready = 1,

        /// <summary>
        /// 安迈选点
        /// </summary>
        ReadyAm = 2,

        /// <summary>
        /// 发送
        /// </summary>
        Sent = 7,

        /// <summary>
        /// 运行
        /// </summary>
        Running = 10,

        /// <summary>
        /// 错误
        /// </summary>
        Error = 960,

        /// <summary>
        /// 完成
        /// </summary>
        Completed = 999

    }
}
