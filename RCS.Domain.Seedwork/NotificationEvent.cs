namespace Kean.Domain
{
    /// <summary>
    /// 通知
    /// </summary>
    /// <param name="errorCode">消息码</param>
    /// <param name="errorMessage">消息内容</param>
    /// <param name="propertyName">属性名</param>
    /// <param name="attemptedValue">属性值</param>
    public sealed class NotificationEvent(object errorCode, string errorMessage, string propertyName, object attemptedValue) : IEvent
    {
        /// <summary>
        /// 获取消息码
        /// </summary>
        public object ErrorCode { get; } = errorCode;

        /// <summary>
        /// 获取消息内容
        /// </summary>
        public string ErrorMessage { get; } = errorMessage;

        /// <summary>
        /// 获取属性名
        /// </summary>
        public string PropertyName { get; } = propertyName;

        /// <summary>
        /// 获取属性值
        /// </summary>
        public object AttemptedValue { get; } = attemptedValue;
    }
}
