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
    /// 业务桥接领域服务实现（IBusinessTaskPort）：
    /// 在统一工作单元内协调 IBusinessTaskRepository 与 IInterfaceService（WMS/WCS 同步）：本地库和 WMS 库是同一个事务，每件事一次提交，要么都写成要么都没写。
    /// 先写 WMS 再写本地：WMS 那行被锁住要等时，不占着本地的行；提交了但回复丢了、又做一遍的，结果一样。
    /// 并在事务提交后容错触发 IKernelFrontendNotifier 广播货位载货状态。
    /// </summary>
    public sealed class BusinessTaskService(
        IBackgroundWorkUnit<IBusinessTaskRepository, IInterfaceService> uow,    // 业务仓储 + 接口服务（同一事务）
        IKernelFrontendNotifier notifier,                                       // 前端推送
        ILogger<BusinessTaskService>? logger = null
    ) : IBusinessTaskPort
    {
        /// <summary>开连接是同步的，整个放到线程池：桥接拿着锁调用，不能卡在这里</summary>
        private Task<T> RunAsync<T>(Func<IBusinessTaskRepository, IInterfaceService, Task<T>> work) => Task.Run(() => uow.Execute(work));
        private Task RunAsync(Func<IBusinessTaskRepository, IInterfaceService, Task> work) => Task.Run(() => uow.Execute(work));

        public async Task<IReadOnlyList<BusinessTask>> ScanAsync() =>
            await RunAsync((repo, _) => repo.ScanTasksAsync()).ConfigureAwait(false);

        public Task<bool> BindJobAsync(long taskNo, string jobId) =>
            RunAsync((repo, _) => repo.TryBindJobAsync(taskNo, jobId, DateTime.Now));

        public Task<bool> UpdateProgressAsync(long taskNo, int status, int rmsId, string? remark = null) =>
            RunAsync((repo, _) => repo.UpdateProgressIfChangedAsync(taskNo, status, rmsId, DateTime.Now, remark));

        /// <summary>首次开始：回告 WMS VehicleExecute（RelativeTaskNo>0 才回告，与旧 AutoReceiveFourEventHandler_Status 一致）+ 写 start_time（仅首次）</summary>
        public Task StartedAsync(BusinessTask task) => RunAsync(async (repo, interfaces) =>
        {
            if (!await repo.IsNotStartedAsync(task.TaskNo).ConfigureAwait(false)) return;
            if (task.RelativeTaskNo > 0)
                await interfaces.SyncOutput("WMS", "VehicleExecute", task.RelativeTaskNo.ToString(), null!, null!).ConfigureAwait(false);
            await repo.TryMarkStartedAsync(task.TaskNo, DateTime.Now).ConfigureAwait(false);
        });

        public async Task PickedUpAsync(BusinessTask task)
        {
            var hint = await RunAsync((repo, _) => repo.UpdateCellsForPickupAsync(task)).ConfigureAwait(false);
            await BroadcastCellAsync(hint).ConfigureAwait(false);
        }

        public async Task DroppedAsync(BusinessTask task)
        {
            var hint = await RunAsync(async (repo, interfaces) =>
            {
                var h = await repo.UpdateCellsForDropoffAsync(task).ConfigureAwait(false);
                if (task.RelativeTaskNo > 0)
                {
                    await interfaces
                        .SyncOutput("WMS", "VehicleComplete", task.RelativeTaskNo.ToString(), null!, null!)
                        .ConfigureAwait(false);
                }
                return h;
            }).ConfigureAwait(false);
            await BroadcastCellAsync(hint).ConfigureAwait(false);
        }

        public Task FailedAsync(BusinessTask task, string reason) =>
            task.RelativeTaskNo <= 0
                ? Task.CompletedTask
                : RunAsync((_, interfaces) => interfaces.SyncOutput("WMS", "Fail", task.RelativeTaskNo.ToString(), null!, reason));

        public async Task SetCellLoadedAsync(string cellCode, bool loaded)
        {
            var hint = await RunAsync((repo, _) => repo.SetCellLoadedAsync(cellCode, loaded)).ConfigureAwait(false);
            await BroadcastCellAsync(hint).ConfigureAwait(false);
        }

        /// <summary>放货收尾：车号写给 WMS，本地归档删行、推进设备指令</summary>
        public Task FinishAsync(BusinessTask task, int rmsId) => RunAsync(async (repo, interfaces) =>
        {
            if (task.RelativeTaskNo != -1)
                await interfaces.SyncOutput("WCS", "UpdateVehicle", rmsId.ToString(), task.RelativeTaskNo.ToString(), null!).ConfigureAwait(false);
            await repo.CompleteTaskAndAdvanceInstructionsAsync(task).ConfigureAwait(false);
        });

        /// <summary>取消收尾：通知 WMS，本地归档删行、删指令组</summary>
        public Task CancelledAsync(BusinessTask task) => RunAsync(async (repo, interfaces) =>
        {
            string? note = task.Remark?.StartsWith(BusinessTask.CancelNote, StringComparison.Ordinal) == true ? task.Remark : null;
            if (await repo.HasOpenGroupAsync(task).ConfigureAwait(false))
                await interfaces.SyncOutput("WMS", "Cancel", task.RelativeTaskNo.ToString(), note!, null!).ConfigureAwait(false);
            await repo.CancelTaskRecordsAsync(task).ConfigureAwait(false);
        });

        public async Task<IReadOnlyList<OpenControl>> OpenControlsAsync() =>
            await RunAsync((repo, _) => repo.GetOpenControlsAsync()).ConfigureAwait(false);

        public Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) =>
            items.Count == 0 ? Task.CompletedTask : RunAsync((repo, _) => repo.UpdateRemarksAsync(items));

        public Task ChangeEndAsync(BusinessTask task, string endCell) => RunAsync((repo, _) => repo.ChangeEndAsync(task, endCell));

        private Task BroadcastCellAsync(CellBroadcastHint hint)
        {
            if (!hint.ShouldBroadcast || string.IsNullOrEmpty(hint.CellCode)) return Task.CompletedTask;
            return FrontendBroadcast.TryNotifyAsync(notifier, logger, $"货位 {hint.CellCode} 载货状态",
                n => n.BroadcastCellLoadedAsync(hint.CellCode, hint.Loaded));
        }
    }
}
