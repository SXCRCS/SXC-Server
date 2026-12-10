using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// shk：停止内核命令：卸下当前会话并按"网关 → 链路 → 内核"顺序回收；作用逻辑：宿主关停或人工重启内核时用，未启动时直接返回【迁移方案§2.3.12 E-1】
    /// </summary>
    public sealed class StopKernelCommand : ICommand
    {
        /// <summary>shk：本次是否真的停了一个会话</summary>
        [Output]
        public bool Stopped { get; private set; }

        /// <summary>命令日志</summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "停止调度内核。");
    }
}
