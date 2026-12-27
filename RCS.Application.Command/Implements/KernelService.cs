using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using System;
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
         * 每批一个工作单元；积压时连续迁几批，单次最多 20 批，剩下的留给下一次定时作业
         */
        public async Task ArchiveFinished(CancellationToken cancellationToken = default)
        {
            for (int round = 0; round < 20; round++)
            {
                var command = new ArchiveDeviceTaskCommand();
                await commandBus.Execute(command, cancellationToken);
                if (command.Archived < Domain.Kernel.CommandHandlers.ArchiveDeviceTaskCommandHandler.Batch) break;
            }
            for (int round = 0; round < 20; round++)
            {
                var command = new ArchiveKernelRecordCommand();
                await commandBus.Execute(command, cancellationToken);
                if (command.Archived < Domain.Kernel.CommandHandlers.ArchiveKernelRecordCommandHandler.Batch) break;
            }
            for (int round = 0; round < 20; round++)
            {
                var command = new DeleteKernelRecordCommand();
                await commandBus.Execute(command, cancellationToken);
                if (command.Deleted < Domain.Kernel.CommandHandlers.DeleteKernelRecordCommandHandler.Batch) break;
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.DeleteHistory 方法
         * 每批一个工作单元，一张表删完再删下一张；一张表单次最多 1000 批，没删完就停下，后面的表也不删（先后顺序有讲究，见 KernelHistory），下一天接着删
         */
        public async Task DeleteHistory(CancellationToken cancellationToken = default)
        {
            foreach (var table in Enum.GetValues<KernelHistory>())
            {
                int deleted = int.MaxValue;
                for (int round = 0; round < 1000 && deleted >= Domain.Kernel.CommandHandlers.DeleteKernelRecordCommandHandler.HistoryBatch; round++)
                {
                    var command = new DeleteKernelRecordCommand { History = table };
                    await commandBus.Execute(command, cancellationToken);
                    deleted = command.Deleted;
                }
                if (deleted >= Domain.Kernel.CommandHandlers.DeleteKernelRecordCommandHandler.HistoryBatch) return;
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
