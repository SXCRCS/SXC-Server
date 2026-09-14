using System;

namespace Kean.Infrastructure.Soap
{
    /// <summary>
    /// 指示 Soap 的路由路径
    /// </summary>
    /// <param name="path">路由路径</param>
    [AttributeUsage(AttributeTargets.Class)]
    public class RouteAttribute(string path) : Attribute
    {
        /// <summary>
        /// 路由路径
        /// </summary>
        public string Path { get; set; } = path;
    }
}
