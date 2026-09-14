using System;

namespace Kean.Domain
{
    /// <summary>
    /// 指示事件处理程序的顺序
    /// </summary>
    /// <param name="index">序号</param>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public class EventHandlerIndexAttribute(uint index) : Attribute
    {
        /// <summary>
        /// 获取序号
        /// </summary>
        public uint Index { get; } = index;
    }
}
