using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// shk：内核命令服务实现：启停都走命令总线（StartKernel / StopKernel），组装与回收逻辑在内核领域处理器里【迁移方案§2.3.12 E-1】
    /// </summary>
    public sealed class KernelService(
        ICommandBus commandBus,                 // 命令总线
        INotification notification,             // 总线通知
        Domain.Kernel.KernelOptions options,    // Kernel 配置（历史保留天数）
        ILogger<KernelService> logger,          // 日志
        Domain.Kernel.KernelHost host           // shk：内核持有者（状态查询只读当前会话）【迁移方案§2.3.12 E-4】
    ) : IKernelService
    {
        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Start 方法
         */
        public async Task<(bool Started, string Reason, Failure Failure)> Start(CancellationToken cancellationToken = default)
        {
            var command = new StartKernelCommand();
            await commandBus.Execute(command, cancellationToken);
            return (command.Started, command.Reason, notification.FirstOrDefault());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Stop 方法
         */
        public async Task<(bool Stopped, Failure Failure)> Stop(CancellationToken cancellationToken = default)
        {
            var command = new StopKernelCommand();
            await commandBus.Execute(command, cancellationToken);
            return (command.Stopped, notification.FirstOrDefault());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.ArchiveFinished 方法
         * 一类一类做，每批一个工作单元；积压时连续迁几批，单次最多 20 批，剩下的留给下一次定时作业。一类出错只记日志，接着做下一类
         */
        public async Task ArchiveFinished(CancellationToken cancellationToken = default)
        {
            await Rounds("归档设备指令", Domain.Kernel.CommandHandlers.ArchiveDeviceTaskCommandHandler.Batch, new ArchiveDeviceTaskCommand(), c => c.Archived);
            foreach (var kind in Enum.GetValues<KernelRecord>())
            {
                await Rounds($"归档内核记录 {kind}", Domain.Kernel.CommandHandlers.ArchiveKernelRecordCommandHandler.Batch, new ArchiveKernelRecordCommand { Kind = kind }, c => c.Archived);
            }
            await Rounds("清理到期记录", Domain.Kernel.CommandHandlers.DeleteKernelRecordCommandHandler.Batch, new DeleteKernelRecordCommand(), c => c.Deleted);

            async Task Rounds<T>(string what, int batch, T command, Func<T, int> count) where T : class, ICommand
            {
                try
                {
                    for (int round = 0; round < 20; round++)
                    {
                        await commandBus.Execute(command, cancellationToken);
                        if (count(command) < batch) break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "{What} 出错，下次接着做。", what);
                }
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.DeleteHistory 方法
         * 每批一个工作单元，一张表删到没有为止。一张表出错只记日志，接着删别的，下一天再删它；设备指令或行走请求没删成时，这次不删作业（原因见 HistoryTable）
         */
        public async Task DeleteHistory(CancellationToken cancellationToken = default)
        {
            if (options.HistoryKeepDays <= 0) return;
            var before = DateTime.Today.AddDays(-options.HistoryKeepDays);
            var failed = new HashSet<HistoryTable>();
            foreach (var table in Enum.GetValues<HistoryTable>())
            {
                if (table == HistoryTable.Job && (failed.Contains(HistoryTable.DeviceTask) || failed.Contains(HistoryTable.MoveRequest))) continue;
                long total = 0;
                try
                {
                    DeleteKernelRecordCommand command;
                    do
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        command = new DeleteKernelRecordCommand { History = table, Before = before };
                        await commandBus.Execute(command, cancellationToken);
                        total += command.Deleted;
                    }
                    while (command.Deleted >= Domain.Kernel.CommandHandlers.DeleteKernelRecordCommandHandler.HistoryBatch);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed.Add(table);
                    logger.LogError(ex, "清理历史表 {Table} 出错，明天接着清。", table);
                }
                if (total > 0) logger.LogInformation("清理历史表 {Table}：{Before:yyyy-MM-dd} 以前的 {Total} 条已删除。", table, before, total);
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Manual 方法
         */
        public async Task<(bool Done, string Message, Guid OperationId, Failure Failure)> Manual(string action, int? vehicle, string cell, string jobId, int? backMm, bool immediate, string reason, string operatorId, bool? loaded = null, bool redispatch = false, int? layer = null)
        {
            if (!Enum.TryParse<KernelManualAction>(action, true, out var a))
            {
                return (false, $"不支持的内核人工动作 {action}", Guid.Empty, new Failure
                {
                    ErrorCode = nameof(ErrorCode.Unprocessable),
                    ErrorMessage = Domain.Kernel.ErrorEnum.参数不合法,
                    PropertyName = nameof(action),
                    AttemptedValue = action
                });
            }
            var command = new KernelManualCommand
            {
                Action = a, Vehicle = vehicle, Cell = cell, JobId = jobId, BackMm = backMm, Immediate = immediate, Reason = reason, Operator = operatorId ?? "", Loaded = loaded, Redispatch = redispatch, Layer = layer,
            };
            await commandBus.Execute(command);
            return (command.Done, command.Message ?? "", command.OperationId, notification.FirstOrDefault());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Status 方法
         */
        public Task<Domain.Kernel.KernelStatus> Status() => Domain.Kernel.KernelStatus.OfAsync(host);

        public Task<Domain.Kernel.KernelFloorTraffic> FloorTraffic(int layer) => Domain.Kernel.KernelFloorTraffic.OfAsync(host, layer);
    }
}
