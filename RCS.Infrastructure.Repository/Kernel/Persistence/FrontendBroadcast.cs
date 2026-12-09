#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>
/// 事务提交后向前端推送（容错）：前端推送失败只记日志，不影响已提交的落库结果。
/// 合并自 BusinessTaskService.BroadcastCellAsync 与 PersistentProjectionSink 中两段相同的"建作用域 → 取通知器 → 吞异常"逻辑。
/// </summary>
internal static class FrontendBroadcast
{
    public static async Task TryNotifyAsync(IServiceScopeFactory? scopes, ILogger? logger, string what,
        Func<IKernelFrontendNotifier, Task> send)
    {
        if (scopes == null) return;
        try
        {
            using var scope = scopes.CreateScope();
            if (scope.ServiceProvider.GetService<IKernelFrontendNotifier>() is { } notifier)
                await send(notifier).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "内核前端推送失败（{What}），不影响已提交的落库", what);
        }
    }
}
