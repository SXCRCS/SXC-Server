using Kean.Application.Command.Interfaces;
using Kean.Domain.Kernel;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 内核后台运行驱动器实现（单例）。
    /// </summary>
    public sealed class KernelRuntimeDriver(
        KernelHost host,
        KernelOptions options
    ) : IKernelRuntimeDriver
    {
        public bool IsEnabled => options.Mode != KernelMode.Off;

        public bool IsRunning => host.Session != null;

        public int TickMs => options.TickMs;

        public int BridgeTickMs => options.Bridge.TickMs;

        public int StartRetrySec => options.StartRetrySec;

        public Task PumpAsync() =>
            host.Session is { } session ? session.PumpAsync() : Task.CompletedTask;

        public Task PumpExecutorAsync() =>
            host.Session is { } session ? session.PumpExecutorAsync() : Task.CompletedTask;

        public Task PumpBridgeAsync() =>
            host.Session is { } session ? session.PumpBridgeAsync() : Task.CompletedTask;
    }
}
