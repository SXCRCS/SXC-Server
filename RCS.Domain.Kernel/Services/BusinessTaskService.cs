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
        /// <summary>开连接是同步的，整个放到线程池：桥接拿着锁调用，不能卡在这里</summary>
        private Task<T> RunAsync<T>(Func<IBusinessTaskRepository, IInterfaceService, Task<T>> work) => Task.Run(() => uow.Execute(work));
        private Task RunAsync(Func<IBusinessTaskRepository, IInterfaceService, Task> work) => Task.Run(() => uow.Execute(work));

        public async Task<IReadOnlyList<BusinessTask>> ScanAsync() =>
            await RunAsync((repo, _) => repo.ScanTasksAsync()).ConfigureAwait(false);

        public Task<bool> BindJobAsync(long taskNo, string jobId) =>
            RunAsync((repo, _) => repo.TryBindJobAsync(taskNo, jobId, DateTime.Now));

        public Task UpdateProgressAsync(long taskNo, int status, int rmsId) =>
            RunAsync((repo, _) => repo.UpdateProgressIfChangedAsync(taskNo, status, rmsId, DateTime.Now));

        /// <summary>
        /// 首次开始：回告 WMS VehicleExecute（RelativeTaskNo>0 才回告，与旧 AutoReceiveFourEventHandler_Status 一致）+ 写 start_time（仅首次），一起提交，一个没成都不算。
        /// 先回告再写：它和取货同时进行，先写的话 WMS 卡住时一直锁着业务行，取货进度写不进去
        /// </summary>
        public Task StartedAsync(BusinessTask task) =>
            RunAsync(async (repo, interfaces) =>
            {
                if (!await repo.IsNotStartedAsync(task.TaskNo).ConfigureAwait(false)) return;
                if (task.RelativeTaskNo > 0)
                {
                    await interfaces
                        .SyncOutput("WMS", "VehicleExecute", task.RelativeTaskNo.ToString(), null!, null!)
                        .ConfigureAwait(false);
                }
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

        /// <summary>先把车号写给 WMS，成了再收尾本地，分两次提交：中间断了业务行还在，重启后接着做，重复写车号不要紧</summary>
        public async Task FinishAsync(BusinessTask task, int rmsId)
        {
            if (task.RelativeTaskNo != -1)
                await RunAsync((_, interfaces) => interfaces.SyncOutput("WCS", "UpdateVehicle", rmsId.ToString(), task.RelativeTaskNo.ToString(), null!)).ConfigureAwait(false);
            await RunAsync((repo, _) => repo.CompleteTaskAndAdvanceInstructionsAsync(task)).ConfigureAwait(false);
        }

        /// <summary>
        /// 本地库和 WMS 是两次提交，所以分两步：先通知 WMS，成了再删本地。中间断了，业务行和指令组都还在，下一轮（重启后也是）接着做，重复通知不要紧。
        /// 业务行先写成 900（和通知一起，本地先提交）：重启后认得出是取消，不会又派出去
        /// </summary>
        public async Task CancelledAsync(BusinessTask task, string? cancelledBy = null)
        {
            await RunAsync(async (repo, interfaces) =>
            {
                if (!await repo.HasOpenGroupAsync(task).ConfigureAwait(false)) return;
                await repo.UpdateProgressIfChangedAsync(task.TaskNo, 900, task.RmsId, DateTime.Now).ConfigureAwait(false);
                await interfaces
                    .SyncOutput("WMS", "Cancel", task.RelativeTaskNo.ToString(), cancelledBy!, null!)
                    .ConfigureAwait(false);
            }).ConfigureAwait(false);
            await RunAsync((repo, _) => repo.CancelTaskRecordsAsync(task)).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<OpenControl>> OpenControlsAsync() =>
            await RunAsync((repo, _) => repo.GetOpenControlsAsync()).ConfigureAwait(false);

        public Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) =>
            items.Count == 0 ? Task.CompletedTask : RunAsync((repo, _) => repo.UpdateRemarksAsync(items));

        /// <summary>先改 WMS 再改业务行，分两次提交：业务行改了就说明 WMS 也改了，中间断了由桥接按作业终点重写</summary>
        public async Task ChangeEndAsync(BusinessTask task, string endCell)
        {
            await RunAsync((repo, _) => repo.ChangeControlEndAsync(task, endCell)).ConfigureAwait(false);
            await RunAsync((repo, _) => repo.ChangeEndAsync(task, endCell)).ConfigureAwait(false);
        }

        private Task BroadcastCellAsync(CellBroadcastHint hint)
        {
            if (!hint.ShouldBroadcast || string.IsNullOrEmpty(hint.CellCode)) return Task.CompletedTask;
            return FrontendBroadcast.TryNotifyAsync(notifier, logger, $"货位 {hint.CellCode} 载货状态",
                n => n.BroadcastCellLoadedAsync(hint.CellCode, hint.Loaded));
        }
    }
}
