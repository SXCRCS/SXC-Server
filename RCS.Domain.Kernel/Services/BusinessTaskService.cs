using Kean.Domain.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 业务桥接领域服务实现（IBusinessTaskPort）：
/// 在统一工作单元内协调 IBusinessTaskRepository 与 IInterfaceService（WMS/WCS 同步），
/// 并在事务提交后容错触发 IKernelFrontendNotifier 广播货位载货状态。
/// </summary>
public sealed class BusinessTaskService(KernelUnitOfWorkExecutor uow, IServiceScopeFactory? scopes = null) : IBusinessTaskPort
{
    public async Task<IReadOnlyList<BusinessTask>> ScanAsync() =>
        await uow.ExecuteAsync(sp => sp.GetRequiredService<IBusinessTaskRepository>().ScanTasksAsync(), checkNotification: true).ConfigureAwait(false);

    public Task<bool> BindJobAsync(long taskNo, string jobId) =>
        uow.ExecuteAsync(sp => sp.GetRequiredService<IBusinessTaskRepository>().TryBindJobAsync(taskNo, jobId, DateTime.Now), checkNotification: true);

    public Task UpdateProgressAsync(long taskNo, int status, int rmsId) =>
        uow.ExecuteAsync(sp => sp.GetRequiredService<IBusinessTaskRepository>().UpdateProgressIfChangedAsync(taskNo, status, rmsId, DateTime.Now), checkNotification: true);

    public async Task PickedUpAsync(BusinessTask task)
    {
        var hint = await uow.ExecuteAsync(
            sp => sp.GetRequiredService<IBusinessTaskRepository>().UpdateCellsForPickupAsync(task),
            checkNotification: true).ConfigureAwait(false);
        await BroadcastCellAsync(hint).ConfigureAwait(false);
    }

    public async Task DroppedAsync(BusinessTask task)
    {
        var hint = await uow.ExecuteAsync(async sp =>
        {
            var h = await sp.GetRequiredService<IBusinessTaskRepository>().UpdateCellsForDropoffAsync(task).ConfigureAwait(false);
            if (task.RelativeTaskNo > 0)
            {
                await sp.GetRequiredService<IInterfaceService>()
                    .SyncOutput("WMS", "VehicleComplete", task.RelativeTaskNo.ToString(), null!, null!)
                    .ConfigureAwait(false);
            }
            return h;
        }, checkNotification: true).ConfigureAwait(false);
        await BroadcastCellAsync(hint).ConfigureAwait(false);
    }

    public Task FinishAsync(BusinessTask task, int rmsId) =>
        uow.ExecuteAsync(async sp =>
        {
            await sp.GetRequiredService<IBusinessTaskRepository>().CompleteTaskAndAdvanceInstructionsAsync(task).ConfigureAwait(false);
            if (task.RelativeTaskNo == -1) return;
            await sp.GetRequiredService<IInterfaceService>()
                .SyncOutput("WCS", "UpdateVehicle", rmsId.ToString(), task.RelativeTaskNo.ToString(), null!)
                .ConfigureAwait(false);
        }, checkNotification: true);

    public Task CancelledAsync(BusinessTask task) =>
        uow.ExecuteAsync(sp => sp.GetRequiredService<IBusinessTaskRepository>().CancelTaskRecordsAsync(task), checkNotification: true);

    private async Task BroadcastCellAsync(CellBroadcastHint hint)
    {
        if (!hint.ShouldBroadcast || string.IsNullOrEmpty(hint.CellCode) || scopes == null) return;
        try
        {
            using var scope = scopes.CreateScope();
            if (scope.ServiceProvider.GetService<IKernelFrontendNotifier>() is { } notifier)
                await notifier.BroadcastCellLoadedAsync(hint.CellCode, hint.Loaded).ConfigureAwait(false);
        }
        catch { }
    }
}
