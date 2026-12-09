using Kean.Application.Command.Interfaces;
using Kean.Domain;
using Kean.Domain.Kernel.Commands;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// shk：内核命令服务实现：启停都走命令总线（StartKernel / StopKernel），组装与回收逻辑在内核领域处理器里【迁移方案§2.3.12 E-1】
    /// </summary>
    public sealed class KernelService(
        ICommandBus commandBus,                 // 命令总线
        Domain.Kernel.KernelHost host           // shk：内核持有者（状态查询只读当前会话）【迁移方案§2.3.12 E-4】
    ) : IKernelService
    {
        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Start 方法
         */
        public async Task<(bool Started, string Reason)> Start(CancellationToken cancellationToken = default)
        {
            var command = new StartKernelCommand();
            await commandBus.Execute(command, cancellationToken);
            return (command.Started, command.Reason);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Stop 方法
         */
        public async Task<bool> Stop(CancellationToken cancellationToken = default)
        {
            var command = new StopKernelCommand();
            await commandBus.Execute(command, cancellationToken);
            return command.Stopped;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Manual 方法
         */
        public async Task<(bool Done, string Message, System.Guid OperationId)> Manual(string action, int? vehicle, string cell, string jobId, int? backMm, bool immediate, string reason, string operatorId)
        {
            if (!System.Enum.TryParse<KernelManualAction>(action, true, out var a)) return (false, $"不支持的内核人工动作 {action}", System.Guid.Empty);
            var command = new KernelManualCommand
            {
                Action = a, Vehicle = vehicle, Cell = cell, JobId = jobId, BackMm = backMm, Immediate = immediate, Reason = reason, Operator = operatorId ?? "",
            };
            await commandBus.Execute(command);
            return (command.Done, command.Message ?? "", command.OperationId);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IKernelService.Status 方法
         */
        public Domain.Kernel.KernelStatus Status() => Domain.Kernel.KernelStatus.Of(host);
    }
}
