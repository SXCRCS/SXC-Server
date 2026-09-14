using System;

namespace Kean.Infrastructure.Soap
{
    /// <summary>
    /// 指示 Soap 的版本信息
    /// </summary>
    /// <param name="version">协议版本</param>
    [AttributeUsage(AttributeTargets.Interface)]
    public class SoapVersionAttribute(SoapVersion version) : Attribute
    {
        /// <summary>
        /// 绑定类型
        /// </summary>
        public SoapVersion Version { get; set; } = version;
    }
}
