using Microsoft.Extensions.Logging;

namespace Kean.Domain.Interface
{
    /// <summary>
    /// 领域参数
    /// </summary>
    public static class DomainParameter
    {
        /// <summary>
        /// 日志标识
        /// </summary>
        public static readonly EventId LogEventId = new(2, "Interface Log");
    }
}
