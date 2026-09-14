using System;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 指示 Action 将被记录日志
    /// </summary>
    /// <param name="message">日志内容</param>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class LogAttribute(string message) : Attribute
    {
        /// <summary>
        /// 日志内容
        /// </summary>
        public string Message { get; set; } = message;

        /// <summary>
        /// 记录数据
        /// </summary>
        public string[] Data { get; set; }
    }
}
