using System;

namespace Kean.Infrastructure.SignalR
{
    /// <summary>
    /// 指示 Hub 的路由模板
    /// </summary>
    /// <param name="pattern">路由模板</param>
    [AttributeUsage(AttributeTargets.Class)]
    public class RouteAttribute(string pattern) : Attribute
    {
        /// <summary>
        /// 路由模板
        /// </summary>
        public string Pattern { get; set; } = pattern;
    }
}
