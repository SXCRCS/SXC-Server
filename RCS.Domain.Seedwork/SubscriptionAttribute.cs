using System;

namespace Kean.Domain
{
    /// <summary>
    /// 指示订阅参数
    /// </summary>
    /// <param name="topic">订阅主题</param>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public class SubscriptionAttribute(string topic) : Attribute
    {
        /// <summary>
        /// 获取订阅主题
        /// </summary>
        public string Topic { get; } = topic;
    }
}
