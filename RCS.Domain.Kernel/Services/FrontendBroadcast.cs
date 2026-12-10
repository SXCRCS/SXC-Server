using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 事务提交后向前端推送（容错）：前端推送失败只记日志，不影响已提交的落库结果。
    /// 通知器由调用方构造注入。
    /// </summary>
    internal static class FrontendBroadcast
    {
        public static async Task TryNotifyAsync(IKernelFrontendNotifier notifier, ILogger? logger, string what,
            Func<IKernelFrontendNotifier, Task> send)
        {
            try
            {
                await send(notifier).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "内核前端推送失败（{What}），不影响已提交的落库", what);
            }
        }
    }
}
