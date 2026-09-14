namespace Kean.Domain.Interface.Enums
{
    /// <summary>
    /// 异步状态
    /// </summary>
    public enum AsyncState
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
        Executed
    }
}
