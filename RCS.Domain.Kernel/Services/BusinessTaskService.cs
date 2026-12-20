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
    /// 在统一工作单元内协调 IBusinessTaskRepository 与 IInterfaceService（WMS/WCS 同步），
    /// 并在事务提交后容错触发 IKernelFrontendNotifier 广播货位载货状态。
    /// </summary>
    public sealed class BusinessTaskService(
        IBackgroundWorkUnit<IBusinessTaskRepository, IInterfaceService> uow,    // 业务仓储 + 接口服务（同一事务）
        IKernelFrontendNotifier notifier,                                       // 前端推送
        ILogger<BusinessTaskService>? logger = null
    ) : IBusinessTaskPort
    {
        public async Task<IReadOnlyList<BusinessTask>> ScanAsync() =>
            await uow.Execute((repo, _) => repo.ScanTasksAsync()).ConfigureAwait(false);

        public Task<bool> BindJobAsync(long taskNo, string jobId) =>
            uow.Execute((repo, _) => repo.TryBindJobAsync(taskNo, jobId, DateTime.Now));

        public Task<HashSet<long>> BindJobsBatchAsync(IReadOnlyList<(long TaskNo, string JobId)> items) =>
            items.Count == 0
                ? Task.FromResult(new HashSet<long>())
                : uow.Execute((repo, _) => repo.BindJobsBatchAsync(items, DateTime.Now));

        public Task UpdateProgressAsync(long taskNo, int status, int rmsId) =>
            uow.Execute((repo, _) => repo.UpdateProgressIfChangedAsync(taskNo, status, rmsId, DateTime.Now));

        public Task UpdateProgressBatchAsync(IReadOnlyList<(long TaskNo, int Status, int RmsId)> items) =>
            items.Count == 0
                ? Task.CompletedTask
                : uow.Execute((repo, _) => repo.UpdateProgressBatchAsync(items, DateTime.Now));

        /// <summary>【TCP车辆链路补齐方案 §6】首次开始：写 start_time（仅首次）+ 回告 WMS VehicleExecute（RelativeTaskNo>0 才回告，与旧 AutoReceiveFourEventHandler_Status 一致）</summary>
        public Task StartedAsync(BusinessTask task) =>
            uow.Execute(async (repo, interfaces) =>
            {
                bool first = await repo.TryMarkStartedAsync(task.TaskNo, DateTime.Now).ConfigureAwait(false);
                if (!first || task.RelativeTaskNo <= 0) return;
                await interfaces
                    .SyncOutput("WMS", "VehicleExecute", task.RelativeTaskNo.ToString(), null!, null!)
                    .ConfigureAwait(false);
            });

        public async Task PickedUpAsync(BusinessTask task)
        {
            var hint = await uow.Execute((repo, _) => repo.UpdateCellsForPickupAsync(task)).ConfigureAwait(false);
            await BroadcastCellAsync(hint).ConfigureAwait(false);
        }

        public async Task DroppedAsync(BusinessTask task)
        {
            var hint = await uow.Execute(async (repo, interfaces) =>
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
                : uow.Execute((_, interfaces) => interfaces.SyncOutput("WMS", "Fail", task.RelativeTaskNo.ToString(), null!, reason));

        public async Task SetCellLoadedAsync(string cellCode, bool loaded)
        {
            var hint = await uow.Execute((repo, _) => repo.SetCellLoadedAsync(cellCode, loaded)).ConfigureAwait(false);
            await BroadcastCellAsync(hint).ConfigureAwait(false);
        }

        public Task FinishAsync(BusinessTask task, int rmsId) =>
            uow.Execute(async (repo, interfaces) =>
            {
                await repo.CompleteTaskAndAdvanceInstructionsAsync(task).ConfigureAwait(false);
                if (task.RelativeTaskNo == -1) return;
                await interfaces
                    .SyncOutput("WCS", "UpdateVehicle", rmsId.ToString(), task.RelativeTaskNo.ToString(), null!)
                    .ConfigureAwait(false);
            });

        public Task CancelledAsync(BusinessTask task, string? cancelledBy = null) =>
            uow.Execute(async (repo, interfaces) =>
            {
                if (!await repo.CancelTaskRecordsAsync(task).ConfigureAwait(false)) return;
                await interfaces
                    .SyncOutput("WMS", "Cancel", task.RelativeTaskNo.ToString(), cancelledBy!, null!)
                    .ConfigureAwait(false);
            });

        public async Task<IReadOnlyList<OpenControl>> OpenControlsAsync() =>
            await uow.Execute((repo, _) => repo.GetOpenControlsAsync()).ConfigureAwait(false);

        public Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) =>
            items.Count == 0 ? Task.CompletedTask : uow.Execute((repo, _) => repo.UpdateRemarksAsync(items));

        public Task ChangeEndAsync(BusinessTask task, string endCell) =>
            uow.Execute((repo, _) => repo.ChangeEndAsync(task, endCell));

        private Task BroadcastCellAsync(CellBroadcastHint hint)
        {
            if (!hint.ShouldBroadcast || string.IsNullOrEmpty(hint.CellCode)) return Task.CompletedTask;
            return FrontendBroadcast.TryNotifyAsync(notifier, logger, $"货位 {hint.CellCode} 载货状态",
                n => n.BroadcastCellLoadedAsync(hint.CellCode, hint.Loaded));
        }
    }
}
