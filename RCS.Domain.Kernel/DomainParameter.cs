using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Domain.Kernel.Legacy;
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
