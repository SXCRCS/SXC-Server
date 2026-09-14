namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 触发结果
    /// </summary>
    public enum TriggerResult
    {
        /// <summary>
        /// 成功
        /// </summary>
        Success,

        /// <summary>
        /// 失败
        /// </summary>
        Fail,

        /// <summary>
        /// 降级
        /// </summary>
        Fallback,

        /// <summary>
        /// 超时
        /// </summary>
        Timeout,

        /// <summary>
        /// 中断
        /// </summary>
        Break
    }
}
