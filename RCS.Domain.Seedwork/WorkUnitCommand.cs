using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 工作单元命令
    /// shk：把一段仓储读写包成命令交给 CommandBus；作用逻辑：进入 / 提交 / 回滚 / 死锁重试统一由 CommandBus 判定，调用方不再自己 Enter / Exit【内核集成开发规格§3】
    /// </summary>
    public sealed class WorkUnitCommand : ICommand
    {
        /// <summary>
        /// 工作内容（参数为当前作用域的服务提供者）
        /// </summary>
        public Func<IServiceProvider, CancellationToken, Task> Work { get; init; }

        /// <summary>
        /// 是否可重放
        /// shk：只有明确可整体重放（无外部副作用、重跑结果一致）的工作才允许死锁重试；默认不重放【内核集成开发规格§3】
        /// </summary>
        public bool Replayable { get; init; }
    }

    /// <summary>
    /// 工作单元命令处理程序
    /// </summary>
    public sealed class WorkUnitCommandHandler(
        IServiceProvider serviceProvider    // 当前作用域（与 CommandBus、IUnitOfWork、仓储同一作用域）
    ) : CommandHandler<WorkUnitCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override Task Handle(WorkUnitCommand command, CancellationToken cancellationToken) =>
            command.Work(serviceProvider, cancellationToken);
    }
}
