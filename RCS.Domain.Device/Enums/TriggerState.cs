namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 触发状态
    /// </summary>
    public enum TriggerState
    {
        /// <summary>
        /// 初始化
        /// </summary>
        Initializing,

        /// <summary>
        /// 加载
        /// </summary>
        Loading,

        /// <summary>
        /// 执行
        /// </summary>
        Executing,

        /// <summary>
        /// 执行完成
        /// </summary>
        Executed,

        /// <summary>
        /// 取消
        /// </summary>
        Cancelled
    }
}
