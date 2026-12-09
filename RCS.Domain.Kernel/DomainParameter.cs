using Microsoft.Extensions.Logging;

namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 领域参数
    /// shk：内核领域的日志标识，与 Device(1) / Interface(2) 错开取 3【迁移方案§2.3.3】
    /// </summary>
    public static class DomainParameter
    {
        /// <summary>
        /// 日志标识
        /// </summary>
        public static readonly EventId LogEventId = new(3, "Kernel Log");
    }
}
