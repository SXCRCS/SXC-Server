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
/// 业务桥接领域服务实现（IBusinessTaskPort）：
/// 在统一工作单元内协调 IBusinessTaskRepository 与 IInterfaceService（WMS/WCS 同步），
/// 并在事务提交后容错触发 IKernelFrontendNotifier 广播货位载货状态。
/// </summary>
public sealed class BusinessTaskService(IBackgroundWorkUnit uow, IServiceScopeFactory? scopes = null, ILogger<BusinessTaskService>? logger = null) : IBusinessTaskPort
{
    public async Task<IReadOnlyList<BusinessTask>> ScanAsync() =>
        await uow.Execute(sp => sp.GetRequiredService<IBusinessTaskRepository>().ScanTasksAsync()).ConfigureAwait(false);

    public Task<bool> BindJobAsync(long taskNo, string jobId) =>
        uow.Execute(sp => sp.GetRequiredService<IBusinessTaskRepository>().TryBindJobAsync(taskNo, jobId, DateTime.Now));

    public Task UpdateProgressAsync(long taskNo, int status, int rmsId) =>
        uow.Execute(sp => sp.GetRequiredService<IBusinessTaskRepository>().UpdateProgressIfChangedAsync(taskNo, status, rmsId, DateTime.Now));

    public async Task PickedUpAsync(BusinessTask task)
    {
        var hint = await uow.Execute(
            sp => sp.GetRequiredService<IBusinessTaskRepository>().UpdateCellsForPickupAsync(task)).ConfigureAwait(false);
        await BroadcastCellAsync(hint).ConfigureAwait(false);
    }

    public async Task DroppedAsync(BusinessTask task)
    {
        var hint = await uow.Execute(async sp =>
        {
            var h = await sp.GetRequiredService<IBusinessTaskRepository>().UpdateCellsForDropoffAsync(task).ConfigureAwait(false);
            if (task.RelativeTaskNo > 0)
            {
                await sp.GetRequiredService<IInterfaceService>()
                    .SyncOutput("WMS", "VehicleComplete", task.RelativeTaskNo.ToString(), null!, null!)
                    .ConfigureAwait(false);
            }
            return h;
        }).ConfigureAwait(false);
        await BroadcastCellAsync(hint).ConfigureAwait(false);
    }

    public Task FinishAsync(BusinessTask task, int rmsId) =>
        uow.Execute(async sp =>
        {
            await sp.GetRequiredService<IBusinessTaskRepository>().CompleteTaskAndAdvanceInstructionsAsync(task).ConfigureAwait(false);
            if (task.RelativeTaskNo == -1) return;
            await sp.GetRequiredService<IInterfaceService>()
                .SyncOutput("WCS", "UpdateVehicle", rmsId.ToString(), task.RelativeTaskNo.ToString(), null!)
                .ConfigureAwait(false);
        });

    public Task CancelledAsync(BusinessTask task) =>
        uow.Execute(sp => sp.GetRequiredService<IBusinessTaskRepository>().CancelTaskRecordsAsync(task));

    private Task BroadcastCellAsync(CellBroadcastHint hint)
    {
        if (!hint.ShouldBroadcast || string.IsNullOrEmpty(hint.CellCode)) return Task.CompletedTask;
        return FrontendBroadcast.TryNotifyAsync(scopes, logger, $"货位 {hint.CellCode} 载货状态",
            n => n.BroadcastCellLoadedAsync(hint.CellCode, hint.Loaded));
    }
}
