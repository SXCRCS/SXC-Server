using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using FluentValidation;

namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// shk：启动内核命令：按 Kernel 配置组装一次运行会话并挂到 KernelHost；作用逻辑：宿主（KernelBackground）只发命令，组装顺序与失败回收都在领域处理器里，
    /// shk：验收可直接调处理器，不依赖 Web 宿主【迁移方案§2.3.12 E-1 / E-Q4】
    /// </summary>
    public sealed class StartKernelCommand : CommandValidator<StartKernelCommand>, ICommand
    {
        /// <summary>shk：运行模式；为空取 KernelOptions.Mode</summary>
        public KernelMode? Mode { get; set; }

        /// <summary>shk：启动者（写入地图发布记录 created_by）</summary>
        public string Operator { get; set; } = "kernel-host";

        /// <summary>shk：本次是否已在运行（启动成功或原本就在运行）</summary>
        [Output]
        public bool Started { get; private set; }

        /// <summary>shk：未启动的原因（Off、配置不支持、组装失败的异常信息）</summary>
        [Output]
        public string? Reason { get; private set; }

        /// <summary>验证项</summary>
        protected override void Validation()
        {
            RuleFor(r => r.Operator).NotEmpty().WithMessage(ErrorEnum.启动者不允许空);
        }

        /// <summary>命令日志</summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "启动调度内核，模式【{Mode}】，启动者【{Operator}】。", Mode, Operator);
    }
}
